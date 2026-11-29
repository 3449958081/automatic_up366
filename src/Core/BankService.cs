using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace TxwExtract.Core;

public sealed class BankItem
{
    public string Src { get; set; } = "";
    public string SrcFile { get; set; } = "";
    public string Qt { get; set; } = "";
    public List<string> Opts { get; set; } = new();
    public string Ans { get; set; } = "";   // 正确选项字母（A/B/C/D）

    // ---- 归一化缓存 ----
    // MatchBank 每轮要对全库逐条打分（每轮 × 每题 × 每库条目），实时做正则归一化会重复成千上万次。
    // 题干一经构建即不再变化，故懒计算一次即可；纯加速，不改变任何匹配结果。
    private string[]? _stemWords;
    private List<string>? _normOpts;

    internal string[] StemWords => _stemWords ??= Matcher.StemWords(Qt);
    internal List<string> NormOpts => _normOpts ??= Matcher.NormAll(Opts);
}

/// <summary>
/// 题库构建：扫描客户端数据目录（flipbooks 绘本 + resources 作业），解密并抽取题目。
/// 与 Node 版 buildBank 逻辑一一对应。
/// </summary>
public static class BankService
{
    private static List<BankItem> _bank = new();
    private static string _bankKey = "";
    // 抓包等外部来源并入的条目：持久留存，Build 重建扫描题库后自动重放，用户不清空就不丢。
    private static readonly List<BankItem> _external = new();

    // ==================== 官方答案快照（客户端会清理 flipbooks 的自动补偿） ====================
    // 🔴 为什么需要（2026-09-30 实测）：扫描题库**完全来自客户端数据目录**，而客户端会自己清理：
    //   21:39 客户端删掉当前单元 → 题库 173→163，**静默缩水且无任何提示**。官方答案（绘本/作业
    //   自带的答案键）本身稳定（不是"会改题改答案"的抓包答案），删掉只是客户端腾空间。
    // 规则：① **只收官方来源**（Src 以 -短对话/-长对话/-作业 结尾），绝不含 抓包/实时；
    //       ② 有界（OfficialMax，超出丢最旧）；③ 用户可 ClearOfficial() 清空；
    //       ④ 读取侧独立校验（非法条目直接丢，坏值不进内存）+ 成功路径回写自愈（Build 后按当前
    //          真实集合重写文件 → 历史坏值/失效值自然淘汰）。
    private static readonly List<BankItem> _official = new();
    static bool _officialLoaded;
    const int OfficialMax = 20000;

    /// <summary>官方答案快照条数（供界面显示）。</summary>
    public static int OfficialCount { get { lock (_gate) return _official.Count; } }

    /// <summary>是否为「官方来源」条目（绘本短/长对话、作业）。抓包/实时不算。</summary>
    static bool IsOfficialSrc(string src) =>
        src.EndsWith("-短对话", StringComparison.Ordinal)
        || src.EndsWith("-长对话", StringComparison.Ordinal)
        || src.EndsWith("-作业", StringComparison.Ordinal);
    public static IReadOnlyList<BankItem> Items => _bank;
    public static int Count => _bank.Count;

    // AnswerTexts() 会被 DomEngine 每轮每题调用；全库遍历去重必须缓存，否则每轮白做几千次。
    static readonly object _gate = new();
    static int _ver;
    static List<string>? _ansCache;
    static int _ansCacheVer = -1;

    static readonly JsonDocumentOptions JsonOpts = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    public static int Build(string resourcesDir)
    {
        if (string.IsNullOrWhiteSpace(resourcesDir) || !Directory.Exists(resourcesDir)) return 0;
        var flipDir = Path.Combine(Path.GetDirectoryName(resourcesDir.TrimEnd('\\')) ?? "", "flipbooks");
        // 缓存键必须覆盖"课程目录内容变化"：新落盘的 paper/correctAnswer 只改课程子目录的 mtime，
        // 不改 resourcesDir/flipDir 自身 —— 仅用目录 mtime 会漏掉新数据（旧 bug：题库永不刷新）
        string key = resourcesDir + "|" + DirTreeStamp(resourcesDir) + "|" + (Directory.Exists(flipDir) ? DirTreeStamp(flipDir) : 0);
        if (_bankKey == key && _bank.Count > 0) return _bank.Count;

        var bank = new List<BankItem>();
        void Add(string src, string qt, IEnumerable<string> opts, string ans, string srcFile)
        {
            if (string.IsNullOrWhiteSpace(qt)) return;
            bank.Add(new BankItem
            {
                Src = src,
                SrcFile = srcFile,
                Qt = StripTags(qt),
                Opts = opts.Select(StripTags).Where(x => !string.IsNullOrWhiteSpace(x)).ToList(),
                Ans = (ans ?? "").Trim(),
            });
        }

        // ---- flipbooks：每个单元 page1.js（短对话）+ questions/*（长对话材料）----
        if (Directory.Exists(flipDir))
        {
            foreach (var bookDir in Directory.EnumerateDirectories(flipDir))
            {
                foreach (var unitDir in Directory.EnumerateDirectories(bookDir))
                {
                    string unitName = Path.GetFileName(unitDir);
                    string p1 = Path.Combine(unitDir, "1", "page1.js.u3enc");
                    if (File.Exists(p1))
                    {
                        try
                        {
                            var root = ParsePc(CryptoService.DecryptFile(p1));
                            if (root.HasValue && root.Value.TryGetProperty("slides", out var slides) && slides.ValueKind == JsonValueKind.Array)
                                foreach (var s in slides.EnumerateArray())
                                    if (s.TryGetProperty("questionList", out var ql) && ql.ValueKind == JsonValueKind.Array)
                                        foreach (var q in ql.EnumerateArray())
                                            Add(unitName[..Math.Min(10, unitName.Length)] + "-短对话",
                                                Text(q, "question_text"), OptsOf(q), Text(q, "answer_text"), p1);
                        }
                        catch { }
                    }

                    string qd = Path.Combine(unitDir, "1", "questions");
                    if (Directory.Exists(qd))
                    {
                        foreach (var g in Directory.EnumerateDirectories(qd))
                        {
                            string f = Path.Combine(g, "questionData.js.u3enc");
                            if (!File.Exists(f)) continue;
                            try
                            {
                                var root = ParsePc(CryptoService.DecryptFile(f));
                                if (root.HasValue && root.Value.TryGetProperty("questionObj", out var qo))
                                {
                                    string tag = unitName[..Math.Min(10, unitName.Length)] + "-长对话";
                                    // 形态①：questionObj.questions_list 是数组（一页多题）
                                    if (qo.TryGetProperty("questions_list", out var list) && list.ValueKind == JsonValueKind.Array)
                                        foreach (var q in list.EnumerateArray())
                                            Add(tag, Text(q, "question_text"), OptsOf(q), Text(q, "answer_text"), f);
                                    // 形态②：questionObj 本身就是一道题（question_text / options / answer_text 同级）
                                    // 旧实现只认形态①，这类题目**一道都进不了题库**——实测 180 个文件里 80 个是形态②，
                                    // 用户侧就表现为「未找到待作答选项」。补上这个分支即可。
                                    // 设 TXW_NO_SINGLE=1 可临时关掉（用于 A/B 对比修复前后的入库量）
                                    else if (Environment.GetEnvironmentVariable("TXW_NO_SINGLE") != "1")
                                    {
                                        var sOpts = OptsOf(qo).ToList();
                                        var sAns = Text(qo, "answer_text");
                                        // 形态②里混着「跟读/朗读」这类无选项、无答案的题（实测 qtype 110）：
                                        // 它们入库后只有题干，匹配时会给出"命中但答案为空"的假匹配 → 只在有选项或有答案时入库
                                        if (sOpts.Count > 0 || sAns.Length > 0)
                                            Add(tag, Text(qo, "question_text"), sOpts, sAns, f);
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
        }

        // ---- resources：每个课程 paper.xml（题目 element type="3"）+ correctAnswer.xml（答案按 element id 关联）----
        // v2.1.19 重写：此前用正则全文匹配 <question_text>/<options>，会把听力材料 attachment CDATA
        // 内嵌的 XML 也抓进来，导致题干带 "]]>" 残留、选项带 "<![CDATA[...]]>" 包装、题目-选项错位
        // （实测 3 题干 vs 12 options 块），部分课程甚至 0 题入库 —— 用户题匹配不上。
        // 现在：XmlDocument 只取 <element type="3"> 题目节点；<answers> 从 correctAnswer.xml 按 id 关联。
        foreach (var courseDir in Directory.EnumerateDirectories(resourcesDir))
        {
            // 与 ScanService 保持一致：cache / personal_practice 是客户端缓存与自主练习目录，不入库
            if (Path.GetFileName(courseDir) is "cache" or "personal_practice") continue;
            string paper = Path.Combine(courseDir, "paper.xml.u3enc");
            if (!File.Exists(paper)) continue;
            try
            {
                var doc = new XmlDocument();
                doc.LoadXml(CryptoService.DecryptFile(paper));

                // 答案表：correctAnswer.xml.u3enc 的 <element id=...><answers>字母</answers>
                var ansMap = new Dictionary<string, string>();
                string ca = Path.Combine(courseDir, "correctAnswer.xml.u3enc");
                if (File.Exists(ca))
                {
                    try
                    {
                        var adoc = new XmlDocument();
                        adoc.LoadXml(CryptoService.DecryptFile(ca));
                        foreach (XmlElement el in adoc.SelectNodes("//element")!)
                        {
                            var id = el.GetAttribute("id");
                            var ans = el.SelectSingleNode("answers")?.InnerText?.Trim();
                            if (id.Length > 0 && !string.IsNullOrEmpty(ans)) ansMap[id] = ans;
                        }
                    }
                    catch { }
                }

                string courseTag = Path.GetFileName(courseDir);
                courseTag = courseTag[..Math.Min(8, courseTag.Length)] + "-作业";
                var nodes = doc.SelectNodes("//element[@type='3']");
                if (nodes == null) continue;
                foreach (XmlElement el in nodes.Cast<XmlElement>())
                {
                    string qt = el.SelectSingleNode("question_text")?.InnerText ?? "";
                    qt = StripTags(qt);
                    if (qt.Length == 0) continue;
                    var opts = new List<string>();
                    var on = el.SelectSingleNode("options");
                    if (on != null)
                        foreach (XmlNode op in on.SelectNodes("option")!)
                        {
                            string o = StripTags(op.InnerText);
                            if (o.Length > 0) opts.Add(o);
                        }
                    string ans = ansMap.TryGetValue(el.GetAttribute("id"), out var a) ? a : "";
                    Add(courseTag, qt, opts, ans, paper);
                }
            }
            catch { }
        }

        // 重放外部缓存条目（抓包答案）：扫描题库整体替换后，持久缓存的抓包条目不能丢
        var existKeys = new HashSet<string>(bank.Select(b => NormKey(b.Qt)));
        foreach (var e in _external)
            if (existKeys.Add(NormKey(e.Qt))) bank.Add(e);

        // 重放官方答案快照：**客户端会删 flipbooks**，删掉后官方答案从快照补回。
        // 注意顺序与优先级：扫描结果**永远优先**（existKeys 只在新键时才补），快照仅"填缺"，
        // 因此只要课程数据还在客户端上，用的就是磁盘上的最新值 —— 不会用快照覆盖新数据。
        LoadOfficial();
        int fromSnapshot = 0;
        foreach (var o in _official)
            if (existKeys.Add(NormKey(o.Qt))) { bank.Add(o); fromSnapshot++; }
        if (fromSnapshot > 0)
            try { LogFiles.Session($"官方答案快照补回 {fromSnapshot} 条（扫描库缺，客户端可能已清理 flipbooks）"); } catch { }

        // 自愈回写：快照 = 本次「扫描 + 补回」后的**规范官方条目**（坏值/失效值自然淘汰）。
        // 规范集合与写入文件、内存缓存三者同源，保证「存→取」等量（不会每轮缩水）。
        var offNow = CanonOfficial(bank);
        SaveOfficial(offNow);
        lock (_gate) { _official.Clear(); _official.AddRange(offNow); }

        _bank = bank;
        _bankKey = key;
        _ver++;
        return _bank.Count;
    }

    /// <summary>题库中所有带答案的选项内容（去重），供兜底匹配使用。
    /// 结果按题库版本缓存 —— DomEngine 每轮每题都会取一次，返回值<b>只读</b>，调用方不要修改。</summary>
    public static List<string> AnswerTexts()
    {
        lock (_gate)
        {
            if (_ansCache != null && _ansCacheVer == _ver) return _ansCache;
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var b in _bank)
            {
                int i = "ABCD".IndexOf(b.Ans, StringComparison.Ordinal);
                if (i >= 0 && i < b.Opts.Count) set.Add(b.Opts[i]);
            }
            _ansCache = set.ToList();
            _ansCacheVer = _ver;
            return _ansCache;
        }
    }

    /// <summary>
    /// 把外部来源（如「无痕下载接管」抓包解析出的答案）并入题库，供「自动回答」视觉引擎匹配。
    /// 抓包答案只有选项文本、没有选项字母，统一记为 Opts=[答案文本] / Ans="A"，
    /// 这样 AnswerTexts() 会自动把答案文本纳入待选集合，自动回答无需重启即可用上。
    /// </summary>
    public static int MergeExternal(IEnumerable<(string qt, string ans)> items, string src = "抓包")
    {
        var added = 0;
        var exist = new HashSet<string>(_bank.Select(b => NormKey(b.Qt)));
        foreach (var (qt, ans) in items)
        {
            var q = (qt ?? "").Trim();
            var a = (ans ?? "").Trim();
            if (q.Length < 4 || a.Length == 0) continue;
            if (!exist.Add(NormKey(q))) continue;
            var item = new BankItem { Src = src, SrcFile = src, Qt = q, Opts = new List<string> { a }, Ans = "A" };
            _bank.Add(item);
            _external.Add(item);   // 同步留存：Build 重建后自动重放
            added++;
        }
        if (added > 0) _ver++;
        return added;
    }

    /// <summary>清空外部缓存条目（用户主动清空答案缓存时调用）。</summary>
    public static void ClearExternal()
    {
        _external.Clear();
        _bank.RemoveAll(b => b.Src == "抓包");
        _ver++;
    }

    /// <summary>清空官方答案快照（内存 + 磁盘）。用户主动清空时调用。</summary>
    public static void ClearOfficial()
    {
        lock (_gate) _official.Clear();
        _officialLoaded = true;
        try { if (File.Exists(AppPaths.OfficialBankPath)) File.Delete(AppPaths.OfficialBankPath); } catch { }
        _ver++;
    }

    /// <summary>装载官方答案快照（只读一次）。**读取侧独立校验**：字段不合法一律丢弃，绝不把坏值带进内存。</summary>
    static void LoadOfficial()
    {
        if (_officialLoaded) return;
        _officialLoaded = true;
        try
        {
            string path = AppPaths.OfficialBankPath;
            if (!File.Exists(path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                if (!e.TryGetProperty("q", out var qv) || qv.ValueKind != JsonValueKind.String) continue;
                string qt = (qv.GetString() ?? "").Trim();
                if (qt.Length < 4) continue;
                var opts = new List<string>();
                if (e.TryGetProperty("o", out var ov) && ov.ValueKind == JsonValueKind.Array)
                    foreach (var o in ov.EnumerateArray())
                        if (o.ValueKind == JsonValueKind.String) opts.Add(o.GetString() ?? "");
                string ans = e.TryGetProperty("a", out var av) && av.ValueKind == JsonValueKind.String ? (av.GetString() ?? "").Trim() : "";
                string src = e.TryGetProperty("s", out var sv) && sv.ValueKind == JsonValueKind.String ? (sv.GetString() ?? "") : "";
                if (!IsOfficialSrc(src)) continue;                       // 快照里混进抓包/实时 → 丢弃
                if (opts.Count == 0 && ans.Length == 0) continue;        // 只有题干、无答案 → 无价值
                _official.Add(new BankItem { Src = src, SrcFile = "official-bank.json", Qt = qt, Opts = opts, Ans = ans });
            }
        }
        catch { }
    }

    /// <summary>回写官方答案快照（有界：超出上限丢最旧）。**成功路径自愈**：只写当前真实集合，
    /// 历史坏值/失效值因不在集合内而被淘汰。</summary>
    /// <summary>规范化官方条目集合：只留**有用**的（有选项 或 有答案）官方来源条目、按题干去重
    /// （优先保留带答案的）、并按 OfficialMax 截断。文件与内存共用同一份，保证「存→取」等量。</summary>
    static List<BankItem> CanonOfficial(IEnumerable<BankItem> src)
    {
        var byKey = new Dictionary<string, BankItem>(StringComparer.Ordinal);
        foreach (var b in src)
        {
            if (!IsOfficialSrc(b.Src)) continue;
            if (b.Opts.Count == 0 && b.Ans.Length == 0) continue;   // 答不了任何题，只添伪覆盖噪声
            string k = NormKey(b.Qt);
            if (k.Length == 0) continue;
            if (byKey.TryGetValue(k, out var ex))
            {
                if (string.IsNullOrEmpty(ex.Ans) && !string.IsNullOrEmpty(b.Ans)) byKey[k] = b;
            }
            else byKey[k] = b;
        }
        var list = byKey.Values.ToList();
        if (list.Count > OfficialMax) list = list.Skip(list.Count - OfficialMax).ToList();
        return list;
    }

    /// <summary>回写官方答案快照（有界）。**成功路径自愈**：只写当前规范集合，
    /// 历史坏值/失效值因不在集合内而被淘汰。</summary>
    static void SaveOfficial(List<BankItem> officialEntries)
    {
        try
        {
            string json = JsonSerializer.Serialize(officialEntries.Select(b => new { q = b.Qt, o = b.Opts, a = b.Ans, s = b.Src }).ToList());
            string path = AppPaths.OfficialBankPath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, json);
        }
        catch { }
    }

    // ==================== 实时答案暂存区（host 劫持「最新一次」抓包） ====================
    // 🔴 为什么不直接把抓包答案并入题库：
    //   **题目是会变的** —— 同一题干在不同课程、或同一次重做里，答案可能完全不一样
    //   （甚至选项文本一字不差，只有听力原文不同；单词词库才适合"只增不减"）。
    //   抓包答案一旦直接并入题库，题库里就会长期留着"同名题干 + 旧答案"的条目 →
    //   自动回答要么点到旧答案，要么被"答案原文精确命中"命中两条不同答案、一次点两个选项。
    //
    // 规则（用户定的口径）：
    //   ① 抓包答案只进这里：**只存内存，不落盘、不并入 _bank**；
    //   ② 自动回答**优先**用这里（命中即止，不回退题库）；未命中才回退题库匹配；
    //   ③ 直到「停止接管 / 自动回答结束 / 关闭软件」时才并入题库
    //      （MiniCloudService.CommitLiveAnswers，见 UiBridge 的三处调用点）。
    private static readonly List<BankItem> _live = new();

    /// <summary>实时答案暂存区条数（供界面显示）。</summary>
    public static int LiveCount { get { lock (_gate) return _live.Count; } }

    /// <summary>实时答案暂存区快照（只读复制：调用方遍历时写线程可能正在写入）。</summary>
    public static List<BankItem> LiveSnapshot() { lock (_gate) return new List<BankItem>(_live); }

    /// <summary>
    /// 写入实时答案。同一题干<b>以最新一次抓包为准</b>（后到的覆盖先到的）；不同题干在同一轮会话内累积，不清空。
    /// 条目形态与题库一致（Opts=[答案文本] / Ans="A"），从而可复用 Matcher.MatchBank 的匹配口径。
    /// </summary>
    /// <returns>本次新写入 / 内容有更新的条数。</returns>
    public static int SetLive(IEnumerable<(string qt, string ans)> items)
    {
        int n = 0;
        lock (_gate)
        {
            var idx = new Dictionary<string, BankItem>(StringComparer.Ordinal);
            foreach (var it in _live) idx[NormKey(it.Qt)] = it;
            foreach (var (qt, ans) in items)
            {
                var q = (qt ?? "").Trim();
                var a = (ans ?? "").Trim();
                if (q.Length < 4 || a.Length == 0) continue;
                var k = NormKey(q);
                if (k.Length == 0) continue;
                if (idx.TryGetValue(k, out var ex))
                {
                    // 同题干：答案变了才动（听力重做时同一题干的答案会变，这里必须让新的覆盖旧的）
                    if (ex.Opts.Count == 0 || ex.Opts[0] != a) { ex.Opts = new List<string> { a }; n++; }
                }
                else
                {
                    var it = new BankItem { Src = "实时", SrcFile = "实时", Qt = q, Opts = new List<string> { a }, Ans = "A" };
                    _live.Add(it);
                    idx[k] = it;
                    n++;
                }
            }
        }
        return n;
    }

    /// <summary>在实时答案里匹配（口径与题库匹配完全一致）。暂存区为空 → 返回 null（= 未命中，调用方应回退题库）。</summary>
    public static MatchResult? MatchLive(string qt, List<string> opts)
    {
        var snap = LiveSnapshot();
        return snap.Count == 0 ? null : Matcher.MatchBank(snap, qt, opts);
    }

    /// <summary>取出并清空实时答案（供"本轮结束后并入题库"使用）。</summary>
    public static List<(string qt, string ans)> TakeLive()
    {
        lock (_gate)
        {
            var list = new List<(string, string)>();
            foreach (var x in _live)
                if (x.Opts.Count > 0 && x.Opts[0].Length > 0) list.Add((x.Qt, x.Opts[0]));
            _live.Clear();
            return list;
        }
    }

    /// <summary>丢弃实时答案（不并入题库）。</summary>
    public static void ClearLive() { lock (_gate) _live.Clear(); }

    internal static string NormKey(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var t = StripTags(s).ToLowerInvariant();
        return Regex.Replace(t, @"[^a-z0-9\u4e00-\u9fff]+", "");
    }

    // ---------- 工具 ----------
    /// <summary>目录自身 + 全部一级子目录的最大 mtime（Ticks）——子目录内容变化会更新子目录 mtime。</summary>
    static long DirTreeStamp(string dir)
    {
        long max = 0;
        try
        {
            max = Directory.GetLastWriteTimeUtc(dir).Ticks;
            foreach (var d in Directory.EnumerateDirectories(dir))
            {
                long t = Directory.GetLastWriteTimeUtc(d).Ticks;
                if (t > max) max = t;
            }
        }
        catch { }
        return max;
    }

    public static string StripTags(string s) =>
        string.IsNullOrEmpty(s) ? "" : Regex.Replace(Regex.Replace(s, "<[^>]*>", " "), @"\s+", " ").Trim();

    /// <summary>question_text 可能是字符串，也可能是 {text:...}</summary>
    static string Text(JsonElement q, string prop)
    {
        if (!q.TryGetProperty(prop, out var v)) return "";
        if (v.ValueKind == JsonValueKind.String) return v.GetString() ?? "";
        if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("text", out var t)) return t.GetString() ?? "";
        return "";
    }

    static List<string> OptsOf(JsonElement q)
    {
        var list = new List<string>();
        if (q.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Array)
            foreach (var op in o.EnumerateArray())
            {
                if (op.ValueKind == JsonValueKind.String) list.Add(op.GetString() ?? "");
                else if (op.TryGetProperty("content", out var c)) list.Add(c.GetString() ?? "");
            }
        return list;
    }

    /// <summary>
    /// 解密后内容是 JS 字面量（var pageConfig = {...};）。这里做花括号配对提取出对象体再按 JSON 解析，
    /// 替代 Node 版的 eval()，避免引入脚本引擎。
    /// </summary>
    internal static JsonElement? ParsePc(string js)
    {
        int start = -1;
        int idx = js.IndexOf("pageConfig", StringComparison.Ordinal);
        if (idx >= 0) start = js.IndexOf('{', idx);
        start = start >= 0 ? start : js.IndexOf('{');
        if (start < 0) return null;

        // 括号配对：同时跟踪 " 与 ' 两种字符串（原只认 "，JS 字面量用 ' 时会被 } 提前截断）
        int depth = 0; char inStr = '\0'; bool esc = false;
        for (int i = start; i < js.Length; i++)
        {
            char c = js[i];
            if (inStr != '\0')
            {
                if (esc) esc = false;
                else if (c == '\\') esc = true;
                else if (c == inStr) inStr = '\0';
                continue;
            }
            if (c == '"' || c == '\'') inStr = c;
            else if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                {
                    string json = js[start..(i + 1)];
                    try { return JsonDocument.Parse(json, JsonOpts).RootElement.Clone(); }
                    catch
                    {
                        // 兜底：JS 字面量（键未加引号 / 单引号串 / 尾逗号）。
                        // 取证结论：当前 198 个真实文件（生产 22 + 历史 backup 176）全部是合法 JSON、0 失败
                        // —— 本分支属**防御性**，防客户端改格式后 ParsePc 返回 null 被上游 catch{} 静默吞掉
                        // （表现为「题库突然 0 题」，极难察觉）。
                        try { return JsonDocument.Parse(JsToJsonLiteral(json), JsonOpts).RootElement.Clone(); }
                        catch { return null; }
                    }
                }
            }
        }
        return null;
    }

    /// <summary>
    /// 把 JS 对象字面量改写成 JSON：给未加引号的键补引号、单引号串转双引号串、去尾逗号。
    /// 纯词法改写（不 eval、不引入脚本引擎）；对已是合法 JSON 的输入是幂等的。
    /// 新增：与 <see cref="MiniCloudService"/> 共用同一实现 —— 原先那份私有 JsToJson 在
    /// 「双引号串闭合」分支把收尾引号又转义了一遍（`sb.Append("\\\"")`），会让字符串永不闭合，
    /// 属**潜在** bug（真实数据都走 JSON 首次解析成功，从未触发）。
    /// </summary>
    internal static string JsToJsonLiteral(string js)
    {
        var sb = new StringBuilder(js.Length + 64);
        bool inS = false, inD = false, esc = false;
        for (int i = 0; i < js.Length; i++)
        {
            char ch = js[i];
            if (esc) { sb.Append(ch); esc = false; continue; }
            if (ch == '\\') { sb.Append(ch); esc = true; continue; }
            if (inS)                                   // 单引号串 → 双引号串（内层 " 需转义）
            {
                if (ch == '\'') { inS = false; sb.Append('"'); }
                else sb.Append(ch == '"' ? "\\\"" : ch);
                continue;
            }
            if (inD) { sb.Append(ch); if (ch == '"') inD = false; continue; }   // ← 修正：闭合引号只写一次
            if (ch == '\'') { inS = true; sb.Append('"'); continue; }
            if (ch == '"') { inD = true; sb.Append('"'); continue; }
            if (ch == '{' || ch == ',')
            {
                sb.Append(ch);
                int k = i + 1;
                while (k < js.Length && char.IsWhiteSpace(js[k])) k++;
                if (k < js.Length && (char.IsLetter(js[k]) || js[k] == '_' || js[k] == '$'))
                {
                    int m = k;
                    while (m < js.Length && (char.IsLetterOrDigit(js[m]) || js[m] == '_' || js[m] == '$')) m++;
                    int w = m;
                    while (w < js.Length && char.IsWhiteSpace(js[w])) w++;
                    if (w < js.Length && js[w] == ':')
                    {
                        sb.Append(js, i + 1, k - i - 1);
                        sb.Append('"').Append(js, k, m - k).Append('"');
                        i = m - 1;
                    }
                }
                continue;
            }
            sb.Append(ch);
        }
        return Regex.Replace(sb.ToString(), @",\s*(?=[}\]])", "");   // 去尾逗号
    }
}
