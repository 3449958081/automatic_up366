using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TxwExtract.Core;

/// <summary>
/// DOM 自动答题引擎（新增）：通过 CDP（Chrome DevTools Protocol）直连客户端页面，
/// 直接读取 DOM 节点判题作答 —— 不依赖屏幕像素/OCR，不受客户端版式、字号、配色、渲染影响。
/// 客户端必须由本工具以调试开关启动（--remote-debugging-port-u3=9222，客户端源码级改名开关，
/// 见 _research/DOM可行性研究结论.md）。OCR 视觉引擎（AutoEngine）保留为降级方案，两者互不依赖。
/// 页面 DOM 约定（选项/选中态/填空/翻页）为对客户端页面结构的事实描述，实现代码全部自研。
/// </summary>
public sealed class DomEngine
{
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private CdpClient? _cdp;
    private string? _targetLabel;

    /// <summary>拟人化行为（思考延迟 / 鼠标轨迹 / 真实点击 / 回看 / 改选项）。强度由 AppConfig 注入。</summary>
    public HumanBehavior Human { get; } = new();

    /// <summary>主 frame 的 frameId。坐标点击只在工作帧 == 主 frame 时启用（iframe 回退 JS 点击）。</summary>
    private string _mainFrameId = "";
    private bool _humanFrameWarned;
    /// <summary>本会话是否已把客户端窗口切到前台（真人作答时窗口在前台；只做一次，避免反复抢焦点）。</summary>
    private bool _focusedClient;
    /// <summary>本页是否已做过「回看」模拟（每页最多一次，避免反复上滚影响作答）。</summary>
    private bool _reviewedPage;
    /// <summary>本页是否已做过「读题停顿」（每页一次；后续轮次用题间短停顿）。</summary>
    private bool _readPausedPage;
    /// <summary>本页是否已做过「提交前检查停顿」（每页一次）。</summary>
    private bool _submitPausePage;
    /// <summary>本页是否已「通读滚动到底」（每页一次；不做的话滚动条永远停在顶部，是明显的机器特征）。</summary>
    private bool _walkedPage;
    /// <summary>最近一次读到的主 frame 视口尺寸（CSS 像素），供「点击后把鼠标移开」计算右半屏落点。</summary>
    private double _lastVw, _lastVh;
    /// <summary>错误率（百分比，0 = 满分）。启动时从 config 读一次。</summary>
    private int _errorRatePer100;
    /// <summary>本页已触发过几次「滚轮下拉通读」。翻页判定靠页面签名，若页面有倒计时/播放进度，
    /// 签名会自己变 → 可能误判成"换屏"而无限下拉。用次数上限兜底，超了就强制进入推进/提交。</summary>
    private int _walkTries;
    /// <summary>本页已「纠结」过的题（Key）。同一题最多纠结一次，避免重试轮次把概率放大。</summary>
    private readonly HashSet<string> _hoveredKeys = new(StringComparer.Ordinal);
    /// <summary>本页是否已尝试过「自动播放音频」（每页一次，避免把正在播的音频点成暂停）。</summary>
    private bool _audioTriedPage;
    /// <summary>本页音频总时长（秒，0=无/未探测到）。</summary>
    private double _audioDurSec;
    /// <summary>算目标时刻时用的题数（题数变化则重算）。</summary>
    private int _audioTargetCount = -1;
    /// <summary>题目 Key → 目标作答时刻（秒）。按题数均分音频时长 + ±10% 正态偏移。</summary>
    private readonly Dictionary<string, double> _audioTargets = new(StringComparer.Ordinal);
    /// <summary>音频时间门控连续等待轮数（防音频暂停/异常时永远不答）。</summary>
    private int _audioGateRounds;
    /// <summary>本页音频是否曾进入"播放中"状态。单题场景靠它判断"播完"（播完后图标会变回播放三角、进度可能归零）。</summary>
    private bool _audioEverPlayedPage;

    // 选择器多级降级（研究结论要求）：题干/选项/填空各备选依次尝试
    // 加入课程包诊断测试组件（U3CompoLib，u3-qst-opt 系，见 _research/dump 实测 DOM）
    private const string OptSel =
        ".u3-option__content.is-text, .u3-option__content--default, .u3-option-img, .u3-qst-opt";
    private const string QtSel =
        ".u3-question-text, .u3-question-stem, .u3-stem, [class*=\"question-stem\"], .u3-choice__question--text, .u3-fillblank-base__cont, .u3-qst-text-cont";
    private const string NoSel =
        ".u3-question-no, .u3-question__no, [class*=\"question-no\"], .u3-input__prepared, .u3-input__prepead, .u3-qst-num, .u3-question-container__ques-order--number";
    private const string InputSel =
        ".u3-input__content--input input, .u3-input__content input, .u3-input__content--input, input[type=\"text\"], textarea.u3-translate__textarea";

    /// <summary>**冻结判定的唯一定义**（内联进各脚本）——"能否作答"的编码点。
    /// 客户端 <c>toggleFreeze()</c> / 冻结逻辑把 <c>u3-disable</c> 加在题目容器/组件上（exam-zdcs.js 实证；
    /// 冻结前置条件 = 学生 ∧ ¬提交型页 ∧ ¬练习模式）。判定：元素自身或**任一祖先**（≤40 层）带
    /// <c>u3-disable</c>（或 disabled 属性）→ 冻结，**不得作答**。
    /// ⚠️ 以前三处脚本各写一份 <c>closest('.u3compo-qst,.u3-drag-blank,.u3-qst-ans')</c>，加固时只改了一处
    /// → 点击/填空路径仍漏判（同根因多处改一处的典型，2026-10-02 用户反馈"不能答的时候一直答"）。</summary>
    private const string JsFrozenBody = @"try {
    let n = el, d = 0;
    while (n && n.classList && d < 40) {
      if (n.classList.contains('u3-disable')) return true;
      n = n.parentElement; d++;
    }
    return false;
  } catch (e) { return false; }";

    private const int MaxNoTargetRounds = 15; // 调试端口连续不可达多少轮后判停
    private const int IntervalFloorMs = 800;  // DOM 读取一轮毫秒级完成，轮询下限远低于 OCR 的 5s

    // 受信任滚轮的单步 deltaY（px）。原为 160 —— 用户实测「不是不下滑，是下滑幅度太小」，
    //   要求幅度 **≥1.5×** 才够把半屏以下的题真正拉进视口（见 _research/_scroll_probe：夹具把
    //   deltaY×0.6 转成 transform 位移，故 160→96px/步、240→144px/步）。两处滚轮派发共用本常量，
    //   避免「同根因多处改一处」的前车之鉴（RevealBelowAsync + TryAdvance 视口外按钮滚入）。
    // 2026-12-06：滚轮步长对齐 OCR 板块（WinApi.ScrollWindow 是 6 行 × 120 = 720px/次）。
    //   原 240px 实测"下拉幅度不足"：浏览器还会把滚轮请求打折（请求 720 实际只走 ~480，约 0.67×），
    //   240 请求实际只走 ~160px，一屏 780px 要滚 5 次才够，看着就是"没怎么动"。
    private const int WheelStepPx = 720;

    private string? _pkLastQ;      // PK 防卡死：连续多轮同一题未推进则告警
    private int _pkSameCount;
    private int _emptyRounds;      // 连续无题轮数（≥3 强制重挑 target，PK 活动开新页）

    // 原先这里有一整套「重试计数生命周期」机制（_clickAttempts / MaxAttempts / 翻页清零 /
    //   题目重现清零 / 0→N 转换清零），**已整体删除** —— 它的本质是拿「我点了几次」当「答不答」的依据。
    //   现在唯一判据是客户端标记（u3-disable / u3-selected / u3-right|u3-wrong），每轮重读，不靠计数。
    private int _submitTries;                             // 空转期提交次数（节流，防连点）
    private string _ansCursor = "";                       // 一轮多题时的**轮转游标**（上一轮作答到的题 Key）
    // 推进**只按客户端自己的条件**判，不再用"点失败就退避 N 轮"的糊法（用户口径）。
    //   客户端实证（exam-zdcs.js `Xt()` 分页绑定）：正式模式（¬isPractise）且非提交型页（¬M）时，
    //   点"下一页"只 `lt.slideNext()` 滑一下 swiper、并弹「还没有播放这里的音频，暂时不能作答哟~」，
    //   **流程步（de()）不推进** → 引擎每轮去点它 = 页面一直往后滑（用户侧"一直下一页"）。
    //   判据（照抄客户端）：`可点"下一页"推进 ⟺ M(window.pageData.submit) || pageConfig.isPractise`；
    //   其余时候**不点下一页**，只等客户端自己推进（音频停止/倒计时结束会调 `ve()`）。
    private int _clientBlockedAdvance;                    // 连续「客户端条件不允许推进」轮数（仅用于限频日志）

    /// <summary>把「是否存在 / 是否被冻结」渲染成日志片段。</summary>
    private static string FmtDis(bool found, bool dis) => !found ? "无" : (dis ? "禁用" : "可用");
    private const int SubmitTriesCap = 3;
    private string _lastContentUrl = "";                  // 上次含题目内容的目标页 URL（回退时优先，防挂到客户端壳页）

    // v1.5.x：就绪/稳定门控（settle）—— 页面结构连续 ≥2 轮一致才作答，
    // 避免「客户端尚未进入可作答状态 / 翻页加载过渡中」就抢答（反作弊：作答时机须与题面呈现一致）
    private string? _settleSig;
    private int _settleStable;

    // v1.5.x：长页防漏答（P1 回归加固）—— 视口下方未答题的「滚动呈现」有界重试。
    // 翻页（页面签名变化）时复位；单页内最多尝试 RevealMaxTries 次滚动后必 fallthrough 推进，绝不卡死。
    // 🔴 2 → **5**（用户 2026-09-30 口径）。理由：只给 2 次就必须把单步幅度开得很大才能
    //   滚到内容，而幅度一大就容易**一步越过题目**（滚过头 → 题目跑到视口上方、不再被判为「视口内」→ 漏答）。
    //   多给几次、每次幅度适中，比"少次数 + 大步伐"更稳。结构性问题（no-target/wheel-ineffective 等）
    //   仍会立刻用尽次数（见 DoRoundAsync），不会白耗轮次。
    private int _revealTries;
    private bool _revealWarned;
    private int _lastSwiperIndex = -999;
    private const int RevealMaxTries = 5;
    // 偶发 CDP 故障（丢 ack / 连接失效）后置位 —— 下一轮强制重挂页面目标再重试。
    // 依据：2026-09-30 实测第 84 轮 Input.dispatchMouseEvent 4s 超时（同一时刻 Runtime.evaluate 仍 1ms 返回），
    // 属偶发丢 ack；旧代码把它当"结构性滚不动"直接放行 → 该题永久漏答。
    private bool _forceReattach;

    // 「无进展」守卫 —— swiper 索引在 flipbook 上恒为 -1，翻页检测不能只靠它。
    // PageSig = 活动页文本指纹（页内一致的稳定标识），它变化即视为真的翻页了 → 复位守卫。
    // 连续 StallRoundsBeforeForce 轮既无答复、也无推进（按钮点不到/页面不动）→ 强制再试一次并告警。
    private string _lastPageSig = "";
    private int _stallRounds;
    private const int StallRoundsBeforeForce = 5;

    // 🔴 本页「有未答题但连续多轮一个都没命中」—— 到点就放行推进。
    //   原实现只 `NotFound++` 然后无限等：匹配不上 = 既不答也不翻页（用户反馈「多几次之后就不翻页」）。
    //   这是**进度兜底**，不是答题判据（答不答仍由客户端标记决定）；日志会明确写「可能未答」。
    private int _unmatchedRounds;
    private const int UnmatchedAdvanceAfter = 6;

    // ---- 帧上下文：题目可能在跨域 iframe / shadow DOM 里，仅探主文档会漏 ----
    // 每轮对页面全部 frame（Page.getFrameTree，跨域含内）建隔离世界后逐帧探测；
    // 「工作帧」= 探测到题目内容最多的帧，后续点击/填空/翻页全部定向到该上下文。
    private sealed class FrameCtx { public string Id = ""; public string Url = ""; public long Ctx; }
    private sealed class FrameProbe { public FrameCtx F = new(); public DomSnapshot S = new(); }
    private readonly Dictionary<string, long> _worlds = new();   // frameId → isolated world executionContextId
    private FrameCtx? _work;                                     // 当前工作帧

    private static int FrameScore(DomSnapshot s) =>
        (s.HasPk ? 1000 : 0)
        + s.Questions.Sum(q => Math.Max(q.Opts.Count, q.Inputs.Count)) * 10
        + (s.Questions.Count > 0 ? 5 : 0);

    /// <summary>枚举页面全部 frame 并确保各有一个隔离世界（复用缓存；rebuild=true 强制重建）。</summary>
    // 帧级探测失败原因（只报一次，避免刷屏）；帧级链路禁用后永久走主文档
    private string _frameFailReason = "";
    private bool _frameFailLogged;
    private bool _framesDisabled;

    private async Task<List<FrameCtx>> EnsureFramesAsync(CdpClient cdp, bool rebuild = false)
    {
        List<CdpClient.FrameInfo> frames;
        try { frames = await cdp.GetFramesAsync(); }
        catch (Exception e)
        {
            if (_frameFailReason.Length == 0) _frameFailReason = "getFrameTree失败: " + Trunc(e.Message, 80);
            return new List<FrameCtx>();
        }
        var keep = frames.Select(f => f.Id).ToHashSet();
        if (frames.Count > 0) _mainFrameId = frames[0].Id;   // 首帧即主 frame（Page.getFrameTree 先序遍历）
        foreach (var k in _worlds.Keys.Where(k => !keep.Contains(k)).ToList()) _worlds.Remove(k);

        var list = new List<FrameCtx>();
        foreach (var f in frames)
        {
            long ctx = -1;
            if (!rebuild && _worlds.TryGetValue(f.Id, out var cached) && cached > 0) ctx = cached;
            if (ctx <= 0)
            {
                try { ctx = await cdp.CreateIsolatedWorldAsync(f.Id); }
                catch (Exception e)
                {
                    if (_frameFailReason.Length == 0) _frameFailReason = "createIsolatedWorld失败(" + Trunc(f.Url, 40) + "): " + Trunc(e.Message, 80);
                    continue;
                }
                if (ctx <= 0) continue;
                _worlds[f.Id] = ctx;
            }
            list.Add(new FrameCtx { Id = f.Id, Url = f.Url, Ctx = ctx });
        }
        return list;
    }

    /// <summary>全帧探测：逐帧执行探针脚本，返回有快照的帧列表。
    /// 帧级链路（getFrameTree/隔离世界/contextId 求值）任一环失败即**永久降级**为主文档直连
    /// （与 行为一致；坏 contextId 可能导致 CEF 直接断开 WebSocket，故不重试帧级消息），
    /// 失败原因写日志（只报一次）。</summary>
    private async Task<List<FrameProbe>> ProbeAllFramesAsync(CdpClient cdp)
    {
        var res = new List<FrameProbe>();
        if (!_framesDisabled)
        {
            var frames = await EnsureFramesAsync(cdp);
            if (frames.Count == 0)
            {
                // getFrameTree 失败或隔离世界全部创建失败 —— 永久降级
                if (!_frameFailLogged)
                {
                    _frameFailLogged = true; _framesDisabled = true;
                    Emit($"帧级探测不可用（{Trunc(_frameFailReason, 100)}）—— 已降级为主文档探测");
                }
            }
            else
            {
                bool evalFail = false;
                string evalFailMsg = "";
                foreach (var f in frames)
                {
                    string json;
                    try { json = await cdp.EvaluateStringAsync(ProbeScript(), 10000, f.Ctx); }
                    catch (Exception e)
                    {
                        _worlds[f.Id] = -1; evalFail = true;
                        if (evalFailMsg.Length == 0) evalFailMsg = Trunc(e.Message, 90);
                        continue;   // 上下文已随导航销毁
                    }
                    var s = ParseSnapshot(json);
                    if (s == null) continue;
                    res.Add(new FrameProbe { F = f, S = s });
                }
                if (res.Count > 0) return res;
                if (evalFail && !_frameFailLogged)
                {
                    _frameFailLogged = true; _framesDisabled = true;
                    Emit($"帧级求值异常（{Trunc(evalFailMsg, 100)}）—— 已降级为主文档探测");
                }
                else if (!evalFail && !_frameFailLogged && _frameFailReason.Length > 0)
                {
                    _frameFailLogged = true; _framesDisabled = true;
                    Emit($"帧级探测无结果（{Trunc(_frameFailReason, 100)}）—— 已降级为主文档探测");
                }
            }
        }

        // 降级 / 回退：主文档直连（无 contextId，与 行为一致）
        try
        {
            string json = await cdp.EvaluateStringAsync(ProbeScript(), 10000);
            var s = ParseSnapshot(json);
            if (s != null)
                res.Add(new FrameProbe { F = new FrameCtx { Id = "main", Url = "(主文档)", Ctx = -1 }, S = s });
        }
        catch { }
        return res;
    }

    public bool Running => _cts != null && !_cts.IsCancellationRequested;
    /// <summary>当前 CDP 连接（供环境自检做页面侧只读检查；未连接为 null）。</summary>
    public CdpClient? LiveCdp => _cdp;
    /// <summary>最近的点击间隔样本（ms），供节奏规律性审计。</summary>
    public IReadOnlyList<double> ClickIntervals => Human.Intervals;
    public int Round { get; private set; }
    public int Clicked { get; private set; }
    public int NotFound { get; private set; }
    public int UnchangedRounds { get; private set; }
    public int PagesTurned { get; private set; }
    public DateTime StartedAt { get; private set; }

    public event Action<string>? Log;
    public event Action<List<OcrLine>, string>? Preview;   // 复用前端预览通道展示 DOM 快照
    public event Action<StopReason, string>? Stopped;

    private void Emit(string msg)
    {
        string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg;
        Log?.Invoke(line);
    }

    /// <summary>目标页 URL 是否像「课程包做题页」（flipbook / exam 页），用于回退页优选。
    /// 客户端壳页是 <c>local://res/index.html</c>，命中不了任何一项 → rank 最低。</summary>
    private static bool IsFlipbookUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) return false;
        return url.IndexOf("/flipbooks/", StringComparison.OrdinalIgnoreCase) >= 0
            || url.IndexOf("exam", StringComparison.OrdinalIgnoreCase) >= 0
            || url.IndexOf("book", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>运行期间周期重建题库的扫描目录（空 = 不重建）。用户反馈「做新题匹配不上」：
    /// 客户端下载新课程后 .u3enc 落盘，但题库只在 Start 时构建一次，运行中永远看不到新题。</summary>
    public string BankScanDir { get; set; } = "";
    private int _bankRefreshRound = -999;

    /// <summary>启动。port 为客户端调试端口（9222）；minConf/intervalMs 语义与 OCR 引擎一致。</summary>
    public void Start(int port, ConfLevel minConf, int intervalMs)
    {
        if (Running) return;
        if (intervalMs < IntervalFloorMs) intervalMs = IntervalFloorMs;
        _cts = new CancellationTokenSource();
        Round = 0; Clicked = 0; NotFound = 0; UnchangedRounds = 0; PagesTurned = 0;
        _settleSig = null; _settleStable = 0;
        _revealTries = 0; _revealWarned = false; _lastSwiperIndex = -999;
        _lastPageSig = ""; _stallRounds = 0; _unmatchedRounds = 0;
        _submitTries = 0; _lastContentUrl = "";
        _clientBlockedAdvance = 0;
        _walkTries = 0;
        _hoveredKeys.Clear();
        _bankRefreshRound = -999;
        _errorRatePer100 = Math.Clamp(AppPaths.Load().ErrorRate, 0, 100);
        _reviewedPage = false; _readPausedPage = false;
        Human.Reset();   // 会话边界：清掉上一次会话留下的节奏历史，否则首个间隔会是个离群值
        _cdp?.Dispose(); _cdp = null; _targetLabel = null;
        StartedAt = DateTime.Now;
        string humanName = Human.Level switch { 0 => "关", 1 => "轻", 2 => "常规", _ => "高" };
        Emit($"DOM 引擎启动（CDP 端口 {port}，间隔 {intervalMs}ms，最低置信度={minConf.Name()}）"
             + $"｜拟人化={humanName}"
             + (Human.Enabled ? $"（改选项={(Human.AllowRevise ? "开" : "关")}，回看={(Human.AllowReview ? "开" : "关")}）" : ""));
        _loop = Task.Run(() => LoopAsync(port, minConf, intervalMs, _cts.Token));
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        Stopped?.Invoke(StopReason.Manual, "已请求停止");
        Emit("正在停止…");
    }

    private async Task LoopAsync(int port, ConfLevel minConf, int intervalMs, CancellationToken token)
    {
        int noTargetRounds = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    var outcome = await DoRoundAsync(port, minConf, token);
                    if (outcome == RoundOutcome.End)
                    {
                        Stopped?.Invoke(StopReason.EndDetected,
                            $"检测到成绩/得分页，完成 ✅（共 {Round} 轮，点击 {Clicked} 次，翻页 {PagesTurned} 页）");
                        _cts?.Cancel();
                        return;
                    }
                    if (outcome == RoundOutcome.NoTarget)
                    {
                        noTargetRounds++;
                        if (noTargetRounds == 1)
                            Emit($"未发现客户端调试端口（{port}）—— 请先【完全退出客户端】，再用本工具「启动客户端」按钮（DOM 模式）重新启动");
                        if (noTargetRounds >= MaxNoTargetRounds)
                        {
                            Stopped?.Invoke(StopReason.NoWindow,
                                $"连续 {noTargetRounds} 轮无法连接客户端调试端口 —— 请用 DOM 模式重启客户端后重试");
                            _cts?.Cancel();
                            return;
                        }
                    }
                    else noTargetRounds = 0;
                }
                catch (Exception ex)
                {
                    // 连接级异常：丢弃当前 CDP 连接，下一轮重新发现/附加
                    _cdp?.Dispose(); _cdp = null;
                    Emit("本轮异常（将自动重连）: " + ex.Message);
                }

                // 🔴 2026-12-05 修复「做新题匹配不上」：运行中每 20 轮（约 20 秒）检查一次题库。
                //   BankService.Build 内部按目录 mtime 做缓存键 —— 目录没变时是纯比较、开销极小；
                //   一旦客户端下载了新课程（.u3enc 落盘），这里就会重建，新题立刻可匹配。
                if (BankScanDir.Length > 0 && Round - _bankRefreshRound >= 20)
                {
                    _bankRefreshRound = Round;
                    try
                    {
                        int before = BankService.Count;
                        int now = BankService.Build(BankScanDir);
                        if (now > before)
                            Emit($"题库已刷新：{before} → {now} 题（检测到新落盘的课程数据）");
                    }
                    catch { /* 目录暂不可读等：忽略，下个周期再试 */ }
                }

                int wait = Math.Max(200, intervalMs - (int)sw.ElapsedMilliseconds);
                await Task.Delay(wait, token).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }
        catch (TaskCanceledException) { }
        catch (Exception ex) { Stopped?.Invoke(StopReason.Error, ex.Message); }
    }

    private enum RoundOutcome { Ok, End, NoTarget }

    // ---------------- 每轮主流程 ----------------

    private async Task<RoundOutcome> DoRoundAsync(int port, ConfLevel minConf, CancellationToken token)
    {
        // 连续 3 轮无题则强制重挑目标页（PK 等活动会开新 target，已附页面探不到）
        if (!await EnsureAttachedAsync(port, force: _emptyRounds >= 3 || _forceReattach)) return RoundOutcome.NoTarget;
        _forceReattach = false;   // 一次性消费（本轮已强制重挂过）
        var cdp = _cdp!;

        // 1) 全帧快照（题干/选项/选中态/填空/全文；跨域 iframe、shadow DOM 一并覆盖）
        var probes = await ProbeAllFramesAsync(cdp);
        if (probes.Count == 0) { Emit("页面快照解析失败（下一轮重试）"); return RoundOutcome.Ok; }

        // 2) 终止判定：成绩/得分页（全帧拼接全文，签名与 OCR 引擎同一套词表）
        string allText = string.Join("\n", probes.Select(p => p.S.FullText));
        if (IsEndPage(allText, out var endSig))
        {
            // 完成判定加一道**铁证** —— 页面上还有可作答题时，绝不停。
            //   词表里含「得分 / 正确率 / 查看回顾 …」，而 U3CompoLib 有**每题**的 .u3-qst-score
            //   （实证：toggleScore()/show() 会在作答后显示，模板就是「得分」+数字）
            //   → 只靠文本签名会在**答完第一题**就误判「完成」，把后面所有题丢掉。
            //   真正的结束页：题容器被客户端冻结（u3-disable）→ 我们的快照里 0 道可作答题。
            int answerable = probes.Sum(p => p.S?.Questions?.Count ?? 0);
            if (answerable > 0)
            {
                if (Round % 10 == 1)
                    Emit($"第 {Round} 轮: 命中结束页签名「{Trunc(endSig, 20)}」，但仍有 {answerable} 道可作答题 → 不判完成（防提前收工）");
            }
            else
            {
                Emit($"检测到成绩/得分页（签名“{Trunc(endSig, 24)}”）且已无可作答题 —— 自动回答完成 ✅");
                return RoundOutcome.End;
            }
        }

        // 3) 工作帧：题目内容最多的帧；其快照作为本轮快照
        var best = probes.OrderByDescending(p => FrameScore(p.S)).First();
        _work = best.F;
        var snap = best.S;

        // 翻页（swiper 索引变化）→ 复位「滚动呈现」重试计数，避免跨页误判残留（单页内不复位以保上界）
        // 同时复位「无进展」守卫。swiper 索引在很多 flipbook 上恒为 -1（无 Swiper 实例 /
        // 非标准容器），只靠索引复位会让守卫永不归零 → 推进被永久拦住。
        if ((snap.SwiperIndex >= 0 && snap.SwiperIndex != _lastSwiperIndex)
            || snap.PageSig != _lastPageSig)
        {
            _lastSwiperIndex = snap.SwiperIndex;
            _lastPageSig = snap.PageSig;
            _revealTries = 0; _revealWarned = false;
            _stallRounds = 0; _submitTries = 0; _unmatchedRounds = 0;
            // 翻页重置「轮转游标」（原先这里还清 _clickAttempts，已随计数机制一并删除）。
            //   正是「只有在另一页/重启后才恢复作答」的直接成因（2026-10-02 事故）。
            _ansCursor = "";
            _clientBlockedAdvance = 0;
            _reviewedPage = false;   // 新页允许再做一次「回看」模拟
            _readPausedPage = false; // 新页重新做一次读题停顿
            _submitPausePage = false;
            _walkedPage = false;
            _walkTries = 0;          // 新页重置下拉次数上限
            _hoveredKeys.Clear();    // 新页重置「每题最多纠结一次」
            _audioTriedPage = false; // 新页允许播一次音频
            _audioTargetCount = -1;  // 新页重算均分点
            _audioTargets.Clear();
            _audioGateRounds = 0;
            _audioEverPlayedPage = false;
        }

        // 4) DOM 预览（前端「最近识别到的屏幕文字」卡片；标注来源帧）
        string workTag = "";
        try { var u = _work.Url; workTag = u.Length > 46 ? u[^46..] : u; } catch { }
        Preview?.Invoke(snap.PreviewLines(), $"CDP: {Trunc(_targetLabel ?? "", 30)}{(workTag.Length > 0 ? " · " + workTag : "")}");

        Round++;

        // 5a) 把「静默 0 题」变成可诊断 —— 题容器存在但被客户端冻结（u3-disable）。
        //     典型场景：听力每段材料播放前客户端冻结全部题（exam-zdcs.js 实证）。
        if (snap.Questions.Count == 0 && snap.FrozenQst > 0 && Round % 10 == 1)
            Emit($"第 {Round} 轮: 检测到 {snap.FrozenQst} 个题容器，但客户端尚未允许作答（u3-disable）→ 等待放行，不抢答"
                 + (snap.CliOk ? $"｜客户端状态[练习={snap.CliIsPractise}, 提交页={snap.CliSubmitPage}, 学生={snap.CliIsStudent}, 放音={snap.CliPlaying}, 步骤={snap.CliPageLabel}]" : ""));

        // 5b) 开考倒计时 / 考试已结束 —— 不抢答也不急着翻页，只等。
        //     （exam-zdcs.js 实证：beginTime-Q>0 显示倒计时；Q>=endTime 置 E=已结束；比的是服务器时间）
        if (IsWaitState(snap.FullText, out var waitSig))
        {
            if (Round % 10 == 1) Emit($"第 {Round} 轮: 命中等待态「{Trunc(waitSig, 20)}」→ 不作答、不推进，等客户端放行");
            return RoundOutcome.Ok;
        }


        // 5) 全帧无题：输出结构诊断（帮助定位页面形态），等待用户进入做题页
        if (FrameScore(snap) == 0)
        {
            _emptyRounds++;
            if (Round % 10 == 1)
            {
                Emit($"第 {Round} 轮: 尚未检测到题目内容（已扫全部帧）—— 请在客户端中打开试卷/练习（听力/跟读题型会自动播放跳转）");
                DumpFrameDiag(probes);
            }
            return RoundOutcome.Ok;
        }
        _emptyRounds = 0;

        // 6) 单词PK：拼写页优先，其次选择页 —— 词库来自「无痕下载接管」抓取的词书接口
        if (snap.PkSpell) { await DoSpellPkAsync(snap); return RoundOutcome.Ok; }
        if (snap.HasPk) { await DoChoicePkAsync(snap); return RoundOutcome.Ok; }

        // 6.5) 就绪/稳定门控（settle）：页面结构需连续 ≥2 轮一致才作答，
        // 避免「客户端尚未进入可作答状态 / 翻页加载过渡中」就抢答（反作弊：作答时机须与题面呈现一致）
        string sig = StructSig(snap);
        if (sig != _settleSig) { _settleSig = sig; _settleStable = 1; }
        else _settleStable++;
        if (_settleStable < 2)
        {
            if (Round % 4 == 1)
                Emit($"第 {Round} 轮: 等待页面进入可作答/稳定状态（{_settleStable}/2），暂不作答");
            return RoundOutcome.Ok;
        }

        // 6.6) ⚠️ **「正在放音 → 暂不作答」门控已撤销**（引入，同日真机证伪）。
        //   真机反馈（2026-10-02 11:48，听力第一节）：**很多题在放音期间就允许作答**。
        //   原门控让引擎在放音期连续空转（实测 11:48:17–11:48:57 连报 9+ 轮「暂不作答」，约 45 秒），
        //   把当时已可作答的 Q1–Q5 全部耽误。
        //   结论：**放音 ≠ 不可作答**；"不能选"的唯一权威信号是题目容器上的 u3-disable（已被 frozen 门控覆盖）。
        //   仍保留 snap.CliPlaying 供诊断日志打印，但**不再据此阻断作答**。

        // 6.7) 自动播放本页听力音频（每页一次；只点"播放三角"，正在播绝不点）。
        //   2026-12-06 用户口径：我们从不手动播放音频 —— 听力题不播就等于没在听。
        //   只在主 frame 做（坐标是主视口 CSS 像素；iframe 内坐标换算代价高）。
        if (IsMainFrame())
        {
            try { await MaybePlayAudioAsync(cdp, token); }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        // 7) 选择题：逐题匹配答案 → 批量点击未选中的命中项
        var clickItems = new List<ClickItem>();
        foreach (var q in snap.Questions)
        {
            // 🔴 （用户口径·第 5 次重申）：本循环**不再有任何"我点了几次"的自记自账判据**。
            //   「答不答 / 答没答上」全部由**客户端自己的标记**决定，每轮重新读一次：
            //     能不能答  → u3-disable（JsFrozenBody，覆盖 .u3compo-qst/.u3-drag-blank/.u3-qst-ans；
            //                  不能答的题在 DecideChoice 之前就被 JsFrozenBody 过滤掉，进不到这里）
            //     答没答    → u3-selected / is-checked（ko.Checked，已选中就不点）
            //     答对没对  → u3-right / u3-wrong（客户端 validateAnswer() 打的批改标记；
            //                  客户端已定结果的题绝不再点）
            //   ⚠️ 不要在这里加回 MaxAttempts / 重试计数 / 时间窗 —— 那正是被要求删掉的东西。
            foreach (var (text, optId, via) in DecideChoice(q, minConf))
            {
                clickItems.Add(new ClickItem
                {
                    Qid = q.Qid,
                    OptId = optId,
                    Text = text,
                    Key = q.Key,
                    High = via.Contains("高置信", StringComparison.Ordinal) || via.Contains("答案键", StringComparison.Ordinal)
                });
                Emit($"第 {Round} 轮: 匹配到选项 “{Trunc(text, 40)}”（{via}，题 {Trunc(q.Num > 0 ? "#" + q.Num : q.Stem, 24)}）");
            }
        }
        // 节奏门控（用户口径）：一轮至多作答 **5 题**（原 2 题），每题仍走 220–700ms 随机停顿。
        //   🔴 并按「轮转游标」推进，而不是每轮都取**最前** N 题：
        //   原实现 `GroupBy(Qid).Take(N)` 只拿最前面 N 题 —— 若前几题点下去客户端**不记账**，
        //   引擎就会永远重复点它们、后面的题永远轮不到（真机反馈：一段音频对应好几题时"只答 2 道"）。
        const int MaxAnsPerRound = 5;
        if (clickItems.Count > MaxAnsPerRound)
        {
            var groups = clickItems.GroupBy(x => x.Qid).ToList();
            int start = 0;
            if (_ansCursor.Length > 0)
            {
                int i = groups.FindIndex(g => g.Key == _ansCursor);
                if (i >= 0) start = (i + 1) % groups.Count;   // 从上一轮停下的下一题接着来（环形）
            }
            int take = Math.Min(MaxAnsPerRound, groups.Count);
            var picked = new List<ClickItem>();
            for (int k = 0; k < take; k++) picked.AddRange(groups[(start + k) % groups.Count]);
            _ansCursor = groups[(start + take - 1) % groups.Count].Key;
            Emit($"第 {Round} 轮: 本轮命中 {clickItems.Count} 项，按节奏先作答 {picked.Count} 项（余下轮次继续）");
            clickItems = picked;
        }

        // 6.8) 拟人开启：按音频时长均分到每道题，在均分点（±10% 正态偏移）附近才作答。
        //   用户口径（2026-12-06）：探测音频长度 → 按题数均分 → 在均分点作答，偏移用正态分布、±10% 以内。
        //   未到目标时刻的题本轮先不答（继续听），绝不抢答；带轮数兜底防卡死。
        if (Human.Enabled && IsMainFrame() && clickItems.Count > 0)
        {
            var (auHas, auPlaying, auDur, auCur) = await ProbeAudioAsync(cdp, _work?.Ctx > 0 ? _work?.Ctx : null);
            if (auHas && auDur > 0)
            {
                if (_audioTargetCount != snap.Questions.Count)
                {
                    _audioDurSec = auDur;
                    RebuildAudioTargets(snap, auDur);
                    Emit($"第 {Round} 轮: 本页音频 {auDur:0} 秒 / {snap.Questions.Count} 题 → 按均分点作答（每点 ±10% 正态偏移）");
                }
                if (auCur >= 0)
                {
                    if (auPlaying) _audioEverPlayedPage = true;   // 记录"本页确实播放过"
                    var ready = new List<ClickItem>();
                    var waiting = new List<string>();
                    foreach (var it in clickItems)
                    {
                        if (!_audioTargets.TryGetValue(it.Key, out double t)) { ready.Add(it); continue; }
                        // 🔴 单题场景（用户口径）：必须等音频**播完**再作答，绝不提前。
                        //   "播完"的三重判据：① 进度到时长；② 曾播放过且现在已停（图标回到播放三角）；
                        //   ③ 播放器已不复存在（换页/销毁）。任一成立即视为播完。
                        if (_audioTargetCount == 1)
                        {
                            bool finished = auCur >= auDur - 0.4
                                         || (!auPlaying && _audioEverPlayedPage)
                                         || auDur <= 0;
                            if (finished) ready.Add(it);
                            else waiting.Add(auDur.ToString("0.0") + "s(播完)");
                            continue;
                        }
                        if (auCur + 0.35 < t) waiting.Add(t.ToString("0.0"));
                        else ready.Add(it);
                    }
                    if (waiting.Count > 0)
                    {
                        _audioGateRounds++;
                        if (_audioGateRounds <= 3 || Round % 10 == 1)
                            Emit($"第 {Round} 轮: 音频进度 {auCur:0.0}s，未到作答点（待 {string.Join("/", waiting.Take(3))}s）→ 继续听，暂不作答");
                        // 兜底：按音频时长放宽（单题 18 秒不能被 40 轮卡住，长音频也不能被提前放行）
                        int gateCap = Math.Max(60, (int)(auDur * 1.6) + 10);
                        if (_audioGateRounds > gateCap)
                        {
                            Emit($"第 {Round} 轮: 音频时间门控等待过久（>{gateCap} 轮）→ 放行作答（避免卡死）");
                            ready = clickItems; waiting.Clear(); _audioGateRounds = 0;
                        }
                        clickItems = ready;
                        if (clickItems.Count == 0) return RoundOutcome.Ok;   // 本轮只等音频
                    }
                    else _audioGateRounds = 0;
                }
            }
        }

        if (clickItems.Count > 0)
        {
            _unmatchedRounds = 0;   // 本轮确实命中了题 → 未命中计数清零
            var (clicked, verified) = await ClickOptionsAsync(clickItems);
            Clicked += clicked;
            Emit((clicked > 0
                ? $"已点击 {clicked} 个选项（累计 {Clicked}）"
                : "点击未投递成功（页面可能正在切换），下一轮重试"));
            // （用户口径「不能答就别试，试了就要快点」）：**删除 的「暂缓 30 轮」机制**。
            //   旧机制错在**用轮数去猜**客户端何时放行 —— 但「能否作答」是可直接读到的确定信号：
            //   点击前 `cand = visBoxA(el) && !frozenC(el)` 已用容器 `u3-disable`（JsFrozenBody，三类宿主）
            //   拦掉所有**被冻结**的题，它们根本不会进 clickItems。
            //   ⇒ 走到这里的 `verified == 0` 只可能是**点击本身没投递成功**（页面切换中/动画中/元素被重建），
            //     不是「客户端要等很多轮才允许」→ 正确处置是**下一轮立即重试**，而不是干等 30 轮。
            // 🔴 （用户口径·第 5 次重申）：**彻底不记我的点击账**。
            //   还留着「点不中就给该题自增重试计数、点满 8 次放弃」——那仍然是拿
            //   「我点了几次」当「答不答」的依据，正是用户指出的「不看客户端能不能答、
            //   也不看答没答上、硬靠点击」。现在整套 _clickAttempts/MaxAttempts 已删除。
            //   是否继续点，只由**每轮重新读到的客户端标记**决定：
            //     · u3-disable      → 不能答（点击脚本 cand 就拦掉，不会进 clickItems）
            //     · u3-selected     → 已答
            //     · u3-right/u3-wrong → 客户端已批改、已定结果
            //   点击没生效时如实说没生效，下一轮照常重读标记再决定，不靠计数。
            if (clicked > 0 && verified == 0)
            {
                Emit($"第 {Round} 轮: 已投递 {clicked} 项，但客户端未选中（页面切换中或未放行）→ 下一轮重新读客户端标记再决定"
                     + (snap.CliOk ? $"｜客户端状态[练习={snap.CliIsPractise}, 提交页={snap.CliSubmitPage}, 学生={snap.CliIsStudent}, 放音={snap.CliPlaying}, 步骤={snap.CliPageLabel}]" : ""));
            }
            else if (clicked > 0 && verified < clicked && Round % 10 == 1)
            {
                Emit($"第 {Round} 轮: {clicked} 项点击中 {clicked - verified} 项未确认选中（其余已生效）");
            }
            return RoundOutcome.Ok;
        }

        // 8) 填空题：题库命中 → 逐空填入 + 派发 input/change
        var fill = snap.Questions.FirstOrDefault(q => q.Inputs.Any(i => i.Length == 0));
        if (fill != null)
        {
            string? ans = DecideFill(fill, minConf);
            if (!string.IsNullOrEmpty(ans))
            {
                int n = await FillInputsAsync(ans);
                if (n > 0) { Clicked += n; Emit($"已填空 {n} 空: “{Trunc(ans, 40)}”"); }
                return RoundOutcome.Ok;
            }
            NotFound++;
            if (Round % 5 == 1)
                Emit($"第 {Round} 轮: 填空题未命中题库（题干: {Trunc(fill.Stem, 40)}）");
        }

        // 9) 长页防漏答（P1 回归加固）：本页视口下方尚有未答题 → 先滚动呈现、暂不推进，
        //    避免「答完可见题后提前翻页/提交」把折叠线以下题目漏答（长页版式；flipbook 紧凑分页通常不触发）。
        // 修复（翻页卡死根因）：原实现在重试用尽后仍会 `return RoundOutcome.Ok` 把当轮直接吞掉，
        // 且 `_revealTries` 只在 swiper 索引变化时复位——而 flipbook 的 swiper 索引恒为 -1，
        // 于是计数一次用尽后**永远**不再推进，翻页/提交按钮从此刻起再也点不到。
        // 现改为：重试用尽即「放行」推进（below 只统计本页，不再被他人页面的常驻题污染）。
        if (snap.OffscreenBelow > 0)
        {
            string revealWhy = "";
            bool transientPending = false;   // 本轮是**偶发**故障且还有重试机会 → 不是最终判定，不占"已告警"名额
            if (_revealTries < RevealMaxTries)
            {
                _revealTries++;
                var (scrolled, reason) = await RevealBelowAsync();
                revealWhy = reason;
                Emit($"第 {Round} 轮: 本页视口下方尚有未答题目（{snap.OffscreenBelow} 道），尝试滚动呈现（第 {_revealTries}/{RevealMaxTries} 次，scrolled={scrolled}，reason={reason}）");
                if (scrolled) return RoundOutcome.Ok;   // 滚动成功 → 下一轮重新探测（题目进入视口即可作答）
                // **结构性**原因（无可滚目标 / 滚轮无效 / 无坐标 …）再重试只会白耗轮次
                //   （每轮都会重新快照、向页面多打一次滚轮）→ 直接判定，不再空耗剩余重试。
                // **偶发**原因（probe-error / verify-error / wheel-error —— 如丢 ack 的 4s 超时）
                //   必须留给后续轮次再试，否则一题被永久漏答；同时置位「强制重挂目标」，排除"连接还在但已失效"。
                bool structural = reason is "no-target" or "no-viewport" or "no-coord" or "wheel-ineffective";
                bool transient = reason.StartsWith("wheel-error:", StringComparison.Ordinal)
                              || reason.StartsWith("probe-error:", StringComparison.Ordinal)
                              || reason == "verify-error";
                if (structural) _revealTries = RevealMaxTries;
                if (transient) _forceReattach = true;
                transientPending = transient && _revealTries < RevealMaxTries;
            }
            if (!_revealWarned && !transientPending)
            {
                _revealWarned = true;
                Emit($"第 {Round} 轮判定：本页视口下方仍有未答题目（{snap.OffscreenBelow} 道）且滚动不可行"
                     + (revealWhy.Length > 0 ? $"（{revealWhy}）" : "") + " —— 放行推进以免卡死（该部分可能漏答）");
            }
            // fallthrough：不 return，继续走推进逻辑
        }

        // 9) 推进：本页无可答内容 → 翻页 / 提交
        // 选择题作答判定改为「单选语义」—— **任一选项已选中即视为本题已答**。
        //   原判据 `Opts.Any(o => !o.Checked)`（"还有没选的项"）对单/多选题**永远为真**：
        //   点对一项后其余项必然仍是未选 → 本题被永远当成"未答"。
        //   实证（2026-09-30 session.log）：22:08:33 与 22:09:03 两次把**已作答**的同一道题
        //   当成「本页视口下方尚有未答题目（1 道）」反复滚动；22:09:38 起更是连续 80 秒
        //   「未找到满足置信度（≥中）的可作答项」空转（既不推进也不判完成）。
        //   多选题由 ⓪ 答案键把全部正确项点齐（多字母键逐项点），故"任一已选=已答"不会漏答多选。
        bool hasUnanswered = snap.Questions.Any(q => q.Opts.Count > 0 && !q.Opts.Any(o => o.Checked))
                          || snap.Questions.Any(q => q.Inputs.Any(i => i.Length == 0));
        // 若「无未答内容」但页面连续多轮毫无变化（既没点到按钮、也没翻页），
        // 说明推进链路失效（按钮不可见 / 索引不变 / 页面卡住）→ 强制走一次 TryAdvance 并告警，
        // 避免「静默空转」把用户的时间耗掉。
        if (!hasUnanswered || _stallRounds >= StallRoundsBeforeForce || _unmatchedRounds >= UnmatchedAdvanceAfter || snap.CliConfirmFound)
        {
            // 拟人：本页已答完 → 用滚轮下拉继续看下一屏（用户口径：**翻页就是滚轮下拉**）。
            //   原实现答完直接翻页，滚动条永远停在顶部 —— 「从没读过这页」本身就是可检测特征。
            //   🔴 2026-12-05：不再"每页只滚一次就算完"。WalkPageAsync 会分多段下拉、每段随机幅度并带回拉；
            //     若下拉导致换屏（页面签名变化）→ 下一轮按新页重新快照作答（_walkedPage 已随页面变化复位）；
            //     若三路信号都不变（到底）→ 置 _walkedPage 防止无限空转，再进入推进/提交。
            // 🔴 2026-12-05：**不再限定 Human.Enabled** —— 用户明确「翻页就是滚轮下拉」，
            //   它是推进的核心手段，拟人关闭时也必须滚（只是不做分段/回拉的花活）。
            //   次数上限：页面若有倒计时/播放进度，签名会自己变 → 会被误判成"换屏"而无限下拉。
            const int MaxWalkTries = 8;
            if (!hasUnanswered && !_walkedPage && !snap.CliConfirmFound && _walkTries < MaxWalkTries)
            {
                _walkTries++;
                var (moved, flipped) = await WalkPageAsync(cdp, token);
                if (moved)
                {
                    // 下拉真的产生了位移或换屏 → 允许下一轮继续（新页会复位 _walkedPage）
                    if (!flipped) _walkedPage = true;   // 同页内滚到底：本页不再重复滚
                    return RoundOutcome.Ok;
                }
                _walkedPage = true;                      // 完全滚不动（不足一屏/已到底）→ 不再尝试
            }
            // 🔴 **推进只按客户端自己的条件**（照抄客户端源码，不再用"点失败就退避"的糊法）。
            //   exam-zdcs.js `Xt()` 分页按钮绑定实证：
            //     nt.click(() => { if(M) slideNext(); else if(isPractise){…真翻…}
            //                      else { …slideNext(); showtoast("还没有播放这里的音频，暂时不能作答哟~") } })
            //   → 正式模式（¬isPractise）且非提交型页（¬M）时，点"下一页"**流程不推进**（de() 不跑），
            //     只是 swiper 滑一下 + 弹"暂时不能作答" → 引擎每轮点它 = 页面一直往后滑（用户侧"一直下一页"）。
            //   判据：**可点"下一页" ⟺ M(提交型页) || isPractise(练习模式)**；否则不点下一页，等客户端自行推进
            //   （音频停止 / 倒计时结束，客户端自己会调 ve() 前进）。客户端条件读不到 = 未知 → 维持旧行为。
            //   ⚠️ 只在**页面确实存在** `.u3-pagination-button-next` 时按此判据拦 —— 证据只覆盖这种页面
            //   （exam-zdcs；exam-pc/examB-pc 没有这个按钮、推进机制未验证）→ 没有该按钮就维持旧行为。
            bool allowNext = !snap.CliOk || !snap.CliHasNextBtn || snap.CliIsPractise || snap.CliSubmitPage;
            // 提交：只在客户端**确实有**提交按钮时才点（别去猜别的按钮）；
            //   仍带 SubmitTriesCap 节流（实证空转期曾连点 20+ 次「提交」）。
            bool allowSubmit = _submitTries < SubmitTriesCap && (!snap.CliOk || snap.CliHasSubmit);

            if (!allowNext && !allowSubmit && !snap.CliConfirmFound)
            {
                _clientBlockedAdvance++;
                if (_clientBlockedAdvance <= 3 || Round % 10 == 1)
                    Emit($"第 {Round} 轮: 客户端条件不允许推进（练习={snap.CliIsPractise}, 提交页={snap.CliSubmitPage}, 学生={snap.CliIsStudent}"
                         + $", 下一页={FmtDis(snap.CliHasNextBtn, snap.CliNextDisabled)}, 提交={FmtDis(snap.CliHasSubmit, snap.CliSubmitDisabled)}, 步骤={snap.CliPageLabel}"
                         + (snap.CliToast.Length > 0 ? $", 提示=「{Trunc(snap.CliToast, 22)}」" : "")
                         + "）→ 不点下一页，等客户端自行推进");
                return RoundOutcome.Ok;
            }
            _clientBlockedAdvance = 0;

            bool forced = _stallRounds >= StallRoundsBeforeForce;
            if (forced && hasUnanswered)
                Emit($"第 {Round} 轮: 页面连续 {_stallRounds} 轮无进展且仍有未答题 —— 强制尝试翻页/提交以脱困");
            // 🔴 有未答题但连续多轮一个都没命中 → 放行推进（否则永远停在「未找到满足置信度」）。
            if (hasUnanswered && _unmatchedRounds >= UnmatchedAdvanceAfter)
                Emit($"第 {Round} 轮: 本页连续 {_unmatchedRounds} 轮有未答题但未命中题库（题库 {BankService.Count} 题）"
                     + " → 放行推进，避免卡死（该部分题目可能未答）");
            bool allowLineSubmit = _submitTries < SubmitTriesCap;   // 「提交本题」也走同一个尝试上限
            // 拟人：交卷前停顿一下（真人会从头扫一遍再点提交；答完最后一题 0.2 秒就交卷很扎眼）
            if (Human.Enabled && allowSubmit && !hasUnanswered && !snap.CliConfirmFound && !_submitPausePage)
            {
                _submitPausePage = true;
                Emit($"第 {Round} 轮: 提交前停顿（像人检查一遍已答内容）…");
                await Task.Delay(1300 + Random.Shared.Next(2400), token).ContinueWith(_ => { }, TaskScheduler.Default);
            }
            var (advanced, acted) = await TryAdvanceAsync(cdp, snap, allowNext, allowSubmit, allowLineSubmit);
            if (advanced)
            {
                PagesTurned++; _stallRounds = 0; _submitTries = 0; _unmatchedRounds = 0;
            }
            else
            {
                _stallRounds++;
                if (acted == "submit" || acted == "line-submit" || acted == "submit-confirm")
                {
                    _submitTries++;
                    if (_submitTries == SubmitTriesCap)
                        Emit($"第 {Round} 轮: 已连续 {SubmitTriesCap} 次点击「提交」页面无变化 → 停止再点提交（等页面自行跳转）");
                }
                // 前 3 次与之后每 10 轮提示一次，避免刷屏又不至于「完全没消息」
                if (_stallRounds <= 3 || Round % 10 == 1)
                    Emit($"第 {Round} 轮: 本页无未答内容，也未见可用的“下一页/提交”按钮 —— 等待页面变化（第 {_stallRounds} 轮；听力/跟读题型会自动播放跳转）");
            }
            return RoundOutcome.Ok;
        }

        // 10) 有未答内容但未命中 —— 计数并等待
        //   这里不能无限等。连续 UnmatchedAdvanceAfter 轮一个都没命中 → 下一轮放行推进
        //   （条件在 9) 的推进分支里），否则页面会永远卡在「未找到满足置信度」既不答也不翻。
        NotFound++;
        _unmatchedRounds++;
        if (Round % 5 == 1)
            Emit($"第 {Round} 轮: 未找到满足置信度（≥{minConf.Name()}）的可作答项（题库 {BankService.Count} 题）"
                 + (_unmatchedRounds > 0 ? $"；本页已连续 {_unmatchedRounds} 轮未命中，达 {UnmatchedAdvanceAfter} 轮将放行推进" : ""));
        return RoundOutcome.Ok;
    }

    /// <summary>把各帧的结构诊断（radio/选项类/shadow/iframe 计数 + 文本样例）打进日志，用于定位「检测不到题目」的页面形态。</summary>
    private void DumpFrameDiag(List<FrameProbe> probes)
    {
        foreach (var p in probes)
        {
            var d = p.S.Diag;
            if (d == null) continue;
            JsonElement dd = d.Value;
            string url = p.F.Url;
            if (url.Length > 56) url = "…" + url[^56..];
            if (url.Length == 0) url = "(主文档)";
            Emit($"诊断[{url}] radio={DV(dd, "radio")} checkbox={DV(dd, "cb")} *option*类={DV(dd, "optCls")} *question*类={DV(dd, "qCls")} u3选项={DV(dd, "u3opt")} 活动slide={DV(dd, "swActive")} shadow宿主={DV(dd, "shadow")} iframe={DV(dd, "iframes")}");
            string bodyCls = DV(dd, "bodyCls");
            if (bodyCls.Length > 0) Emit($"诊断[{url}] body.class: {Trunc(bodyCls, 90)}");
            string txt = DV(dd, "text");
            if (txt.Length > 0) Emit($"诊断[{url}] 文本样例: {Trunc(txt, 90)}");
        }
    }

    private static string DV(JsonElement d, string key)
    {
        try { if (d.TryGetProperty(key, out var v)) { var s = v.ToString(); return s ?? ""; } }
        catch { }
        return "";
    }

    // ---------------- 单词PK ----------------

    /// <summary>PK 同题多轮未推进的通用防护：返回 false 表示已卡死需跳过本轮作答。</summary>
    bool PkStuckGuard(string questionKey)
    {
        if (questionKey == _pkLastQ)
        {
            _pkSameCount++;
            if (_pkSameCount > 12)
            {
                if (_pkSameCount % 10 == 0)
                    Emit($"单词PK 同一题已连续 {_pkSameCount} 轮未推进（可能未命中词库或点击未生效），暂停该题作答");
                return false;
            }
            return true;
        }
        _pkLastQ = questionKey; _pkSameCount = 0;
        return true;
    }

    /// <summary>选择 PK：题面（单词或释义）→ WordBank 匹配 → 点击 .u3-pk-core__text 选项。</summary>
    private async Task DoChoicePkAsync(DomSnapshot snap)
    {
        if (snap.PkAudio || string.IsNullOrWhiteSpace(snap.PkCn))
        {
            // 听音模式题面是音频、无文本可读，词库无从匹配 —— 明确提示，不空转点击
            if (Round % 10 == 1) Emit("单词PK·听音模式：题面为音频，暂不支持自动作答（等待人工/跳过）");
            return;
        }
        if (!PkStuckGuard("C|" + Matcher_Priv_Norm(snap.PkCn))) return;
        // 该题的「首个处理轮」。判定明细只在首轮打印一行 —— 落盘后可以离线统计真实命中率；
        // 此前用 Round%5 抽样，样本残缺（同一题只会被抽到一部分），根本没法统计。
        bool firstRound = _pkSameCount == 0;
        if (WordBank.Count == 0)
        {
            if (Round % 10 == 1)
                Emit("单词PK词库为空 —— 请先在「无痕下载接管」运行时进入一次 PK/词书页面，词库会自动抓取");
            return;
        }
        var pick = WordBank.MatchChoiceEx(snap.PkCn, snap.PkOpts);
        if (pick == null) { NotFound++; return; }   // 仅「词库为空 / 无选项」才会为 null
        if (firstRound) Emit(PkChoiceDiag(snap, pick));
        int ok = await ClickPkChoiceAsync(pick.Answer);
        if (ok > 0)
        {
            Clicked++;
            Emit($"单词PK·选择: “{Trunc(snap.PkCn, 24)}” → “{Trunc(pick.Answer, 24)}”（{pick.Tier} {pick.Score:0}% / 分差 {pick.Gap:0}）");
        }
        else NotFound++;
    }

    /// <summary>
    /// 选择 PK 的单行判定明细（档位 / 分数 / 分差 / 原因 / 题面 / 选项）。每题只打一次，供离线统计命中率：
    /// 日志里 "单词PK·选择 命中*" 与其余档位（中置信/低置信/兜底）的行数之比即真实命中率与置信分布。
    /// 非「命中」档位再补一段候选词/义项诊断，便于定位词库缺口。
    /// </summary>
    private static string PkChoiceDiag(DomSnapshot snap, WordBank.Pick pick)
    {
        string head = $"{pick.Tier}“{Trunc(pick.Answer, 20)}”（{pick.Score:0}% / 次佳 {pick.Second:0} / 分差 {pick.Gap:0}"
                    + (pick.Reason.Length > 0 ? "；" + pick.Reason : "") + "）";
        string extra = "";
        if (!pick.Confident)
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(snap.PkCn, "[\u4e00-\u9fff]"))
            {
                var cs = WordBank.MatchMeaningToWords(snap.PkCn, 3);
                extra = cs.Count > 0
                    ? "｜候选词: " + string.Join("/", cs.Select(c => c.word))
                    : "｜词库无匹配释义（该义项未抓取到？）";
            }
            else
            {
                var ms = WordBank.MeaningsOf(snap.PkCn);
                extra = ms.Count > 0
                    ? "｜该词义项: " + string.Join("/", ms.Take(4))
                    : "｜词库无此单词（只需进入一次 PK 页面即可抓取词书）";
            }
        }
        return $"单词PK·选择 {head}｜题面: {Trunc(snap.PkCn, 40)}｜选项: {Trunc(string.Join(" | ", snap.PkOpts.Take(6)), 80)}{extra}";
    }

    /// <summary>拼写 PK：题面中文释义 → WordBank 查词 → 按序点击碎片拼出单词。</summary>
    private async Task DoSpellPkAsync(DomSnapshot snap)
    {
        if (!PkStuckGuard("S|" + Matcher_Priv_Norm(snap.SpellQ))) return;
        bool firstRound = _pkSameCount == 0;   // 同选择 PK：判定明细每题只记一行
        if (WordBank.Count == 0)
        {
            if (Round % 10 == 1)
                Emit("单词PK词库为空 —— 请先在「无痕下载接管」运行时进入一次 PK/词书页面，词库会自动抓取");
            return;
        }
        var hit = WordBank.MatchMeaningToWord(snap.SpellQ);
        if (firstRound)
            Emit(hit == null
                ? $"单词PK·拼写 未命中｜题面: {Trunc(snap.SpellQ, 40)}｜碎片: {Trunc(string.Join("/", snap.SpellFrags.Take(10)), 60)}"
                : $"单词PK·拼写 命中“{Trunc(hit.Value.word, 24)}”（{hit.Value.score:0}%）｜题面: {Trunc(snap.SpellQ, 40)}");
        if (hit == null) { NotFound++; return; }
        string word = hit.Value.word;
        int n = await ClickSpellFragmentsAsync(word);
        if (n > 0) { Clicked += n; Emit($"单词PK·拼写: “{Trunc(snap.SpellQ, 24)}” → “{word}”（点碎片 {n} 个）"); }
        else NotFound++;
    }

    /// <summary>点击选择 PK 选项（按文本定位；连点元素及两级父级确保命中处理器，与参考实现行为一致）。</summary>
    private async Task<int> ClickPkChoiceAsync(string want)
    {
        string script = @"
((want) => {
  const norm = s => (s || '').replace(/\s+/g, ' ').trim();
  const els = Array.from(document.querySelectorAll('.u3-pk-core__text'));
  const wn = norm(want);
  let el = els.find(e => norm(e.textContent) === wn)
        || els.find(e => { const t = norm(e.textContent); return t && t.includes(wn); });
  if (!el) return JSON.stringify({ clicked: 0 });
  el.click();
  try { if (el.parentElement) el.parentElement.click(); } catch (e) {}
  try { if (el.parentElement && el.parentElement.parentElement) el.parentElement.parentElement.click(); } catch (e) {}
  return JSON.stringify({ clicked: 1 });
})(" + JsonSerializer.Serialize(want) + @")";
        string json = await _cdp!.EvaluateStringAsync(script, 8000, _work?.Ctx);
        try
        {
            using var d = JsonDocument.Parse(json);
            return d.RootElement.TryGetProperty("clicked", out var c) ? c.GetInt32() : 0;
        }
        catch { return 0; }
    }

    /// <summary>拼写 PK：在页面内按碎片文本做 DFS 搜索能拼出目标单词的碎片序列，按序点击。
    /// 碎片点击后即从 DOM 移除（源码 v-if hasClick），必须每点一个重新定位，不能预抓元素循环点。</summary>
    private async Task<int> ClickSpellFragmentsAsync(string word)
    {
        string script = @"
((word) => {
  const norm = s => (s || '').toLowerCase().replace(/[^a-z]/g, '');
  const target = norm(word);
  const scope = document.querySelector('.u3-spell') || document;
  const grab = () => Array.from(scope.querySelectorAll('.u3-spell__answer-right'))
    .map(el => ({ el: el, t: norm(el.textContent) })).filter(x => x.t);
  const frags = grab();
  if (!frags.length || !target) return JSON.stringify({ clicked: 0, reason: 'no-frags' });
  // DFS 求碎片文本序列（可重复字母用不同碎片）
  let found = null;
  const dfs = (acc, seq) => {
    if (found) return;
    if (acc === target) { found = seq.slice(); return; }
    if (acc.length >= target.length) return;
    for (const f of frags) {
      const nt = acc + f.t;
      if (nt.length > target.length || !target.startsWith(nt)) continue;
      seq.push(f.t);
      dfs(nt, seq);
      if (found) return;
      seq.pop();
    }
  };
  dfs('', []);
  if (!found) return JSON.stringify({ clicked: 0, reason: 'no-seq' });
  // 逐步点击：每步重新抓剩余碎片（v-if 使已点碎片从 DOM 消失），匹配序列中当前段文本
  (async () => {
    for (const seg of found) {
      let done = false;
      for (let attempt = 0; attempt < 3 && !done; attempt++) {
        const cur = grab().filter(x => x.t === seg);
        if (cur.length > 0) { try { cur[0].el.click(); done = true; } catch (e) {} }
        if (!done) await new Promise(r => setTimeout(r, 250));
      }
      if (!done) return;
      await new Promise(r => setTimeout(r, 220));
    }
  })();
  return JSON.stringify({ clicked: found.length });
})(" + JsonSerializer.Serialize(word) + @")";
        string json = await _cdp!.EvaluateStringAsync(script, 8000, _work?.Ctx);
        try
        {
            using var d = JsonDocument.Parse(json);
            return d.RootElement.TryGetProperty("clicked", out var c) ? c.GetInt32() : 0;
        }
        catch { return 0; }
    }

    // ---------------- 附加管理 ----------------

    /// <summary>
    /// 让页面「认为」自己在前台 —— **不再真正把客户端窗口抢到前台**。
    /// 2026-12-05 用户反馈「现在似乎不能让天学网留在后台了？」：旧实现调 Page.bringToFront，
    /// 会把整个客户端窗口激活到前台，用户切走做别的事就被抢回来，体验很差。
    /// 改用 CDP 的 <c>Emulation.setFocusEmulationEnabled</c>：页面脚本看到 hasFocus=true，
    /// 但**窗口焦点不变**（用户可继续把客户端放后台）。
    /// 同时只做一次，失败静默（不支持的旧内核忽略即可，点击并不依赖前台）。
    /// </summary>
    private async Task MaybeFocusClientAsync(CdpClient cdp)
    {
        if (_focusedClient) return;
        _focusedClient = true;
        try
        {
            await cdp.CallAsync("Emulation.setFocusEmulationEnabled",
                "{\"enabled\":true}", 3000);
            Emit("已启用页面焦点模拟（客户端可继续留在后台，不抢窗口焦点）");
        }
        catch { /* 旧内核不支持该命令：忽略，不影响点击 */ }
    }

    private async Task<bool> EnsureAttachedAsync(int port, bool force = false)
    {
        if (!force && _cdp != null && _cdp.Connected && await _cdp.PingAsync()) return true;
        _cdp?.Dispose(); _cdp = null; _worlds.Clear(); _work = null;

        var pages = await CdpClient.ListPagesAsync(port);
        if (pages.Count == 0) return false;

        // 逐目标「全帧」探测：任一帧含题目内容即附加（题目常在跨域 iframe，仅探主文档会漏）
        CdpClient? fallback = null;
        string fallbackLabel = "";
        int fallbackRank = -1;   // 回退页优先级（越大越好）
        foreach (var p in pages)
        {
            var c = new CdpClient();
            try
            {
                await c.ConnectAsync(p.WsUrl);
                var probes = await ProbeAllFramesAsync(c);
                int best = probes.Count > 0 ? probes.Max(x => FrameScore(x.S)) : 0;
                string label = string.IsNullOrWhiteSpace(p.Title) ? p.Url : p.Title.Trim();
                if (best > 0)
                {
                    _cdp = c;
                    _targetLabel = label;
                    _lastContentUrl = p.Url;   // 记住"真正有题"的页，回退时优先它
                    Emit($"已附加页面目标: “{Trunc(label, 50)}”（帧 {probes.Count} 个，含题目内容）");
                    await MaybeFocusClientAsync(c);
                    return true;
                }
                // 无页面含题时**别随手挂"第一个"**——客户端壳页（local://res/index.html）会让引擎
                //   空转几十轮（2026-10-02 事故 10:29:47–10:33:18）。优先级：上次的做题页 > flipbook 页 > 其余。
                int rank = 0;
                if (_lastContentUrl.Length > 0 && p.Url == _lastContentUrl) rank = 3;
                else if (IsFlipbookUrl(p.Url)) rank = 2;
                if (rank > fallbackRank)
                {
                    fallback?.Dispose();
                    fallback = c; fallbackLabel = label; fallbackRank = rank;
                }
                else c.Dispose();
            }
            catch { c.Dispose(); }
        }

        // 没有页面带题目内容（如停在登录页/首页）—— 附加第一个可连目标等待用户进入做题页
        if (fallback != null)
        {
            _cdp = fallback;
            _targetLabel = fallbackLabel;
            if (Round % 10 == 0)
                Emit($"已附加页面: “{Trunc(fallbackLabel, 50)}”，尚未检测到题目内容 —— 请在客户端中打开试卷/练习");
            await MaybeFocusClientAsync(fallback);
            return true;
        }
        return false;
    }

    // ---------------- 页面快照 ----------------

    private sealed class DomOption
    {
        public string Clean = "";
        public bool Checked;
        public string OptId = "";
        // 客户端批改标记（U3CompoLib validateAnswer() 打的 u3-right / u3-wrong）
        public bool MarkedRight;
        public bool MarkedWrong;
    }
    private sealed class DomQuestion
    {
        public int Num;
        public string Stem = "";
        public List<DomOption> Opts = new();
        public List<string> Inputs = new();   // 当前值（空串 = 未填）
        // 课程包答案直读（.u3-qst-answer-cont 藏在 DOM，A-F 单字母）+ 题容器 question_id
        public string AnsKey = "";
        public string Qid = "";
        // 客户端是否已**判错**本题（存在带 u3-wrong 的选项）。
        //   客户端批改过的题 = 它已经收下了答案并判定结果 ⇒ 不该再点（点了只会改已提交的作答）。
        public bool JudgedWrong => Opts.Any(o => o.MarkedWrong);
        public string Key => (Num > 0 ? "#" + Num : "") + Matcher_Priv_Norm(Stem);
    }
    private sealed class DomSnapshot
    {
        public List<DomQuestion> Questions = new();
        // 活动页内被客户端冻结（u3-disable）的题容器数（用于诊断「0 题」的成因）
        public int FrozenQst;
        public bool HasSwiper;
        public int SwiperIndex = -1;
        // v1.5.x 长页防漏答：活动作用域内「视口下方（top >= vh - M）且含未选中选项」的题数（快照暴露，缺省 0）
        public int OffscreenBelow;
        // 他页（非活动 slide / 非活动作用域）的未答题数 —— 仅用于日志诊断，不参与推进阻断
        public int OffscreenOther;
        // 活动页指纹（题号+题干+选项文本，**不含选中态与页内计时**）。
        // swiper 索引恒为 -1 时用它判定「是否真的翻页了」→ 复位滚动重试与无进展守卫。
        public string PageSig = "";
        public string FullText = "";
        // （用户建议）：客户端自身状态 —— 实证 exam-zdcs.js：l=window, u=l.pageConfig；
        //   冻结前置条件 = o(学生) ∧ ¬M(pageData.submit) ∧ ¬isPractise。用作「是否作答时机」的依据之一。
        public bool CliOk;               // 探针是否成功读到客户端状态
        public bool CliIsPractise;       // window.pageConfig.isPractise（练习模式 → 不冻结）
        public bool CliSubmitPage;       // window.pageData.submit（=客户端 M：提交型页 → 不冻结）
        public bool CliIsStudent;        // u3Client.getClientInfo(true).isStudent（=客户端 o）
        public bool CliFreezeMode;       // o ∧ ¬M ∧ ¬isPractise：该页**会**冻结题目
        public bool CliHasNextBtn;       // 页面存在 .u3-pagination-button-next
        public bool CliNextDisabled;     // 该按钮被冻结（u3-disable）→ 客户端不放行翻页
        public bool CliHasSubmit;        // 页面存在 .submit-btn
        public bool CliSubmitDisabled;   // .submit-btn 被冻结（u3-disable）
        public bool CliSubmitVisible;    // .submit-btn 可见
        // 页面正显示「确认提交」二次确认（有未答题时点提交会弹）→ 必须优先确认，
        //   否则 hasUnanswered 会把推进分支挡住，弹窗永远没人点。
        public bool CliConfirmFound;
        public string CliToast = "";     // 正在显示的客户端提示条文本（如「还没有播放这里的音频，暂时不能作答哟~」）
        public bool CliPlaying;          // .examBar .play-img.playing（正在放音 → 题目冻结）
        // `.u3-cur-number` / `.u3-total-number` —— 客户端**步骤/页**进度（total = pageConfig.slides.length）。
        // ⚠️ **不是题数**（真机反馈 2026-10-02）：别拿它当"还剩几题"或题量依据。
        public string CliPageLabel = "";
        // 单词PK：选择 PK（题面 .u3-pk-core__cn / 选项 .u3-pk-core__text）与拼写 PK（.u3-spell*）
        public string PkCn = "";
        public List<string> PkOpts = new();
        public bool PkSpell;
        public bool PkAudio;   // 听音模式（题面是音频，无文本）
        public string SpellQ = "";
        public List<string> SpellFrags = new();
        public bool HasPk => PkSpell || (!string.IsNullOrEmpty(PkCn) && PkOpts.Count >= 2);
        // 通用兜底命中标志 + 结构诊断（0 题时由探针输出）
        public bool Generic;
        public JsonElement? Diag;

        public List<OcrLine> PreviewLines()
        {
            var lines = new List<OcrLine>();
            if (HasPk)
            {
                if (PkSpell) lines.Add(new OcrLine($"[单词PK·拼写] 题面: {SpellQ}  碎片×{SpellFrags.Count}", 0, 0, 0, 0));
                else lines.Add(new OcrLine($"[单词PK·选择] 题面: {PkCn}  选项: {string.Join(" / ", PkOpts)}", 0, 0, 0, 0));
                return lines;
            }
            foreach (var q in Questions)
            {
                string head = (q.Num > 0 ? q.Num + ". " : "") + q.Stem;
                if (head.Length > 0) lines.Add(new OcrLine(Trunc(head, 80), 0, 0, 0, 0));
                foreach (var o in q.Opts) lines.Add(new OcrLine((o.Checked ? "[已选] " : "[未选] ") + o.Clean, 0, 0, 0, 0));
                if (q.Inputs.Count > 0) lines.Add(new OcrLine("[填空×" + q.Inputs.Count + "] " + string.Join(" | ", q.Inputs.Select(i => i.Length == 0 ? "(空)" : i)), 0, 0, 0, 0));
            }
            return lines;
        }
    }

    /// <summary>页面内探针脚本（自研，）：在「本帧文档」内定位题目 ——
    /// ① u3 组件选择器（活动 swiper 页优先）；② 同源 iframe 与 open shadowRoot 一并探测；
    /// ③ 通用兜底：任意 radio/checkbox + 关联 label 文本按 name/最近容器分组（适配非 u3 组件的页面，如诊断测试）；
    /// ④ 全部落空时输出结构诊断（radio/option类/shadow/iframe 计数 + 文本样例），帮助定位页面形态。
    /// 输出 JSON。跨域 iframe 由引擎在帧级（隔离世界）执行本脚本覆盖，无需同源。</summary>
    private static string ProbeScript() => @"
(() => {
  const OPT_SEL = " + J(OptSel) + @";
  const QT_SEL = " + J(QtSel) + @";
  const NO_SEL = " + J(NoSel) + @";
  const INPUT_SEL = " + J(InputSel) + @";
  // v1.5.x 呈现门控：仅当元素真实与当前视口相交才算「可见」——离屏（翻页/滚动推到视口外的常驻题）不得作答
  // 修复：原来只判「垂直」相交。flipbook 的 swiper 是水平排列（8 个 slide 的 top 全是 -86、
  // 只靠 left 错开 880px），于是所有 slide 全部被判为「可见」——常驻题被反复答、below 被误计，
  // 推进（翻页/提交）永不触发。故补「水平」相交判定，并加 slide 宿主门控。
  const vw = window.innerWidth || document.documentElement.clientWidth || 0;
  const vis = el => { if (!el) return false; try { const r = el.getBoundingClientRect(); const st = getComputedStyle(el); if (r.width <= 1 || r.height <= 1 || st.visibility === 'hidden' || st.display === 'none') return false; const vh = window.innerHeight || document.documentElement.clientHeight || 0; if (vh > 0) { const M = 4; if (r.bottom <= -M || r.top >= vh + M) return false; } if (vw > 0) { const M = 4; if (r.right <= -M || r.left >= vw + M) return false; } return true; } catch (e) { return false; } };
  // 元素是否位于「当前呈现的 slide」内。常驻题散落在同文档各 slide 中，
  // 仅凭视口相交不足以排除，必须显式判宿主 slide 是否为 active。非 swiper 页面恒为 true。
  const inActiveSlide = el => { try { if (!el || !el.closest) return true; const s = el.closest('.swiper-slide'); return s ? s.classList.contains('swiper-slide-active') : true; } catch (e) { return true; } };
  const visA = el => vis(el) && inActiveSlide(el);
  // **不依赖视口**的候选过滤（只要有布局盒 + 在当前活动页即可）。
  //   依据：选项点击走 JS el.click()（与坐标无关），只有滚轮需要视口内坐标 —— 所以「题在视口外」
  //   不该妨碍读数/点选。一页内的题因此可以**一轮轮直接答完**，不必先滚动把题「滚进来」（用户口径）。
  //   ⚠️ 必须带 inActiveSlide：flipbook 各 slide 的常驻题 top 相同、只靠 left 错开，
  //      不加这层会把**别人页**的题读进来并作答（翻车原因）。
  const visBox = el => { try { const r = el.getBoundingClientRect(); const st = getComputedStyle(el); return r.width > 1 && r.height > 1 && st.display !== 'none' && st.visibility !== 'hidden'; } catch (e) { return false; } };
  const visBoxA = el => visBox(el) && inActiveSlide(el);
  // 🔴 客户端的「允许作答」编码点（v1/js/exam-zdcs.js 实证）：
  //   考试模式下音频未播完 → 给题目容器加 u3-disable（U3CompoLib 实证三类宿主：
  //   .u3compo-qst / .u3-drag-blank / .u3-qst-ans），翻页按钮同样被冻结；
  //   CSS 里 .u3-disable{pointer-events:none}。冻结期去点：JS click 会绕过 pointer-events
  //   把 u3-selected 加上，但客户端不记答案 → 我们这边重试烧光、冻结解除后也永不作答。
  //   所以：带 u3-disable 的题**一律不作为候选**（不答、不计未答、不触发滚动）。
  // 冻结判定（= 能否作答的编码点）**与其它脚本共用同一份实现**（C# JsFrozenBody），
  //   不再各写一份 closest(三类) —— 那正是「改一处漏两处」的根源。
  const frozen = el => { " + JsFrozenBody + @" };
  const cand = el => visBoxA(el) && !frozen(el);
  const normTxt = s => (s || '').replace(/\s+/g, ' ').trim();
  // 额外剔除「控件条 / 录音条」——实测 .u3-qst-controls-text（听录音/看原文/同类题）是**隐藏**
  //   UI 提示，却会被 textContent 原样读进来，把题干/选项文本顶替成提示词。同根因两处（题干、选项）一起改。
  const clean = el => { const c = el.cloneNode(true); c.querySelectorAll('.u3-audioPlayer, [slot*=audio], [class*=qst-controls], [class*=play-record]').forEach(e => e.remove()); return normTxt(c.textContent); };
  const isChecked = el => el.classList.contains('is-checked') || !!(el.closest('[class*=option]') && el.closest('[class*=option]').classList.contains('is-checked'));
  const stripLetter = t => { const m = t.match(/^([A-Fa-f])[.、)\s]+/); return m ? t.substring(m[0].length).trim() : t; };
  // 可见文本（innerText 会跳过 display:none 的内容；取不到再退回 textContent）。
  //   通用兜底原先用 clone + textContent —— 无视可见性，正是「题干被隐藏提示词顶替」的根因。
  const visTxt = el => { try { const t = (el && el.innerText != null) ? el.innerText : (el ? el.textContent : ''); return normTxt(t); } catch (e) { return normTxt(el ? el.textContent : ''); } };
  const isCtl = el => { try { return !!(el && el.closest && el.closest('[class*=qst-controls], [class*=play-record], [class*=audio]')); } catch (e) { return false; } };
  const isCheckedQst = el => { try { return el.classList.contains('u3-selected'); } catch (e) {} return false; };

  // 候选根：主文档 + 同源 iframe 文档 + 全部 open shadowRoot（含嵌套）
  const rootDocs = [document];
  document.querySelectorAll('iframe,frame').forEach(f => { try { const d = f.contentDocument; if (d && d.body) rootDocs.push(d); } catch (e) {} });
  const shadows = [];
  const walkShadows = n => { try { n.querySelectorAll('*').forEach(e => { if (e.shadowRoot) { shadows.push(e.shadowRoot); walkShadows(e.shadowRoot); } }); } catch (e) {} };
  rootDocs.forEach(d => walkShadows(d));

  // 选活动范围：优先顶层 swiper 活动页；顶层没有题目内容时依次尝试同源 iframe、shadow 根
  let scope = document.querySelector('.swiper-slide-active') || document.body;
  let optEls = Array.from(scope.querySelectorAll(OPT_SEL)).filter(cand);
  let inputEls = Array.from(scope.querySelectorAll(INPUT_SEL)).filter(cand);
  if (optEls.length === 0 && inputEls.length === 0) {
    for (const d of rootDocs) {
      if (d === document) continue;
      const s2 = (d.querySelector ? d.querySelector('.swiper-slide-active') : null) || d.body || d;
      const o2 = Array.from(s2.querySelectorAll(OPT_SEL)).filter(cand);
      if (o2.length >= 2) { scope = s2; optEls = o2; break; }
      const i2 = Array.from(s2.querySelectorAll(INPUT_SEL)).filter(cand);
      if (i2.length > 0) { scope = s2; inputEls = i2; break; }
    }
  }
  if (optEls.length === 0 && inputEls.length === 0) {
    for (const sh of shadows) {
      const o2 = Array.from(sh.querySelectorAll(OPT_SEL)).filter(cand);
      if (o2.length >= 2) { scope = sh; optEls = o2; break; }
      const i2 = Array.from(sh.querySelectorAll(INPUT_SEL)).filter(cand);
      if (i2.length > 0) { scope = sh; inputEls = i2; break; }
    }
  }

  // v1.5.x 长页防漏答（P1 回归加固）：统计活动作用域内「视口下方（top >= vh - M）且含未选中选项」的题数
  // 修复：原口径把**整个文档**的 .u3compo-qst 都算进来（scope 只是 querySelector 起点不同，
  // 用的是 document 级选择器）。flipbook 的 swiper 每页各带常驻题，水平离屏页的题 top 也会 >= vh，
  // 于是「他人页面的题」被误计为本页下方未答题 → 每轮触发滚动重试、用尽后 return 吞掉推进，
  // 「下一页」按钮（存在且可见）永远点不到。现按宿主区分：
  //   belowSelf  = 本页(scope)内、视口下方未答 → 才需要滚动呈现
  //   belowOther = 其他 slide / 其他作用域内的未答题 → 属他页，只作诊断，不得阻断推进
  let below = 0, belowOther = 0;
  // 单选语义 —— **任一选项已选中即视为本题已答**。
  //   原判据「存在未选中项」对单选永远为真（点对一项后其余项必然未选）→ 已作答的题被反复
  //   算成「下方未答」→ 反复触发滚动呈现（实证 session.log 22:08:33 / 22:09:03 两次「1 道」滚动）。
  const isUnansQ = qc => { const o = [...qc.querySelectorAll('.u3-qst-opt')]; if (!o.length) return false; return !qc.classList.contains('u3-disable') && !o.some(x => x.classList.contains('u3-selected') || x.classList.contains('is-checked')); };
  try {
    const vhB = window.innerHeight || document.documentElement.clientHeight || 0;
    if (vhB > 0) {
      // 本页：直接按 scope 归属 + 视口下方 + 在活动 slide 内
      scope.querySelectorAll('.u3compo-qst').forEach(qc => {
        try {
          const rb = qc.getBoundingClientRect();
          if (rb.top >= vhB - 4 && inActiveSlide(qc) && isUnansQ(qc)) below++;
        } catch (e) {}
      });
      // 他页：全文档剩余部分（用于日志诊断，不参与阻断）
      try {
        if (scope !== document) {
          document.querySelectorAll('.u3compo-qst').forEach(qc => {
            try { if (!scope.contains(qc) && isUnansQ(qc)) belowOther++; } catch (e) {}
          });
        }
      } catch (e) {}
    }
  } catch (e) {}

  // 选项分组为题：从每个选项向上找包含 ≥2 个可见选项的最近容器
  const isTop = el => !el || el.tagName === 'BODY' || el.tagName === 'HTML';
  const groups = [], seen = new Set();
  optEls.forEach((el, i) => {
    if (seen.has(i)) return;
    let container = scope, p = el.parentElement;
    while (p && p !== scope && !isTop(p)) {
      const n = Array.from(p.querySelectorAll(OPT_SEL)).filter(cand).length;
      if (n >= 2) { container = p; break; }
      p = p.parentElement;
    }
    let fc = container;
    const total = Array.from(container.querySelectorAll(OPT_SEL)).filter(cand).length;
    if (total > 6) {
      for (const ch of container.children) {
        const n = Array.from(ch.querySelectorAll(OPT_SEL)).filter(cand).length;
        if (n >= 2 && n <= 6) { fc = ch; break; }
      }
    }
    const members = [];
    optEls.forEach((o, j) => { if (!seen.has(j) && fc.contains(o)) { seen.add(j); members.push(o); } });
    if (members.length) groups.push(members);
  });

  const questions = [];
  // 从分组向上 ≤9 级找题号/题干（u3 与通用兜底共用）
  // 🔴 原为 ≤3 级 —— 实测「通用作答」页（.u3-choice__question--options）从
  //   .u3-option__content 到题目容器要 **8 层**：
  //   content → .u3-option → [disable] → --option → cell → options → ques-options → section → u3-question-container
  //   3 级够不到 → q.stem 恒为空、q.num=0（日志里「题 )」就是这么来的）。
  //   后果：只能按选项文本匹配（「题库中置信(仅选项)」），再叠加全库答案精确命中 → 同题两个答案。
  const extractStem = (members, q) => {
    let anc = members[0].parentElement;
    for (let up = 0; anc && up < 9 && !isTop(anc); up++) {
      if (members.every(m => anc.contains(m))) {
        // 🔴 一旦祖先已经包含**别的题**的选项，就说明爬过头了 —— 再往上取题干必然串题。
        //   本题选项数 = members.length；祖先内可见选项数更大 → 立刻停。
        try {
          const nOpt = Array.from(anc.querySelectorAll(OPT_SEL)).filter(cand).length;
          if (nOpt > members.length) break;
        } catch (e) {}
        if (!q.num) { try { const noEl = anc.querySelector(NO_SEL); if (noEl) { const v = parseInt(noEl.textContent.trim()); if (v > 0) q.num = v; } } catch (e) {} }
        if (!q.stem) {
          try {
            // 候选必须**可见**且不是控件条/录音条 —— 原先只排除「在选项里 / 包着选项」，
            //   于是隐藏的 UI 提示（.u3-qst-controls-text）一旦命中 QT_SEL 就会把题干顶替掉。
            const stemEl = Array.from(anc.querySelectorAll(QT_SEL)).find(e => !e.closest('[class*=option__content]') && !members.some(m => m.contains(e)) && visBox(e) && !isCtl(e));
            if (stemEl) { q.stem = clean(stemEl).substring(0, 200); if (q.stem) return; }
          } catch (e) {}
          // 通用兜底：公共祖先去掉选项文本后的剩余文本（题号常与题干同节点，如 “4. What does…”）
          // 改用**可见文本**（visTxt/innerText）并额外减去控件条文本 —— 原实现 clone+textContent
          //   会读进隐藏提示（实测题干被顶替成「听录音 看原文 同类题」，进而 stemOk 判不中、
          //   退化成「中置信(仅选项)」，点错选项。见 2026-09-30 session.log 21:49 段）。
          try {
            let t = visTxt(anc);
            anc.querySelectorAll('input,textarea,button,select,[class*=audio],[class*=qst-controls],[class*=play-record]').forEach(e => { const et = visTxt(e); if (et) t = t.split(et).join(' '); });
            for (const m of members) { const mt = visTxt(m); if (mt) t = t.split(mt).join(' '); }
            t = normTxt(t).replace(/^\s*(\d{1,2})[.、)\s]/, (m0, d1) => { if (!q.num) q.num = parseInt(d1); return ''; });
            if (t.length >= 8) { q.stem = t.substring(0, 200); return; }
          } catch (e) {}
        }
        if (q.num && q.stem) return;
      }
      anc = anc.parentElement;
    }
  };
  for (const members of groups) {
    const q = { num: 0, stem: '', opts: [], inputs: [] };
    extractStem(members, q);
    for (const o of members) {
      try {
        const isImg = o.classList.contains('u3-option-img');
        let t;
        if (isImg) { const img = o.querySelector('img'); const src = img ? (img.getAttribute('src') || '') : ''; t = decodeURIComponent(src.split('/').pop().split('?')[0]); }
        else {
          const cont = o.querySelector ? o.querySelector('.u3-opt-cont') : null;   // u3-qst-opt 文本子节点
          t = cont ? normTxt(cont.textContent) : stripLetter(clean(o));
          if (!t) t = clean(o);
        }
        const oid = (o.getAttribute && o.getAttribute('u3-opt-id')) || '';         // 真实选项字母（可能与显示字母不同）
        // 回报**客户端自己的批改标记**（U3CompoLib `validateAnswer()`：判对给 .u3-qst-opt 加
        //   `u3-right`、判错加 `u3-wrong`）—— 这是「答没答上」的**唯一权威事实**，
        //   取代旧实现里「我点了几次」(_clickAttempts) 这种自记自账的判据。
        const cls0 = (o.className || '') + ' ' + ((o.closest('[class*=option]') || {}).className || '');
        if (t || oid) q.opts.push({ t: t, c: isChecked(o) || isCheckedQst(o), id: oid,
                                  r: /u3-right/.test(cls0), w: /u3-wrong/.test(cls0) });
      } catch (e) {}
    }
    // 课程包直读 —— 题容器（u3compo-qst/[question_id]）内藏参考答案（.u3-qst-answer-cont，A-F 单字母）
    try {
      const qc = members[0].closest ? members[0].closest('.u3compo-qst, [question_id]') : null;
      if (qc) {
        if (qc.getAttribute && qc.getAttribute('question_id')) q.qid = qc.getAttribute('question_id');
        const ak = qc.querySelector('.u3-qst-answer-cont');
        if (ak) { const v = normTxt(ak.textContent); if (/^[A-Fa-f]{1,2}$/.test(v)) q.ansKey = v.toUpperCase(); }
      }
    } catch (e) {}
    try {
      const inScope = (members[0].closest && members[0].closest('[class*=question]')) || scope;
      q.inputs = Array.from(inScope.querySelectorAll(INPUT_SEL)).filter(cand).map(el => el.value || '');
    } catch (e) {}
    if (q.opts.length || q.inputs.length) questions.push(q);
  }

  // 无选项组但有输入框 → 整页填空题
  if (questions.length === 0 && inputEls.length > 0) {
    const q = { num: 0, stem: '', opts: [], inputs: inputEls.map(el => el.value || '') };
    try { const stemEl = scope.querySelector(QT_SEL); if (stemEl) q.stem = clean(stemEl).substring(0, 200); } catch (e) {}
    questions.push(q);
  }

  // 通用兜底：非 u3 组件页面 —— 收集全部 radio/checkbox + 关联文本，按 name / 最近公共容器分组。
  // 覆盖同源 iframe 与 shadowRoot 内的输入框；文本取包裹 label / for 关联 / 父级去 input 后文本。
  let generic = false;
  if (questions.length === 0) {
    try {
      const radios = [];
      const rootsAll = rootDocs.concat(shadows);
      for (const root of rootsAll) {
        let els; try { els = root.querySelectorAll('input[type=radio],input[type=checkbox]'); } catch (e) { continue; }
        for (const el of els) {
          if (!vis(el)) continue;
          let t = '';
          try {
            let lab = el.closest ? el.closest('label') : null;
            if (!lab && el.id) { const rn = el.getRootNode(); if (rn && rn.querySelector) { try { lab = rn.querySelector('label[for=""' + el.id + '""]'); } catch (e2) {} } }
            if (lab) t = normTxt(lab.textContent);
            if (!t && el.parentElement) {
              const c = el.parentElement.cloneNode(true);
              c.querySelectorAll('input,textarea,button,select').forEach(x => x.remove());
              t = normTxt(c.textContent);
            }
          } catch (e) {}
          t = stripLetter(t);
          if (t) radios.push({ el: el, t: t, c: !!el.checked });
        }
      }
      const byName = new Map(), unnamed = [];
      for (const r of radios) {
        if (r.el.name) { const k = r.el.name; if (!byName.has(k)) byName.set(k, []); byName.get(k).push(r); }
        else unnamed.push(r);
      }
      const gs = [];
      for (const g of byName.values()) if (g.length >= 2 && g.length <= 10) gs.push(g);
      const useen = new Set();
      for (let i = 0; i < unnamed.length; i++) {
        if (useen.has(i)) continue;
        let container = null, p = unnamed[i].el.parentElement;
        while (p && !isTop(p)) {
          const n = Array.from(p.querySelectorAll('input[type=radio],input[type=checkbox]')).filter(vis).length;
          if (n >= 2) { container = p; break; }
          p = p.parentElement;
        }
        if (container) {
          const g = [];
          unnamed.forEach((r, j) => { if (!useen.has(j) && container.contains(r.el)) { useen.add(j); g.push(r); } });
          if (g.length >= 2 && g.length <= 10) gs.push(g);
        }
      }
      for (const g of gs) {
        const q = { num: 0, stem: '', opts: g.map(r => ({ t: r.t, c: r.c })), inputs: [] };
        try { extractStem(g.map(r => r.el), q); } catch (e) {}
        questions.push(q);
        generic = true;
      }
    } catch (e) {}
  }

  const swiperEl = document.querySelector('.swiper');
  const hasSwiper = !!swiperEl;
  const swiperIndex = (hasSwiper && swiperEl.swiper) ? swiperEl.swiper.activeIndex : -1;
  let nextBtn = false;
  try {
    for (const el of document.querySelectorAll('.x-button, .u3-button, .btn, button, [role=button]')) {
      if (!vis(el) || el.disabled) continue;
      if (/^下一(页|题)$/.test(normTxt(el.textContent))) { nextBtn = true; break; }
    }
  } catch (e) {}
  // 单词PK（按课程包源码实测修正：_research/pk_src 解密组件）：
  //   选择 PK 题面 = .u3-pk-core__box（innerText；的 .u3-pk-core__cn 不存在）
  //   听音模式题面 = .u3-pk-core__word-audio_ing（题面为音频，无文本可读）
  //   选项文本 = .u3-pk-core__text（click handler 在父级 .u3-pk-core__word）
  //   拼写 PK = .u3-spell（的 .u3-spell.u3-page-pking__pk-core 组合类不存在）
  const pkAudio = !!document.querySelector('.u3-pk-core__word-audio_ing');
  const pkCnEl = pkAudio ? null : document.querySelector('.u3-pk-core__box');
  const pkCn = pkCnEl ? normTxt(pkCnEl.innerText).substring(0, 120) : '';
  const pkOpts = Array.from(document.querySelectorAll('.u3-pk-core__text')).filter(vis)
    .map(e => normTxt(e.textContent)).filter(Boolean);
  const spellCore = document.querySelector('.u3-spell');
  const pkSpell = !!spellCore;
  let spellQ = '';
  const spellFrags = [];
  if (pkSpell) {
    const wcs = Array.from(document.querySelectorAll('.u3-spell__word-cn'));
    const act = wcs.find(e => e.classList.contains('is-active')) || wcs[0];
    if (act) spellQ = normTxt(act.textContent).replace(/^\s*\/\s*/, '').substring(0, 120);
    for (const col of document.querySelectorAll('.u3-spell__answer-col')) {
      const r = col.querySelector('.u3-spell__answer-right');
      const t = r ? normTxt(r.textContent) : '';
      if (t) spellFrags.push(t);
    }
  }
  let fullText = '';
  try { fullText = normTxt((scope.body || (scope.ownerDocument && scope.ownerDocument.body) || document.body).innerText).substring(0, 4000); } catch (e) {}

  // 结构诊断（仅本轮无题时计算）：供引擎日志定位页面形态
  let diag = null;
  if (questions.length === 0) {
    try {
      const q = s => document.querySelectorAll(s).length;
      const fr = [];
      document.querySelectorAll('iframe,frame').forEach(f => {
        let cross = true; try { cross = !(f.contentDocument && f.contentDocument.body); } catch (e) {}
        fr.push((f.getAttribute('src') || '') + (cross ? '(跨域)' : ''));
      });
      let shN = 0; try { document.querySelectorAll('*').forEach(e => { if (e.shadowRoot) shN++; }); } catch (e) {}
      diag = {
        radio: q('input[type=radio]'), cb: q('input[type=checkbox]'),
        optCls: q('[class*=option]'), qCls: q('[class*=question]'), u3opt: q(OPT_SEL),
        swActive: q('.swiper-slide-active'), shadow: shN, iframes: fr,
        url: location.href, title: document.title,
        bodyCls: ((document.body && document.body.className) || '').substring(0, 110),
        text: normTxt((document.body ? document.body.innerText : '')).substring(0, 150)
      };
    } catch (e) {}
  }
  // 被客户端冻结（u3-disable）的题容器数 —— 把「静默 0 题」变成可诊断日志
  // 客户端**已批改**的题数（带 u3-wrong / u3-right）—— 「答没答上/已被定结果」的权威计数
  let judgedWrong = 0;
  try { judgedWrong = questions.filter(q => (q.opts||[]).some(o => o.w || o.r)).length; } catch (e) {}
  let frozenQst = 0;
  try { frozenQst = Array.from((document.querySelector('.swiper-slide-active') || document.body).querySelectorAll('.u3compo-qst')).filter(q => q.classList.contains('u3-disable')).length; } catch (e) {}
  // （用户建议）：读客户端自身状态当作答依据。出处 exam-zdcs.js 实证：
  //   l=window, u=l.pageConfig → window.pageConfig；window.pageData=…；o=u3Client.getClientInfo(!0).isStudent。
  //   客户端冻结前置条件 = o(学生) ∧ ¬M(pageData.submit) ∧ ¬isPractise；放音期 .examBar .play-img 带 playing。
  let cli = null;
  try {
    const w = window;
    const pc = w.pageConfig || null;
    const pd = w.pageData || null;
    let isStudent = null;
    try { const f = w.u3Client && w.u3Client.getClientInfo; if (typeof f === 'function') { const r0 = f(true); if (r0) isStudent = !!r0.isStudent; } } catch (e) {}
    const qe = s => { try { return document.querySelector(s); } catch (e) { return null; } };
    const dis = el => !!(el && el.classList && el.classList.contains('u3-disable'));
    const visEl = el => { try { if (!el) return false; const r = el.getBoundingClientRect(); const st = getComputedStyle(el); return r.width > 1 && r.height > 1 && st.display !== 'none' && st.visibility !== 'hidden'; } catch (e) { return false; } };
    // 按**可见按钮文案**找控件（现场实测：最终提交按钮文案「 提交 」、二次确认「确认提交」）
    const hasTextBtn = t => { try { for (const el of document.querySelectorAll('.btn, button, [role=button]')) { if (normTxt(el.textContent) === t && visEl(el)) return true; } } catch (e) {} return false; };
    const pi = qe('.examBar .play-img');
    const cu = qe('.u3-cur-number'), to = qe('.u3-total-number');
    // 把「能不能翻页/交卷」也读出来 —— 推进（TryAdvance）的**判据**
    //   （客户端实证：翻页/提交按钮被冻结时带 u3-disable；et/nt = prev/next，Zt()/te() 切换）
    const pv = qe('.u3-pagination-button-prev'), nx = qe('.u3-pagination-button-next');
    // 🔴 提交按钮按现场实测补齐（「通用作答」页 index-legacy 实证）：
    //   最终提交按钮的文案是「 提交 」（norm 后 = 提交），只在最后一页 v-show；
    //   CSS 里的类名是 .submit_btn（下划线），旧判据只认 .submit-btn（连字符）→ CliHasSubmit 恒 false。
    let sb = qe('.submit-btn, .submit_btn');
    if (!visEl(sb)) {
      sb = null;
      for (const el of document.querySelectorAll('.btn, button, [role=button]')) {
        if (normTxt(el.textContent) === '提交' && visEl(el)) { sb = el; break; }
      }
    }
    // 客户端「不允许推进/作答」时的提示条（exam-zdcs.js Xt() 实证：
    // 正式模式点下一页 → showtoastPC「还没有播放这里的音频，暂时不能作答哟~」）—— 可作为硬证据
    const tst = qe('.u3compo-toast');
    cli = {
      ok: true,
      hasPC: !!pc,
      isPractise: pc ? !!pc.isPractise : null,
      submitPage: pd ? !!pd.submit : null,
      isStudent: isStudent,
      slides: (pc && pc.slides && pc.slides.length) || 0,
      prevFound: !!pv, prevDis: !!pv && frozen(pv),
      nextFound: !!nx, nextDis: !!nx && frozen(nx),
      submitFound: !!sb, submitDis: !!sb && frozen(sb), submitVis: visEl(sb),
      confirmFound: hasTextBtn('确认提交'),
      playing: !!(pi && pi.classList.contains('playing')),
      cur: cu ? normTxt(cu.textContent) : '',
      total: to ? normTxt(to.textContent) : '',
      toast: (tst && visEl(tst)) ? normTxt(tst.textContent).slice(0, 40) : ''
    };
  } catch (e) { cli = null; }
  return JSON.stringify({ questions, frozenQst, judgedWrong, hasSwiper, swiperIndex, nextBtn, below, belowOther, fullText, pkCn, pkOpts, pkSpell, pkAudio, spellQ, spellFrags, generic, diag, cli });
})()";

    private static string J(string s) => JsonSerializer.Serialize(s);

    /// <summary>页面结构签名（不含作答状态）：swiper 页索引 + 各题(题号/题干/选项文本/填空数)。
    /// 用于「稳定/就绪门控」：结构连续 ≥2 轮一致才动手，避免页面加载/翻页过渡中抢答。
    /// 刻意排除选项选中态与计时文本，否则正常作答也会让签名每轮变化、门控永远不通过。</summary>
    private static string StructSig(DomSnapshot snap)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append('S').Append(snap.SwiperIndex).Append('|').Append(snap.Questions.Count).Append('|');
        foreach (var q in snap.Questions)
        {
            sb.Append(q.Num).Append('#').Append(Matcher_Priv_Norm(q.Stem)).Append(':');
            foreach (var o in q.Opts) sb.Append(Matcher_Priv_Norm(o.Clean)).Append(',');
            sb.Append('[').Append(q.Inputs.Count).Append(']');
            sb.Append(';');
        }
        return sb.ToString();
    }

    private static DomSnapshot? ParseSnapshot(string json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var snap = new DomSnapshot();
            snap.HasSwiper = r.TryGetProperty("hasSwiper", out var hs) && hs.GetBoolean();
            snap.FrozenQst = r.TryGetProperty("frozenQst", out var fq) ? fq.GetInt32() : 0;
            snap.SwiperIndex = r.TryGetProperty("swiperIndex", out var si) ? si.GetInt32() : -1;
            snap.OffscreenBelow = r.TryGetProperty("below", out var bl) ? bl.GetInt32() : 0;
            snap.OffscreenOther = r.TryGetProperty("belowOther", out var bo) ? bo.GetInt32() : 0;
            snap.FullText = r.TryGetProperty("fullText", out var ft) ? ft.GetString() ?? "" : "";
            // 客户端状态（可选；页面上没有 pageConfig 时整块缺省，CliOk=false）
            static bool JB(JsonElement o, string k)
            {
                if (!o.TryGetProperty(k, out var v)) return false;
                return v.ValueKind == JsonValueKind.True;
            }
            if (r.TryGetProperty("cli", out var cl) && cl.ValueKind == JsonValueKind.Object)
            {
                snap.CliOk = JB(cl, "ok");
                snap.CliIsPractise = JB(cl, "isPractise");
                snap.CliSubmitPage = JB(cl, "submitPage");
                snap.CliIsStudent = JB(cl, "isStudent");
                snap.CliHasNextBtn = JB(cl, "nextFound");
                snap.CliNextDisabled = JB(cl, "nextDis");
                snap.CliHasSubmit = JB(cl, "submitFound");
                snap.CliSubmitDisabled = JB(cl, "submitDis");
                snap.CliSubmitVisible = JB(cl, "submitVis");
                snap.CliConfirmFound = JB(cl, "confirmFound");
                snap.CliToast = cl.TryGetProperty("toast", out var tst) ? tst.GetString() ?? "" : "";
                snap.CliPlaying = JB(cl, "playing");
                snap.CliPageLabel = (cl.TryGetProperty("cur", out var cu) ? cu.GetString() ?? "" : "")
                                  + (cl.TryGetProperty("total", out var to) ? "/" + (to.GetString() ?? "") : "");
                snap.CliFreezeMode = snap.CliIsStudent && !snap.CliSubmitPage && !snap.CliIsPractise;
            }
            if (r.TryGetProperty("pkCn", out var pc)) snap.PkCn = pc.GetString() ?? "";
            if (r.TryGetProperty("pkOpts", out var po) && po.ValueKind == JsonValueKind.Array)
                foreach (var o in po.EnumerateArray()) snap.PkOpts.Add(o.GetString() ?? "");
            snap.PkSpell = r.TryGetProperty("pkSpell", out var ps) && ps.GetBoolean();
            snap.PkAudio = r.TryGetProperty("pkAudio", out var pa) && pa.GetBoolean();
            snap.Generic = r.TryGetProperty("generic", out var gn) && gn.GetBoolean();
            if (r.TryGetProperty("diag", out var dg) && dg.ValueKind == JsonValueKind.Object) snap.Diag = dg.Clone();
            if (r.TryGetProperty("spellQ", out var sq)) snap.SpellQ = sq.GetString() ?? "";
            if (r.TryGetProperty("spellFrags", out var sf) && sf.ValueKind == JsonValueKind.Array)
                foreach (var f in sf.EnumerateArray()) snap.SpellFrags.Add(f.GetString() ?? "");
            if (r.TryGetProperty("questions", out var qs) && qs.ValueKind == JsonValueKind.Array)
            {
                foreach (var q in qs.EnumerateArray())
                {
                    var dq = new DomQuestion();
                    if (q.TryGetProperty("num", out var n)) dq.Num = n.GetInt32();
                    if (q.TryGetProperty("stem", out var st)) dq.Stem = st.GetString() ?? "";
                    if (q.TryGetProperty("ansKey", out var ak)) dq.AnsKey = ak.GetString() ?? "";
                    if (q.TryGetProperty("qid", out var qi)) dq.Qid = qi.GetString() ?? "";
                    if (q.TryGetProperty("opts", out var os) && os.ValueKind == JsonValueKind.Array)
                        foreach (var o in os.EnumerateArray())
                            dq.Opts.Add(new DomOption
                            {
                                Clean = o.TryGetProperty("t", out var t) ? t.GetString() ?? "" : "",
                                Checked = o.TryGetProperty("c", out var c) && c.GetBoolean(),
                                OptId = o.TryGetProperty("id", out var oid) ? oid.GetString() ?? "" : "",
                                // 客户端批改标记 —— 「答没答上」以它为准，不以「我点了几次」为准
                                MarkedRight = o.TryGetProperty("r", out var mr) && mr.GetBoolean(),
                                MarkedWrong = o.TryGetProperty("w", out var mw) && mw.GetBoolean(),
                            });
                    if (q.TryGetProperty("inputs", out var ins) && ins.ValueKind == JsonValueKind.Array)
                        foreach (var i in ins.EnumerateArray()) dq.Inputs.Add(i.GetString() ?? "");
                    snap.Questions.Add(dq);
                }
            }
            // 活动页指纹（复用 StructSig 口径 —— 含题号/题干/选项文本，**不含选中态**）。
            // 用途：swiper 索引恒为 -1 时判定「是否真的翻页了」，从而正确复位滚动重试与无进展守卫。
            snap.PageSig = StructSig(snap);
            return snap;
        }
        catch { return null; }
    }

    // ---------------- 作答决策（C# 侧，题库在本地） ----------------

    /// <summary>选择题决策：返回本题应点击的 (选项文本, 匹配途径)。
    /// ⓪ 课程包直读：题容器 DOM 里藏有参考答案（.u3-qst-answer-cont，A-F）—— 100% 正确，直接点 u3-opt-id 对应项；
    /// ① 实时答案优先：host 劫持「最新一次」抓包解析出的答案（BankService 实时暂存区）。
    ///    **命中即止** —— 题目会变（同一题干在不同课程 / 同一次重做里答案可能完全不同，听力尤其，
    ///    甚至选项文本一字不差、只有听力原文不同），题库里的旧答案不能用来作答，否则会点到旧答案
    ///    或被"答案原文精确命中"同时命中两条不同答案、一次点两个选项。★听力作答只走这条★
    ///    实时区里没有本题（未命中）才回退题库匹配 —— 这是用户定的唯一回退口；
    /// ② 题库匹配（题干+选项 → 映射选项，受 minConf 门槛）；
    /// ③ DOM 选项文本与题库答案原文精确相等（DOM 无 OCR 噪声，等同中置信，mid 档可用）；
    /// ④ 低档兜底：未命中也点（与 OCR 引擎"低=全部都点"语义一致）。
    /// **本方法不含任何"我点了几次"的判据**（MaxAttempts / 重试计数已整体删除）。
    /// 是否点某选项，只看客户端标记：① 已选中(u3-selected/is-checked) 不点
    /// ② 客户端已批改(u3-right/u3-wrong) 不点 ③ 冻结(u3-disable)的题在进本方法前已被 JsFrozenBody 滤掉。</summary>
    private List<(string Text, string OptId, string Via)> DecideChoice(DomQuestion q, ConfLevel minConf)
    {
        var res = new List<(string, string, string)>();
        var optTexts = q.Opts.Select(x => x.Clean).ToList();

        // ⓪ 直读答案：u3-opt-id 是真实字母（页面可能把选项显示顺序打乱，u3-opt-mark 是显示字母）
        // 🔴 答案键「终局化」（根治单选震荡）：
        //   原实现只挑「**未选中**的答案键项」，一旦该项已被选中就静默落到 ②③④ —— 而选择题是
        //   **单选**：题库/答案原文给的**另一个**选项一点下去，就会把答案键项取消选中，下一轮答案键项
        //   又变回"未选中" → 两个通道来回抢，同一题反复点两个不同选项。
        //   实证（2026-09-30 22:07:12→22:08:28 session.log）：题 #18 在 “Curious.”(答案原文精确命中)
        //   与 “Emotional.”(DOM直读答案) 之间震荡 16 轮，白点 16 次（累计 67→84），最终也没点对。
        //   现在：只要页面给了答案键（`.u3-qst-answer-cont`，课程包自带、权威），它就是本题**唯一**依据：
        //     · 答案键项全部已选中 → 本题已答，直接终局（return 空，不回落，避免被别的通道改掉）；
        //     · 有未选中的答案键项 → 点它（多字母键如 "AB" 逐个点，下一轮继续），同样终局。
        //   仅当页面**没有**答案键、或答案键在页面上找不到对应 optId 时，才回落 ①②③④。
        if (q.AnsKey.Length > 0 && q.Qid.Length > 0)
        {
            // 答案键可能是多字母（A-F 单字母，或 "AB" 这类多选题键）→ 用 IndexOf 兼顾两种
            var keyOpts = q.Opts.Where(o => o.OptId.Length > 0 && q.AnsKey.IndexOf(o.OptId, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (keyOpts.Count > 0)
            {
                foreach (var ko in keyOpts)
                {
                    if (ko.Checked) continue;                       // 该项已选中
                    // 🔴 （用户口径·第 5 次重申）：**以客户端标记判「能不能答/该不该答」，
                    //   不以「我点了几次」判**。客户端已给本题打过批改标记（validateAnswer() 打的
                    //   u3-right / u3-wrong）= 它**已经收下并判定了这道题** ⇒ 绝不能再点，
                    //   点只会去改一道客户端已定结果的题（而且会被丢弃，白点）。
                    if (ko.MarkedRight || ko.MarkedWrong) continue;
                    if (ko.Clean.Length + ko.OptId.Length == 0) continue;
                    res.Add((ko.Clean.Length > 0 ? ko.Clean : "optId=" + ko.OptId, ko.OptId, "DOM直读答案"));
                }
                return res;   // ★ 终局：有答案键就不再走 ①②③④（无论本轮是否点成）
            }
        }

        // 🔴 **一道单选题只允许有一个答案**（用户口径：为什么会给同一道题两个答案）。
        //   走到这里说明本题没有可用答案键；只要已有任一项被客户端选中，本题就是「已答」——
        //   不能再让实时/题库通道去点第二项：单选语义下点 B 会取消 A，下一轮 A 又变「未选中」，
        //   两个选项就会无限来回（2026-11-21 18:19 日志：Nigeria. / Saudi Arabia. 交替 30 轮）。
        //   ⚠️ 多选由上面的 ⓪ 答案键逐项点齐处理（只跳过已选中的键项），不受本判据影响。
        if (q.Opts.Any(o => o.Checked)) return res;

        // ① 实时答案优先（host 劫持「最新一次」抓包）。命中即止 —— 不再走题库/答案原文路径。
        var (liveApply, liveHit) = JudgeLive(q, optTexts);
        if (liveHit != null) { res.Add(liveHit.Value); return res; }
        if (liveApply)
        {
            // 本题确实在本次抓包里，但目标项已作答 / 已达重试上限 / 答案对不上选项 → 不回退题库（免得点到旧答案）
            if (Round % 10 == 1)
                Emit($"第 {Round} 轮: 本题在「实时答案」里但无可点项（已作答或无法对应选项）——不回退题库，避免用到旧答案（题干: {Trunc(q.Stem, 30)}）");
            return res;
        }

        // ②③④ 题库路径（实时区里没有本题时才会走到这里）
        // 🔴 一道题**只出一个答案**。
        //   原实现把「题库映射项」与「答案原文精确命中」写成两个相互独立的 if：
        //     前者按本题映射点 Saudi Arabia.，后者又拿 **BankService.AnswerTexts() = 全库 291 题的全部答案**
        //     去比选项文本，于是同一道单选题又点中 Nigeria. → 返回两个答案。
        //   现在：先按题库映射定位**唯一**目标；只有映射失败时，才用**本题匹配条目自己的答案**
        //   （r.BankAnsText）做一次精确兜底。**绝不再用全库答案给同一题加第二个候选**。
        var r = Matcher.MatchBank(q.Stem, optTexts);
        int li = "ABCD".IndexOf(r.TargetAns, StringComparison.Ordinal);

        DomOption? pick = null;
        string pickVia = "";
        foreach (var o in q.Opts)
        {
            if (o.Checked) continue;
            // 🔴 删掉「点满 MaxAttempts 次就放弃」的自记自账判据。
            //   旧逻辑按**我自己的点击次数**放弃，完全不看客户端是否已放行/已判定 —— 这就是「硬靠点击」。
            //   现判据（全部来自客户端标记）：① 已选中(Checked) 不再点 ② 客户端已批改(u3-right/u3-wrong) 不再点
            //   ③ 冻结(u3-disable) 题根本进不到这里。若点击真的没生效，下一轮**还会**再试，
            //   因为「是否已答」每轮都重新读客户端选中态，而不是数我的点击。
            if (o.MarkedRight || o.MarkedWrong) continue;   // 客户端已判定本题 ⇒ 不再改
            string n = Matcher_Priv_Norm(o.Clean);
            if (n.Length == 0) continue;
            if (r.Level >= minConf && r.Mapped &&
                ((li >= 0 && q.Opts.IndexOf(o) == li) ||
                 (r.TargetText.Length > 0 && Matcher_Priv_Norm(r.TargetText) == n)))
            { pick = o; pickVia = "题库" + r.Conf; break; }
        }
        // 映射失败时的精确兜底：只认**本题匹配条目自己的答案文本**，且只取一项。
        if (pick == null && r.Level >= minConf && r.BankAnsText.Length > 0)
        {
            string bn = Matcher_Priv_Norm(r.BankAnsText);
            var o = q.Opts.FirstOrDefault(x => !x.Checked && !x.MarkedRight && !x.MarkedWrong
                                               && Matcher_Priv_Norm(x.Clean) == bn);
            if (o != null) { pick = o; pickVia = "答案原文精确命中"; }
        }
        // 低置信兜底：也只点**一项**（原实现会把所有未选项全点一遍 —— 单选下必然自相取消）。
        // 🔴 2026-12-05：默认（错误率 0）**不启用**这条 —— 它没有任何证据支撑，纯属"随便点一个"，
        //   正是"还有错误答案"的来源之一。只有用户显式把最低置信度调到「低」且把错误率 >0 时才允许。
        if (pick == null && minConf == ConfLevel.Low && _errorRatePer100 > 0)
        {
            pick = q.Opts.FirstOrDefault(x => !x.Checked && !x.MarkedRight && !x.MarkedWrong);
            if (pick != null) pickVia = "低档兜底(错误率内)";
        }
        if (pick != null) res.Add((pick.Clean, "", pickVia));   // 不再自增点击计数
        return ApplyErrorRate(q, res);
    }

    /// <summary>
    /// 错误率（0–100，默认 0 = 满分）：按**每题独立概率**把已选对的答案换成同题的一个干扰项。
    /// 用户口径（2026-12-05）：错误率由人类确定，默认满分 —— 学生真错了要被老师骂。
    /// 约束：
    ///   · 只在**高置信/答案键**题上生效（低置信本来就不该点，不该拿它凑错误）；
    ///   · 只换**未选中、未批改**的项，且**只换一项**（保持单选语义，绝不点两个）；
    ///   · 答案键（课程包权威答案）**不参与**错误率 —— 那是页面自己给的答案，改了等于对着干，
    ///     也会破坏「一题一答案」的终局语义。
    /// </summary>
    private List<(string Text, string OptId, string Via)> ApplyErrorRate(
        DomQuestion q, List<(string Text, string OptId, string Via)> res)
    {
        if (_errorRatePer100 <= 0 || res.Count == 0) return res;
        // 答案键题不改（权威且终局）
        if (q.AnsKey.Length > 0) return res;
        var cur = res[0];
        bool high = cur.Via.Contains("高置信", StringComparison.Ordinal);
        if (!high) return res;
        if (Random.Shared.Next(100) >= _errorRatePer100) return res;   // 未命中错误率

        // 找同题一个「不是当前答案」的未选中项
        string curNorm = Matcher_Priv_Norm(cur.Text);
        var wrong = q.Opts.FirstOrDefault(o => !o.Checked && !o.MarkedRight && !o.MarkedWrong
                                               && o.Clean.Length > 0
                                               && Matcher_Priv_Norm(o.Clean) != curNorm);
        if (wrong == null) return res;
        Emit($"第 {Round} 轮: 错误率生效 → 本题故意选干扰项 “{Trunc(wrong.Clean, 30)}”（错误率 {_errorRatePer100}%）");
        return new List<(string, string, string)> { (wrong.Clean, "", "错误率(故意答错)") };
    }

    /// <summary>
    /// 用「实时答案暂存区」（host 劫持最新一次抓包）判定本题。返回 (Applicable, Hit)：
    ///   Applicable=false → 本题不在本次抓包里，调用方**应**回退题库匹配（用户口径：只有未命中才回退）；
    ///   Applicable=true  → 本题在本次抓包里，调用方**不得**回退题库；Hit 非空 = 定位到该项、应点击。
    ///
    /// 两条独立判定通道（任一成立即"本题在本次抓包里"）：
    ///   ① 题干命中：与实时条目题干重合 ≥2 个实词（Matcher.MatchBank 的 StemOk），再按映射结果定位选项；
    ///   ② 答案原文命中：某选项文本与实时答案原文归一化后完全相等
    ///      —— 覆盖"题干过短（如 What?）导致词重合判不出"的题型；DOM 文本无 OCR 噪声，等同高置信。
    ///
    /// 为什么用 StemOk 而不是 minConf 当门槛：实时答案来自**本次课程自己的包**，
    /// 题干重合 ≥2 实词 + 答案能映射到某选项（词重合 ≥0.6）已是很强的证据；
    /// 若再叠 minConf=高，会让"高置信度"用户彻底用不上实时答案，与"听力作答必须来自当时的抓包"相悖。
    /// </summary>
    (bool Applicable, (string Text, string OptId, string Via)? Hit) JudgeLive(DomQuestion q, List<string> optTexts)
    {
        var lr = BankService.MatchLive(q.Stem, optTexts);
        if (lr == null || string.IsNullOrEmpty(lr.BankAnsText)) return (false, null);

        var nAns = Matcher_Priv_Norm(lr.BankAnsText);

        // ② 答案原文精确命中（独立通道，不要求题干重合）
        DomOption? hit = nAns.Length > 0
            ? q.Opts.FirstOrDefault(o => Matcher_Priv_Norm(o.Clean) == nAns)
            : null;

        // ① 题干命中 → 用题干匹配给出的映射结果定位
        bool stemOk = lr.StemOk;
        if (hit == null && stemOk && lr.Mapped)
        {
            hit = q.Opts.FirstOrDefault(o => lr.TargetText.Length > 0 && Matcher_Priv_Norm(o.Clean) == Matcher_Priv_Norm(lr.TargetText));
            if (hit == null && lr.TargetAns.Length > 0)
            {
                int li2 = "ABCD".IndexOf(lr.TargetAns, StringComparison.Ordinal);
                if (li2 >= 0 && li2 < q.Opts.Count) hit = q.Opts[li2];
            }
        }

        // ② 精确定位到选项 → 独占（命中即止）
        if (hit != null)
        {
            if (hit.Checked) return (true, null);   // 已作答：本题确在本包里，正常结束，不回落（避免重答/点到旧答案）
            // 🔴 删掉 MaxAttempts（「点满 8 次就不点」= 拿我的点击次数当判据）。
            //   是否该点只看客户端标记：已选中(Checked) / 客户端已批改(u3-right|u3-wrong) / 冻结(u3-disable 进不到这)。
            if (hit.MarkedRight || hit.MarkedWrong) return (true, null);   // 客户端已判定本题 ⇒ 不再改
            return (true, (hit.Clean, "", "实时答案(本次抓包)"));
        }

        // ③ 🔴 未定位到**任何**可点选项 → 放行回退题库，不再独占。
        //   原实现 `applicable = stemOk || hit != null`：只要题干词重合就独占 —— 而实时区是整个会话
        //   **累积**的抓包答案（跨单元/跨页），题干词重合极易伪命中，一旦伪命中就把 ②③④ 整条
        //   回退链路堵死。线上表现：日志刷「本题在「实时答案」里但无可点项…不回退题库」，
        //   用户侧就是「一个都匹配不上」（2026-09-30 21:45 事故；重启后 CommitLiveAnswers 清空
        //   实时区才恢复 —— 正是这一机制的指纹）。
        //   用户口径本就写明「只有未命中才回退」；"定位不到可点项" = 未命中，故应当回退。
        //   （"已选中"已在 ② 中单独处理：那是本题确在本包里的正常终局，继续独占。）
        return (false, null);
    }

    private string? DecideFill(DomQuestion q, ConfLevel minConf)
    {
        // ① 实时答案优先（同选择题口径）：题干命中即用，命中即止
        var live = BankService.MatchLive(q.Stem, new List<string>());
        if (live != null && live.StemOk && !string.IsNullOrEmpty(live.BankAnsText)) return live.BankAnsText;

        // ② 未命中才回退题库
        var r = Matcher.MatchBank(q.Stem, new List<string>());
        if (r.Level >= minConf && !string.IsNullOrEmpty(r.BankAnsText)) return r.BankAnsText;
        return null;
    }

    // ---------------- 页面动作 ----------------

    private sealed class ClickItem { public string Qid = ""; public string OptId = ""; public string Text = ""; public string Key = ""; public bool High; }

    /// <summary>
    /// 自动播放本页听力音频（2026-12-06 用户口径：「我们居然不手动播放音频吗」）。
    ///
    /// 现场实证（resources/&lt;id&gt;/index.html 通用作答页）：
    ///   · **没有 &lt;audio&gt;/&lt;video&gt; 元素** —— 音频由自定义组件 &lt;c&gt;.u3-audioPlayer&lt;/c&gt; 内部播放；
    ///   · 播放键 = &lt;c&gt;.u3-audioPlayer__btn&lt;/c&gt;，图标 &lt;c&gt;u3-icon-right-trigon&lt;/c&gt;=未播放、
    ///     &lt;c&gt;u3-icon-pause&lt;/c&gt;=正在播放（真机实测点击后由 trigon 变 pause，进度条开始走）；
    ///   · 每页/每屏一个播放器，只有「活动 slide」那个才是本页的。
    ///
    /// 规则：**只点「播放三角」**；若已是 pause（正在播）绝不点，否则会把音频点暂停。
    /// 每页最多尝试一次（_audioTriedPage），避免反复点。
    /// 用真实鼠标（与选项点击同源）；拟人关闭时也可播（听力题不播就听不了）。
    /// </summary>
    private async Task MaybePlayAudioAsync(CdpClient cdp, CancellationToken token)
    {
        if (_audioTriedPage) return;

        long workCtx = _work?.Ctx ?? -1;
        long? ctx = workCtx > 0 ? workCtx : null;
        // 只读探测：活动页里第一个「未播放」的播放器按钮坐标
        const string probe = @"
(() => {
  const scope = document.querySelector('.swiper-slide-active') || document.body;
  const ap = scope.querySelector('.u3-audioPlayer');
  if (!ap) return JSON.stringify({ found: false, reason: 'no-player' });
  const btn = ap.querySelector('.u3-audioPlayer__btn');
  if (!btn) return JSON.stringify({ found: false, reason: 'no-btn' });
  const icon = btn.querySelector('i');
  const ic = icon ? (icon.className || '') : '';
  // 已在播放 → 绝不能点（会暂停）
  if (/pause/.test(ic)) return JSON.stringify({ found: false, reason: 'playing' });
  // 只有「播放三角」才点
  if (!/right-trigon|play/.test(ic)) return JSON.stringify({ found: false, reason: 'icon:' + ic });
  const r = btn.getBoundingClientRect();
  if (!(r.width > 1 && r.height > 1)) return JSON.stringify({ found: false, reason: 'no-box' });
  const vw = window.innerWidth || 0, vh = window.innerHeight || 0;
  const x = Math.round(r.left + r.width / 2), y = Math.round(r.top + r.height / 2);
  if (!(x > 2 && y > 2 && x < vw - 2 && y < vh - 2)) return JSON.stringify({ found: false, reason: 'offscreen' });
  return JSON.stringify({ found: true, x: x, y: y });
})()";
        int px = 0, py = 0;
        try
        {
            string json = await cdp.EvaluateStringAsync(probe, 5000, ctx);
            using var d = JsonDocument.Parse(json);
            var r = d.RootElement;
            bool found = r.TryGetProperty("found", out var f) && f.ValueKind == JsonValueKind.True;
            if (!found)
            {
                string why = r.TryGetProperty("reason", out var w) ? w.GetString() ?? "" : "";
                // 只在「确实有播放器」时才认定本页已处理；no-player 说明还没渲染出来 → 留待下一轮再试
                if (why == "playing") { _audioTriedPage = true; Emit($"第 {Round} 轮: 听力音频已在播放，不重复点击"); }
                else if (why.StartsWith("icon:", StringComparison.Ordinal)) _audioTriedPage = true;  // 未知图标：不再反复点
                return;
            }
            px = r.GetProperty("x").GetInt32();
            py = r.GetProperty("y").GetInt32();
        }
        catch { return; }
        if (px <= 0 || py <= 0) return;
        _audioTriedPage = true;   // 确认找到播放键 → 本页只尝试这一次

        bool ok = false;
        try
        {
            if (Human.Enabled) ok = await Human.ClickAsync(cdp, px, py, token);
            else
            {
                await cdp.CallAsync("Input.dispatchMouseEvent",
                    "{\"type\":\"mouseMoved\",\"x\":" + px + ",\"y\":" + py + ",\"button\":\"none\",\"buttons\":0}", 3000);
                await cdp.CallAsync("Input.dispatchMouseEvent",
                    "{\"type\":\"mousePressed\",\"x\":" + px + ",\"y\":" + py + ",\"button\":\"left\",\"buttons\":1,\"clickCount\":1}", 3000);
                await cdp.CallAsync("Input.dispatchMouseEvent",
                    "{\"type\":\"mouseReleased\",\"x\":" + px + ",\"y\":" + py + ",\"button\":\"left\",\"buttons\":0,\"clickCount\":1}", 3000);
                ok = true;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        if (ok)
        {
            // 复核：图标应变成 pause（正在播放），否则如实记录
            await Task.Delay(220, token).ContinueWith(_ => { }, TaskScheduler.Default);
            try
            {
                string after = await cdp.EvaluateStringAsync(
                    "(()=>{const s=document.querySelector('.swiper-slide-active')||document.body;"
                    + "const b=s.querySelector('.u3-audioPlayer__btn i');return b?b.className:'';})()", 4000, ctx);
                if (after.Contains("pause", StringComparison.Ordinal))
                    Emit($"第 {Round} 轮: 已自动播放本页听力音频");
                else
                    Emit($"第 {Round} 轮: 已点击播放键，但未确认开始播放（图标={Trunc(after, 24)}）");
            }
            catch { }
        }
    }

    /// <summary>
    /// 只读探测本页音频状态：总时长（读 <c>.u3-probar-wrap__tatime</c> 的 mm:ss）、
    /// 实时进度（读进度条 <c>prog/bc</c> 比例 × 总时长）、是否正在播放（图标 <c>u3-icon-pause</c>）。
    /// 现场实证（2026-12-06）：`curtime` 文本恒为空，**不能**用它；进度条宽度线性递增，可靠。
    /// </summary>
    private async Task<(bool Has, bool Playing, double DurSec, double CurSec)> ProbeAudioAsync(CdpClient cdp, long? ctx)
    {
        const string js = @"(() => {
  const s = document.querySelector('.swiper-slide-active') || document.body;
  const ap = s.querySelector('.u3-audioPlayer');
  if (!ap) return JSON.stringify({ has: false });
  const tot = ap.querySelector('.u3-probar-wrap__tatime');
  const pr = ap.querySelector('.u3-probar-wrap__pro-progress');
  const bc = ap.querySelector('.u3-probar-wrap__pro-bc');
  const ic = ap.querySelector('.u3-audioPlayer__btn i');
  const parse = t => { const m = (t||'').trim().match(/^(\d+):(\d+)$/); return m ? (+m[1])*60 + (+m[2]) : -1; };
  const dur = tot ? parse(tot.textContent) : -1;
  const bw = bc ? bc.getBoundingClientRect().width : 0;
  const pw = pr ? pr.getBoundingClientRect().width : 0;
  const ratio = bw > 4 ? Math.max(0, Math.min(1, pw / bw)) : -1;
  return JSON.stringify({
    has: true,
    playing: /pause/.test(ic ? ic.className : ''),
    dur: dur,
    ratio: ratio
  });
})()";
        try
        {
            string json = await cdp.EvaluateStringAsync(js, 5000, ctx);
            using var d = JsonDocument.Parse(json);
            var r = d.RootElement;
            bool has = r.TryGetProperty("has", out var h) && h.ValueKind == JsonValueKind.True;
            if (!has) return (false, false, 0, 0);
            bool playing = r.TryGetProperty("playing", out var p) && p.ValueKind == JsonValueKind.True;
            double dur = r.TryGetProperty("dur", out var du) && du.ValueKind == JsonValueKind.Number ? du.GetDouble() : -1;
            double ratio = r.TryGetProperty("ratio", out var ra) && ra.ValueKind == JsonValueKind.Number ? ra.GetDouble() : -1;
            double cur = (dur > 0 && ratio >= 0) ? dur * ratio : -1;
            return (true, playing, dur, cur);
        }
        catch { return (false, false, 0, 0); }
    }

    /// <summary>
    /// 按「题数均分音频时长」计算每道题的目标作答时刻，并给每个均分点加 ±10% 的正态偏移。
    ///
    /// 用户口径（2026-12-06）：拟人开启后默认探测音频长度，按题目数量均分音频时长，
    /// 随后在均分点作答；均分点带 ±10% 及以内偏移，偏移值用正态分布。
    ///
    /// 实现：
    ///   · 第 i 题（0-based）的基准点 = (i+1) × 时长 / 题数（即"听完第 i 段再答第 i 题"）；
    ///   · 偏移 ~ Normal(0, σ)，σ = 段长 × 0.033（约 3σ 落在 ±10% 内），并硬截断到 ±10% 段长；
    ///   · 结果夹到 [0, 时长]。
    /// </summary>
    private void RebuildAudioTargets(DomSnapshot snap, double durSec)
    {
        _audioTargets.Clear();
        int n = snap.Questions.Count;
        if (n <= 0 || durSec <= 0) { _audioTargetCount = n; return; }

        // 🔴 单题特判（用户口径 2026-12-06）：整段音频只配一道题时，**必须等播放结束再作答**，
        //   不能按均分点算 —— 否则 (1/1)*时长 ±10% 会提前到 0.9×时长，等于没听完就答。
        //   这里把目标时刻直接钉在「时长」上，且不施加偏移（偏移在 n=1 时没有意义）。
        if (n == 1)
        {
            _audioTargets[snap.Questions[0].Key] = durSec;
            _audioTargetCount = n;
            return;
        }

        double seg = durSec / n;
        double sigma = seg * 0.033;                 // 3σ ≈ ±10% 段长
        double cap = seg * 0.10;                    // 硬上限 ±10%
        foreach (var q in snap.Questions)
        {
            int i = snap.Questions.IndexOf(q);      // 题目在页内的顺序
            double baseT = (i + 1) * durSec / n;
            // Box-Muller 正态取样
            double u1 = 1.0 - Random.Shared.NextDouble();
            double u2 = Random.Shared.NextDouble();
            double z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
            double off = Math.Clamp(z * sigma, -cap, cap);
            double t = Math.Clamp(baseT + off, 0, durSec);
            _audioTargets[q.Key] = t;
        }
        _audioTargetCount = n;
    }

    /// <summary>坐标点击只在主 frame 成立（iframe 的 rect 是帧内坐标）。</summary>
    private bool IsMainFrame()
        => _work == null || _work.Id == "main"
           || (_mainFrameId.Length > 0 && _work.Id == _mainFrameId);

    /// <summary>点击选项的统一入口：能拟人时走「真实鼠标点击」，否则/失败时回退 JS 点击。</summary>
    private async Task<(int Clicked, int Verified)> ClickOptionsAsync(List<ClickItem> items)
    {
        if (items.Count == 0) return (0, 0);
        // 拟人关闭 → 保持旧行为（一条脚本点完）
        if (!Human.Enabled) return await ClickOptionsJsAsync(items);

        // 坐标点击只在**主 frame** 成立：iframe 内元素的 getBoundingClientRect 是帧内坐标，
        // CDP Input 要的是主视口坐标，跨域换算代价高且易错 → 该场景老实回退 JS 点击。
        bool mainFrame = IsMainFrame();
        if (!mainFrame)
        {
            if (!_humanFrameWarned)
            {
                _humanFrameWarned = true;
                Emit("当前工作帧是 iframe → 点击回退为 JS（该路径 isTrusted=false，仅在跨域嵌入时出现）");
            }
            return await ClickOptionsJsAsync(items);
        }

        var ct = _cts?.Token ?? CancellationToken.None;

        // 回看：每页最多一次，必须发生在解析坐标之前（滚动会让旧坐标失效）
        if (!_reviewedPage && Human.WantReview())
        {
            _reviewedPage = true;
            try { await Human.ReviewAsync(_cdp!, 160, 260, ct); }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        // 读题停顿：每页只在第一次作答前做一次（之后用题间短停顿）
        if (!_readPausedPage)
        {
            _readPausedPage = true;
            await Human.ReadPauseAsync(ct);
        }

        var resolved = await ResolveChoicesAsync(items);
        if (resolved == null)
        {
            // 解析脚本本身失败（选择器/帧异常）→ 只能回退旧路径，否则会完全答不了
            Emit($"第 {Round} 轮: 坐标解析失败 → 回退 JS 点击");
            return await ClickOptionsJsAsync(items);
        }
        if (resolved.Count == 0)
        {
            // 🔴 拟人开启时**不回退 JS 点离屏元素**：那会在「页面没滚动」的情况下把屏幕外的题答掉，
            //    正是「连页面都不滚动」的露怯点。交给 OffscreenBelow → RevealBelowAsync 滚进来后再答。
            Emit($"第 {Round} 轮: 目标均不在视口内 → 先滚动呈现，不直接点离屏元素");
            return (0, 0);
        }

        int clicked = 0, verified = 0;
        for (int k = 0; k < resolved.Count; k++)
        {
            var r = resolved[k];
            if (k > 0) await Human.BetweenQuestionsAsync(ct);

            // 🔴 2026-12-05 修复「点击投递不上去」的核心：
            //   解析脚本返回 Ok=false（元素在视口外 / 被遮挡 / elementFromPoint 命中别人）
            //   时**绝不能静默 continue** —— 那样这一题本轮什么都不做，下一轮重新解析还是 false，
            //   于是「匹配到 Admirable」+「点击未投递成功」可以无限循环（现场 22:23:56 起实证）。
            //   JS 点击不依赖坐标与命中测试，正是这种情形下的可靠路径 → 直接走单项 JS 回退。
            if (!r.Ok)
            {
                var oneBad = new List<ClickItem> { items[r.Index] };
                var (cb, vb) = await ClickOptionsJsAsync(oneBad);
                clicked += cb; verified += vb;
                continue;
            }

            // 悬停犹豫：2026-12-06 用户口径「纠结概率还是太高」。
            //   两层限制：① WantHover 概率已降到 0.05%–0.2%；
            //             ② **每题最多纠结一次** —— 同一题点不中会连续几十轮重试，
            //                若每轮都掷骰子，累积频率会被放大（用户看到的"频繁"就是这个）。
            if (r.AltX > 0 && !_hoveredKeys.Contains(items[r.Index].Key) && Human.WantHover())
            {
                _hoveredKeys.Add(items[r.Index].Key);
                try { await Human.HesitateAsync(_cdp!, r.AltX, r.AltY, ct); }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            // 改选项：默认关闭（会产生错误答案，见 AppConfig.HumanRevise 说明）
            if (r.High && r.AltX > 0 && Human.WantRevise())
            {
                try
                {
                    if (await Human.ClickAsync(_cdp!, r.AltX, r.AltY, ct))
                    {
                        clicked++;
                        Emit($"第 {Round} 轮: 模拟改选项（先点了同题另一项，随后改回正确答案）");
                        await Task.Delay(320 + Random.Shared.Next(620), ct);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            bool ok = false;
            try { ok = await Human.ClickAsync(_cdp!, r.X, r.Y, ct); }
            catch (OperationCanceledException) { throw; }
            catch { }
            if (ok) clicked++;

            bool sel = false;
            if (ok)
            {
                await Task.Delay(90 + Random.Shared.Next(180), ct);
                sel = await VerifyChoiceAsync(items[r.Index]);
            }
            if (sel)
            {
                verified++;
                // 2026-12-05：点完把鼠标移开（右半屏随机 / 原地不动），别停在选项上 —— 真人不会盯着选项看
                try { await Human.RetreatAsync(_cdp!, _lastVw, _lastVh, ct); }
                catch (OperationCanceledException) { throw; }
                catch { }
                continue;
            }

            // 真实点击没生效（被遮挡/坐标漂移/页面重绘）→ 单项回退 JS 点击
            var one = new List<ClickItem> { items[r.Index] };
            var (c2, v2) = await ClickOptionsJsAsync(one);
            clicked += c2;
            verified += v2;
        }
        return (clicked, verified);
    }

    private sealed class ResolveResult
    {
        public int Index; public bool Ok; public int X, Y, AltX, AltY; public bool High;
    }

    /// <summary>把待点项解析成主视口坐标（含命中测试与同题干扰项坐标）。只读，不点击。
    /// 返回 null = 解析脚本失败（调用方回退 JS）；空列表 = 脚本正常但没有任何可点目标。</summary>
    private async Task<List<ResolveResult>?> ResolveChoicesAsync(List<ClickItem> items)
    {
        var outp = new List<ResolveResult>();
        string script = @"
(async (items) => {
  const OPT_SEL = " + J(OptSel) + @";
  const vw = window.innerWidth || document.documentElement.clientWidth || 0;
  const vh = window.innerHeight || document.documentElement.clientHeight || 0;
  const visBox = el => { try { const r = el.getBoundingClientRect(); const st = getComputedStyle(el); return r.width > 1 && r.height > 1 && st.display !== 'none' && st.visibility !== 'hidden'; } catch (e) { return false; } };
  const inActiveSlide = el => { try { if (!el || !el.closest) return true; const s = el.closest('.swiper-slide'); return s ? s.classList.contains('swiper-slide-active') : true; } catch (e) { return true; } };
  const visBoxA = el => visBox(el) && inActiveSlide(el);
  const frozenC = el => { " + JsFrozenBody + @" };
  const cand = el => visBoxA(el) && !frozenC(el);
  const normTxt = s => (s || '').replace(/\s+/g, ' ').trim();
  const clean = el => { const c = el.cloneNode(true); c.querySelectorAll('.u3-audioPlayer, [slot*=audio], [class*=qst-controls], [class*=play-record]').forEach(e => e.remove()); return normTxt(c.textContent); };
  const stripLetter = t => { const m = t.match(/^([A-Fa-f])[.、)\s]+/); return m ? t.substring(m[0].length).trim() : t; };
  const isChecked = el => el.classList.contains('is-checked') || !!(el.closest('[class*=option]') && el.closest('[class*=option]').classList.contains('is-checked'));
  const isSel = el => { try { return el.classList.contains('u3-selected') || el.classList.contains('is-checked') || el.classList.contains('u3-right') || el.classList.contains('u3-wrong'); } catch (e) { return false; } };
  let scope = document.querySelector('.swiper-slide-active') || document.body;
  if (scope.querySelectorAll(OPT_SEL).length === 0) {
    for (const f of document.querySelectorAll('iframe,frame')) {
      try { const d = f.contentDocument; if (!d || !d.body) continue; const s2 = d.querySelector('.swiper-slide-active') || d.body; if (s2.querySelectorAll(OPT_SEL).length > 0) { scope = s2; break; } } catch (e) {}
    }
  }
  const out = [];
  for (let idx = 0; idx < items.length; idx++) {
    const it = items[idx] || {};
    const qid = it.q || '', oid = it.i || '', wn = normTxt(it.t || '').toLowerCase();
    let target = null;
    if (qid && oid) {
      try { target = scope.querySelector('.u3compo-qst[question_id=""' + qid + '""] .u3-qst-opt[u3-opt-id=""' + oid + '""]'); } catch (e) {}
      if (!target) { try { target = document.querySelector('.u3compo-qst[question_id=""' + qid + '""] .u3-qst-opt[u3-opt-id=""' + oid + '""]'); } catch (e) {} }
    }
    if (!target && wn) {
      const els = Array.from(scope.querySelectorAll(OPT_SEL)).filter(cand);
      for (const el of els) {
        if (isChecked(el) || isSel(el)) continue;
        const t = stripLetter(clean(el)).toLowerCase();
        if (t === wn) { target = el; break; }
      }
      if (!target) for (const el of els) {
        if (isChecked(el) || isSel(el)) continue;
        const t = stripLetter(clean(el)).toLowerCase();
        if (t && Math.min(t.length, wn.length) >= 4 && (t.includes(wn) || wn.includes(t))) { target = el; break; }
      }
    }
    if (!target || !cand(target) || isChecked(target) || isSel(target)) { out.push({ i: idx, ok: false }); continue; }
    const boxEl = target.classList.contains('u3-option-img') ? (target.querySelector('.u3-option-img__content') || target) : target;
    const r = boxEl.getBoundingClientRect();
    const cx = Math.round(r.left + r.width / 2), cy = Math.round(r.top + r.height / 2);
    if (!(cx > 4 && cy > 4 && cx < vw - 4 && cy < vh - 4)) { out.push({ i: idx, ok: false }); continue; }
    let hit = null; try { hit = document.elementFromPoint(cx, cy); } catch (e) {}
    const hitOk = !!(hit && (target === hit || target.contains(hit) || hit.contains(target)));
    let altX = 0, altY = 0;
    try {
      const qc = target.closest('.u3compo-qst, .u3-question-container, [class*=question-container], .u3-qst-ans') || scope;
      const alts = Array.from(qc.querySelectorAll(OPT_SEL)).filter(e => e !== target && cand(e) && !isChecked(e) && !isSel(e));
      if (alts.length) { const ar = alts[0].getBoundingClientRect(); const ax = Math.round(ar.left + ar.width / 2), ay = Math.round(ar.top + ar.height / 2); if (ax > 4 && ay > 4 && ax < vw - 4 && ay < vh - 4) { altX = ax; altY = ay; } }
    } catch (e) {}
    out.push({ i: idx, ok: hitOk, x: cx, y: cy, altX: altX, altY: altY });
  }
  return JSON.stringify({ items: out, vw: vw, vh: vh });
})(" + JsonSerializer.Serialize(items.Select(x => new { q = x.Qid, i = x.OptId, t = x.Text })) + @")";
        try
        {
            string json = await _cdp!.EvaluateStringAsync(script, 10000, _work?.Ctx);
            using var d = JsonDocument.Parse(json);
            // 顺带回填视口尺寸（供点击后「把鼠标移开」用），取不到就保留上次值
            if (d.RootElement.TryGetProperty("vw", out var vwEl) && vwEl.ValueKind == JsonValueKind.Number)
                _lastVw = vwEl.GetDouble();
            if (d.RootElement.TryGetProperty("vh", out var vhEl) && vhEl.ValueKind == JsonValueKind.Number)
                _lastVh = vhEl.GetDouble();
            if (!d.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
            foreach (var e in arr.EnumerateArray())
            {
                int i = e.TryGetProperty("i", out var iv) ? iv.GetInt32() : -1;
                if (i < 0 || i >= items.Count) continue;
                bool ok = e.TryGetProperty("ok", out var ov) && ov.ValueKind == JsonValueKind.True;
                outp.Add(new ResolveResult
                {
                    Index = i,
                    Ok = ok,
                    X = e.TryGetProperty("x", out var xv) ? xv.GetInt32() : 0,
                    Y = e.TryGetProperty("y", out var yv) ? yv.GetInt32() : 0,
                    AltX = e.TryGetProperty("altX", out var ax) ? ax.GetInt32() : 0,
                    AltY = e.TryGetProperty("altY", out var ay) ? ay.GetInt32() : 0,
                    High = items[i].High,
                });
            }
        }
        catch { return null; }
        return outp;
    }

    /// <summary>点击后复核：优先按 question_id + u3-opt-id 找元素，其次按坐标 elementFromPoint，再看选中类。</summary>
    private async Task<bool> VerifyChoiceAsync(ClickItem it)
    {
        string script = @"
(() => {
  const isSel = el => { try { return el.classList.contains('u3-selected') || el.classList.contains('is-checked') || el.classList.contains('u3-right') || el.classList.contains('u3-wrong'); } catch (e) { return false; } };
  const up = el => { let n = el, d = 0; while (n && d < 12) { if (isSel(n)) return true; n = n.parentElement; d++; } return false; };
  const q = " + JsonSerializer.Serialize(it.Qid) + @", o = " + JsonSerializer.Serialize(it.OptId) + @";
  let el = null;
  if (q && o) { try { el = document.querySelector('.u3compo-qst[question_id=""' + q + '""] .u3-qst-opt[u3-opt-id=""' + o + '""]'); } catch (e) {} }
  if (!el) {
    try {
      const wn = " + JsonSerializer.Serialize(it.Text) + @";
      const norm = s => (s || '').replace(/\s+/g, ' ').trim().toLowerCase();
      // 🔴 必须去掉选项字母前缀再比：解析侧有 stripLetter，复核侧漏了它 →
      //    「A. 选项甲」永远比不过「选项甲」，真机上表现为「点中了却 verified=false」。
      const stripLetter = t => { const m = t.match(/^([A-Fa-f])[.、)\s]+/); return m ? t.substring(m[0].length).trim() : t; };
      const sel = " + J(OptSel) + @";
      for (const c of document.querySelectorAll(sel)) {
        if (norm(stripLetter(c.textContent)) === norm(wn)) { el = c; break; }
      }
    } catch (e) {}
  }
  return JSON.stringify({ sel: el ? up(el) : false });
})()";
        try
        {
            string json = await _cdp!.EvaluateStringAsync(script, 6000, _work?.Ctx);
            using var d = JsonDocument.Parse(json);
            return d.RootElement.TryGetProperty("sel", out var s) && s.ValueKind == JsonValueKind.True;
        }
        catch { return false; }
    }

    /// <summary>点击选项（自研脚本）：支持 u3 诊断测试组件 —— 优先 question_id + u3-opt-id 组合定位
    /// （u3-opt-id 为真实字母，与显示顺序无关，配合 DOM 直读参考答案），退回文本匹配，再退通用 radio/checkbox。
    /// 执行上下文为工作帧（题目所在帧）。
    /// ⚠️ 这是**回退路径**：el.click() 的 isTrusted=false，拟人开启时会优先走真实鼠标点击。</summary>
    private async Task<(int Clicked, int Verified)> ClickOptionsJsAsync(List<ClickItem> items)
    {
        string script = @"
(async (items) => {
  const OPT_SEL = " + J(OptSel) + @";
  // v1.5.x 呈现门控：仅当元素真实与当前视口相交才算「可见」——离屏（翻页/滚动推到视口外的常驻题）不得作答
  // 修复：原来只判「垂直」相交。flipbook 的 swiper 是水平排列（8 个 slide 的 top 全是 -86、
  // 只靠 left 错开 880px），于是所有 slide 全部被判为「可见」——常驻题被反复答、below 被误计，
  // 推进（翻页/提交）永不触发。故补「水平」相交判定，并加 slide 宿主门控。
  const vw = window.innerWidth || document.documentElement.clientWidth || 0;
  const vis = el => { if (!el) return false; try { const r = el.getBoundingClientRect(); const st = getComputedStyle(el); if (r.width <= 1 || r.height <= 1 || st.visibility === 'hidden' || st.display === 'none') return false; const vh = window.innerHeight || document.documentElement.clientHeight || 0; if (vh > 0) { const M = 4; if (r.bottom <= -M || r.top >= vh + M) return false; } if (vw > 0) { const M = 4; if (r.right <= -M || r.left >= vw + M) return false; } return true; } catch (e) { return false; } };
  // 元素是否位于「当前呈现的 slide」内。常驻题散落在同文档各 slide 中，
  // 仅凭视口相交不足以排除，必须显式判宿主 slide 是否为 active。非 swiper 页面恒为 true。
  const inActiveSlide = el => { try { if (!el || !el.closest) return true; const s = el.closest('.swiper-slide'); return s ? s.classList.contains('swiper-slide-active') : true; } catch (e) { return true; } };
  const visA = el => vis(el) && inActiveSlide(el);
  // **不依赖视口**的判定（有布局盒 + 在当前活动页即可）。选项点击走 JS el.click()，与坐标无关；
  //   只有滚轮需要视口内坐标 —— 所以「题在视口外」不该妨碍点选（用户口径：不下滑也能直接填答案）。
  //   ⚠️ 必须带 inActiveSlide，否则会点到**别人页**的常驻题（翻车原因）。
  const visBox = el => { try { const r = el.getBoundingClientRect(); const st = getComputedStyle(el); return r.width > 1 && r.height > 1 && st.display !== 'none' && st.visibility !== 'hidden'; } catch (e) { return false; } };
  const visBoxA = el => visBox(el) && inActiveSlide(el);
  // 冻结题判定（u3-disable = 客户端尚未允许作答）
  // 冻结判定 = 能否作答的编码点，**与探针共用同一份实现**（C# JsFrozenBody）。
  const frozenC = el => { " + JsFrozenBody + @" };
  const cand = el => visBoxA(el) && !frozenC(el);
  const normTxt = s => (s || '').replace(/\s+/g, ' ').trim();
  // 额外剔除「控件条 / 录音条」——实测 .u3-qst-controls-text（听录音/看原文/同类题）是**隐藏**
  //   UI 提示，却会被 textContent 原样读进来，把题干/选项文本顶替成提示词。同根因两处（题干、选项）一起改。
  const clean = el => { const c = el.cloneNode(true); c.querySelectorAll('.u3-audioPlayer, [slot*=audio], [class*=qst-controls], [class*=play-record]').forEach(e => e.remove()); return normTxt(c.textContent); };
  const stripLetter = t => { const m = t.match(/^([A-Fa-f])[.、)\s]+/); return m ? t.substring(m[0].length).trim() : t; };
  const isChecked = el => el.classList.contains('is-checked') || !!(el.closest('[class*=option]') && el.closest('[class*=option]').classList.contains('is-checked'));
  let scope = document.querySelector('.swiper-slide-active') || document.body;
  if (scope.querySelectorAll(OPT_SEL).length === 0) {
    for (const f of document.querySelectorAll('iframe,frame')) {
      try {
        const d = f.contentDocument; if (!d || !d.body) continue;
        const s2 = d.querySelector('.swiper-slide-active') || d.body;
        if (s2.querySelectorAll(OPT_SEL).length > 0) { scope = s2; break; }
      } catch (e) {}
    }
  }
  let clicked = 0, verified = 0;
  // 点后复核用的选中态判定（诊断测试组件 u3-selected / 老组件 is-checked / 已判正误 u3-right|u3-wrong）
  const isSel = el => { try { return el.classList.contains('u3-selected') || el.classList.contains('is-checked') || el.classList.contains('u3-right') || el.classList.contains('u3-wrong'); } catch (e) { return false; } };
  for (const it of items) {
    const qid = (it && it.q) || '';
    const oid = (it && it.i) || '';
    const wn = normTxt((it && it.t) || '').toLowerCase();
    const isCheckedQst = el => { try { return el.classList.contains('u3-selected'); } catch (e) {} return false; };
    let target = null;
    // ① u3 诊断测试：question_id + u3-opt-id 定位（选项显示顺序被打乱，必须按真实字母定位）
    if (qid && oid) {
      try { target = scope.querySelector('.u3compo-qst[question_id=""' + qid + '""] .u3-qst-opt[u3-opt-id=""' + oid + '""]'); } catch (e) {}
      if (!target) { try { target = document.querySelector('.u3compo-qst[question_id=""' + qid + '""] .u3-qst-opt[u3-opt-id=""' + oid + '""]'); } catch (e) {} }
    }
    // ② 文本匹配（u3-option / u3-qst-opt 通用）
    if (!target && wn) {
      const els = Array.from(scope.querySelectorAll(OPT_SEL)).filter(cand);
      for (const el of els) {
        if (isChecked(el) || isCheckedQst(el)) continue;
        const t = stripLetter(clean(el)).toLowerCase();
        if (t === wn) { target = el; break; }
      }
      if (!target) for (const el of els) {
        if (isChecked(el) || isCheckedQst(el)) continue;
        const t = stripLetter(clean(el)).toLowerCase();
        if (t && Math.min(t.length, wn.length) >= 4 && (t.includes(wn) || wn.includes(t))) { target = el; break; }
      }
    }
    if (target && !cand(target)) target = null;   // 布局盒 + 活动页 + 非冻结题
    if (target) {
      const clickTarget = target.classList.contains('u3-option-img') ? (target.querySelector('.u3-option-img__content') || target) : target;
      clickTarget.click();
      const rd = target.querySelector('.u3-qst-opt-radio');
      if (rd && rd !== target) { try { rd.click(); } catch (e) {} }
      clicked++;
      await new Promise(r => setTimeout(r, 220 + Math.floor(Math.random() * 480))); // 非固定停顿，更像人工
      if (isSel(target)) verified++;   // 点后复核 —— 客户端未放行时不记账，这里必须能看出来
      continue;
    }
    if (!wn) continue;
    // 通用兜底：radio/checkbox 的 label 文本匹配（含同源 iframe 与 shadowRoot）
    const roots = [document];
    document.querySelectorAll('iframe,frame').forEach(f => { try { const d = f.contentDocument; if (d && d.body) roots.push(d); } catch (e) {} });
    try { const walk = n => { n.querySelectorAll('*').forEach(e => { if (e.shadowRoot) { roots.push(e.shadowRoot); walk(e.shadowRoot); } }); }; walk(document); } catch (e) {}
    outer:
    for (const root of roots) {
      let radios; try { radios = root.querySelectorAll('input[type=radio],input[type=checkbox]'); } catch (e) { continue; }
      for (const el of radios) {
        if (!visBoxA(el) || el.disabled || el.checked) continue;
        if (frozenC(el)) continue;   // 与探针共用同一份冻结判定（compose：原来这里各写一份）
        let t = '';
        let lab = el.closest ? el.closest('label') : null;
        if (!lab && el.id) { const rn = el.getRootNode(); if (rn && rn.querySelector) { try { lab = rn.querySelector('label[for=""' + el.id + '""]'); } catch (e2) {} } }
        if (lab) t = normTxt(lab.textContent);
        if (!t && el.parentElement) {
          const c = el.parentElement.cloneNode(true);
          c.querySelectorAll('input,textarea,button,select').forEach(x => x.remove());
          t = normTxt(c.textContent);
        }
        t = stripLetter(t).toLowerCase();
        if (t === wn || (t && Math.min(t.length, wn.length) >= 4 && (t.includes(wn) || wn.includes(t)))) {
          try { (lab || el).click(); } catch (e) { try { el.click(); } catch (e2) {} }
          clicked++;
          await new Promise(r => setTimeout(r, 220 + Math.floor(Math.random() * 480))); // 非固定停顿，更像人工
          if (el.checked) verified++;   // 点后复核（通用 radio/checkbox 兜底路径）
          break outer;
        }
      }
    }
  }
  return JSON.stringify({ clicked: clicked, verified: verified });
})(" + JsonSerializer.Serialize(items.Select(x => new { q = x.Qid, i = x.OptId, t = x.Text })) + @")";
        string json = await _cdp!.EvaluateStringAsync(script, 10000, _work?.Ctx);
        try
        {
            using var d = JsonDocument.Parse(json);
            var r = d.RootElement;
            int ck = r.TryGetProperty("clicked", out var c) ? c.GetInt32() : 0;
            // 缺 verified 字段时按「已生效」处理，保持旧行为（旧脚本/解析异常不误伤）
            int vf = r.TryGetProperty("verified", out var v) ? v.GetInt32() : ck;
            return (ck, vf);
        }
        catch { return (0, 0); }
    }

    /// <summary>填空统一入口：拟人开启且在主 frame 时，走「真实点击输入框 + 逐字键入」；
    /// 否则（或打字没落进输入框）回退原生 setter 批量填充。</summary>
    private async Task<int> FillInputsAsync(string answer)
    {
        if (string.IsNullOrEmpty(answer)) return 0;
        if (!Human.Enabled || !IsMainFrame()) return await FillInputsJsAsync(answer);

        var ct = _cts?.Token ?? CancellationToken.None;
        var coords = await ResolveInputsAsync();
        if (coords.Count == 0) return await FillInputsJsAsync(answer);

        int filled = 0;
        foreach (var (x, y) in coords)
        {
            await Human.BetweenQuestionsAsync(ct);
            bool ok = false;
            try { ok = await Human.ClickAsync(_cdp!, x, y, ct); }
            catch (OperationCanceledException) { throw; }
            catch { }
            if (!ok) continue;
            await Task.Delay(140 + Random.Shared.Next(220), ct);
            // 点击未必真把焦点交给输入框（覆盖层/只读态）→ 确认焦点，否则显式 focus（JS focus 本身不可见）
            if (!await EnsureInputFocusAsync()) continue;
            try { await Human.TypeAsync(_cdp!, answer, ct); }
            catch (OperationCanceledException) { throw; }
            catch { }
            await Task.Delay(120 + Random.Shared.Next(200), ct);
            if (await VerifyFocusedInputAsync(answer)) filled++;
            else if (await SetFocusedInputAsync(answer)) filled++;   // 键入结果不精确 → 精确回填，绝不留下错值
            // 失焦保存类题型：键入后必须 blur，客户端才会把答案记下
            try
            {
                await _cdp!.EvaluateStringAsync(
                    "(document.activeElement&&document.activeElement.blur&&document.activeElement.blur(),1)",
                    3000, _work?.Ctx);
            }
            catch { }
            await Task.Delay(120 + Random.Shared.Next(180), ct);
        }
        // 打字没落进去（被遮挡/受控组件拦截）→ 只对**仍为空**的输入框走 setter 兜底
        int rest = await FillInputsJsAsync(answer);
        return filled + rest;
    }

    /// <summary>解析「视口内、空着的输入框」中心坐标（主 frame 视口）。只读。</summary>
    private async Task<List<(int X, int Y)>> ResolveInputsAsync()
    {
        string script = @"
(() => {
  const INPUT_SEL = " + J(InputSel) + @";
  const vw = window.innerWidth || document.documentElement.clientWidth || 0;
  const vh = window.innerHeight || document.documentElement.clientHeight || 0;
  const visBox = el => { try { const r = el.getBoundingClientRect(); const st = getComputedStyle(el); return r.width > 1 && r.height > 1 && st.display !== 'none' && st.visibility !== 'hidden'; } catch (e) { return false; } };
  const inActiveSlide = el => { try { if (!el || !el.closest) return true; const s = el.closest('.swiper-slide'); return s ? s.classList.contains('swiper-slide-active') : true; } catch (e) { return true; } };
  const visBoxA = el => visBox(el) && inActiveSlide(el);
  const frozenC = el => { " + JsFrozenBody + @" };
  const cand = el => visBoxA(el) && !frozenC(el);
  let scope = document.querySelector('.swiper-slide-active') || document.body;
  if (scope.querySelectorAll(INPUT_SEL).length === 0) {
    for (const f of document.querySelectorAll('iframe,frame')) {
      try {
        const d = f.contentDocument; if (!d || !d.body) continue;
        const s2 = d.querySelector('.swiper-slide-active') || d.body;
        if (s2.querySelectorAll(INPUT_SEL).length > 0) { scope = s2; break; }
      } catch (e) {}
    }
  }
  const out = [];
  for (const el of Array.from(scope.querySelectorAll(INPUT_SEL)).filter(cand)) {
    if ((el.value || '').length > 0) continue;
    const r = el.getBoundingClientRect();
    const x = Math.round(r.left + r.width / 2), y = Math.round(r.top + r.height / 2);
    if (x > 4 && y > 4 && x < vw - 4 && y < vh - 4) out.push({ x: x, y: y });
  }
  return JSON.stringify(out);
})()";
        var list = new List<(int, int)>();
        try
        {
            string json = await _cdp!.EvaluateStringAsync(script, 8000, _work?.Ctx);
            using var d = JsonDocument.Parse(json);
            foreach (var e in d.RootElement.EnumerateArray())
            {
                int x = e.TryGetProperty("x", out var xv) ? xv.GetInt32() : 0;
                int y = e.TryGetProperty("y", out var yv) ? yv.GetInt32() : 0;
                if (x > 0 && y > 0) list.Add((x, y));
            }
        }
        catch { }
        return list;
    }

    /// <summary>确认焦点在输入框上；不在就显式 focus 一个空输入框。返回是否已就绪。</summary>
    private async Task<bool> EnsureInputFocusAsync()
    {
        string js = @"(() => {
  try {
    const e = document.activeElement;
    if (e && (e.tagName === 'INPUT' || e.tagName === 'TEXTAREA')) return JSON.stringify({ ok: true });
    const cands = Array.from(document.querySelectorAll(" + J(InputSel) + @"));
    const el = cands.find(x => !(x.value || '').length) || cands[0] || null;
    if (!el) return JSON.stringify({ ok: false });
    el.focus();
    return JSON.stringify({ ok: document.activeElement === el });
  } catch (err) { return JSON.stringify({ ok: false }); }
})()";
        try
        {
            string json = await _cdp!.EvaluateStringAsync(js, 4000, _work?.Ctx);
            using var d = JsonDocument.Parse(json);
            return d.RootElement.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
        }
        catch { return false; }
    }

    /// <summary>键入后复核：当前焦点输入框的值是否**与答案完全一致**（不只是非空——错值比空值更糟）。</summary>
    private async Task<bool> VerifyFocusedInputAsync(string expected)
    {
        try
        {
            string js = "(()=>{const e=document.activeElement;const v=(e&&typeof e.value==='string')?e.value:'';"
                      + "return JSON.stringify({ok:v.trim()===" + JsonSerializer.Serialize(expected.Trim()) + "})})()";
            string json = await _cdp!.EvaluateStringAsync(js, 4000, _work?.Ctx);
            using var d = JsonDocument.Parse(json);
            return d.RootElement.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
        }
        catch { return false; }
    }

    /// <summary>精确回填当前焦点输入框（原生 setter + input/change）。仅在键入结果不一致时使用，保证不留错值。</summary>
    private async Task<bool> SetFocusedInputAsync(string answer)
    {
        string js = @"(() => {
  try {
    const e = document.activeElement;
    if (!e || typeof e.value !== 'string') return JSON.stringify({ ok: false });
    const proto = e.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
    const setter = Object.getOwnPropertyDescriptor(proto, 'value').set;
    if (!setter) return JSON.stringify({ ok: false });
    setter.call(e, " + JsonSerializer.Serialize(answer) + @");
    e.dispatchEvent(new Event('input', { bubbles: true }));
    e.dispatchEvent(new Event('change', { bubbles: true }));
    return JSON.stringify({ ok: e.value === " + JsonSerializer.Serialize(answer) + @" });
  } catch (err) { return JSON.stringify({ ok: false }); }
})()";
        try
        {
            string json = await _cdp!.EvaluateStringAsync(js, 4000, _work?.Ctx);
            using var d = JsonDocument.Parse(json);
            return d.RootElement.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
        }
        catch { return false; }
    }

    /// <summary>填空（JS 回退）：原生 setter 赋值 + input/change 事件（Vue 受控输入的通用写法），
    /// 再补 mousedown/mouseup/click/focusin 提交"已作答"，最后 blur 保存（失焦保存类题型）。
    /// ⚠️ 这条路径没有键盘事件，是旧行为的兜底；拟人开启时优先走真实键入。</summary>
    private async Task<int> FillInputsJsAsync(string answer)
    {
        string script = @"
(async (answer) => {
  const INPUT_SEL = " + J(InputSel) + @";
  // v1.5.x 呈现门控：仅当元素真实与当前视口相交才算「可见」——离屏填空不得作答
  // 修复：原来只判「垂直」相交。flipbook 的 swiper 是水平排列（8 个 slide 的 top 全是 -86、
  // 只靠 left 错开 880px），于是所有 slide 全部被判为「可见」——常驻题被反复答、below 被误计，
  // 推进（翻页/提交）永不触发。故补「水平」相交判定，并加 slide 宿主门控。
  const vw = window.innerWidth || document.documentElement.clientWidth || 0;
  const vis = el => { if (!el) return false; try { const r = el.getBoundingClientRect(); const st = getComputedStyle(el); if (r.width <= 1 || r.height <= 1 || st.visibility === 'hidden' || st.display === 'none') return false; const vh = window.innerHeight || document.documentElement.clientHeight || 0; if (vh > 0) { const M = 4; if (r.bottom <= -M || r.top >= vh + M) return false; } if (vw > 0) { const M = 4; if (r.right <= -M || r.left >= vw + M) return false; } return true; } catch (e) { return false; } };
  // 元素是否位于「当前呈现的 slide」内。常驻题散落在同文档各 slide 中，
  // 仅凭视口相交不足以排除，必须显式判宿主 slide 是否为 active。非 swiper 页面恒为 true。
  const inActiveSlide = el => { try { if (!el || !el.closest) return true; const s = el.closest('.swiper-slide'); return s ? s.classList.contains('swiper-slide-active') : true; } catch (e) { return true; } };
  const visA = el => vis(el) && inActiveSlide(el);
  // **不依赖视口**的判定（有布局盒 + 在当前活动页即可）。选项点击走 JS el.click()，与坐标无关；
  //   只有滚轮需要视口内坐标 —— 所以「题在视口外」不该妨碍点选（用户口径：不下滑也能直接填答案）。
  //   ⚠️ 必须带 inActiveSlide，否则会点到**别人页**的常驻题（翻车原因）。
  const visBox = el => { try { const r = el.getBoundingClientRect(); const st = getComputedStyle(el); return r.width > 1 && r.height > 1 && st.display !== 'none' && st.visibility !== 'hidden'; } catch (e) { return false; } };
  const visBoxA = el => visBox(el) && inActiveSlide(el);
  // 冻结题判定（u3-disable = 客户端尚未允许作答）
  // 冻结判定 = 能否作答的编码点，**与探针共用同一份实现**（C# JsFrozenBody）。
  const frozenC = el => { " + JsFrozenBody + @" };
  const cand = el => visBoxA(el) && !frozenC(el);
  let scope = document.querySelector('.swiper-slide-active') || document.body;
  if (scope.querySelectorAll(INPUT_SEL).length === 0) {
    for (const f of document.querySelectorAll('iframe,frame')) {
      try {
        const d = f.contentDocument; if (!d || !d.body) continue;
        const s2 = d.querySelector('.swiper-slide-active') || d.body;
        if (s2.querySelectorAll(INPUT_SEL).length > 0) { scope = s2; break; }
      } catch (e) {}
    }
  }
  const ins = Array.from(scope.querySelectorAll(INPUT_SEL)).filter(cand);
  let filled = 0;
  const touched = [];
  for (const el of ins) {
    if ((el.value || '').length > 0) continue;
    const proto = el.tagName === 'TEXTAREA' ? window.HTMLTextAreaElement.prototype : window.HTMLInputElement.prototype;
    const setter = Object.getOwnPropertyDescriptor(proto, 'value').set;
    if (!setter) continue;
    try { el.focus(); } catch (e) {}
    setter.call(el, answer);
    el.dispatchEvent(new Event('input', { bubbles: true }));
    el.dispatchEvent(new Event('change', { bubbles: true }));
    el.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    el.dispatchEvent(new MouseEvent('mouseup', { bubbles: true }));
    el.dispatchEvent(new MouseEvent('click', { bubbles: true }));
    el.dispatchEvent(new Event('focusin', { bubbles: true }));
    touched.push(el);
    filled++;
    await new Promise(r => setTimeout(r, 220 + Math.floor(Math.random() * 480))); // 非固定停顿，更像人工
  }
  for (const el of touched) { try { el.dispatchEvent(new FocusEvent('blur')); } catch (e) {} }
  return JSON.stringify({ filled: filled });
})(" + JsonSerializer.Serialize(answer) + @")";
        string json = await _cdp!.EvaluateStringAsync(script, 10000, _work?.Ctx);
        try
        {
            using var d = JsonDocument.Parse(json);
            return d.RootElement.TryGetProperty("filled", out var f) ? f.GetInt32() : 0;
        }
        catch { return 0; }
    }

    /// <summary>本页答完后「通读滚动到底」：像人一样分几段往下翻，每段停一下，到底即止。
    /// 目的不是揭示内容（答题并不依赖视口），而是让滚动位置与滚轮事件序列看起来像真人读过一遍。
    /// 原实现答完直接翻页 → 滚动条永远停在顶部，这是「没人读过这页」的直接证据。</summary>
    private async Task<(bool Moved, bool Flipped)> WalkPageAsync(CdpClient cdp, CancellationToken token)
    {
        long workCtx = _work?.Ctx ?? -1;
        long? ctx = workCtx > 0 ? workCtx : null;
        int x, y;
        try
        {
            string j = await cdp.EvaluateStringAsync(
                "JSON.stringify({x:Math.round((window.innerWidth||0)/2),y:Math.round((window.innerHeight||0)*0.6)})",
                4000, ctx);
            using var d = JsonDocument.Parse(j);
            x = d.RootElement.GetProperty("x").GetInt32();
            y = d.RootElement.GetProperty("y").GetInt32();
        }
        catch { return (false, false); }
        if (x <= 0 || y <= 0) return (false, false);

        if (Human.Enabled)
        {
            try { await Human.HoverAsync(cdp, x, y, token); }
            catch (OperationCanceledException) { throw; }
            catch { return (false, false); }
        }

        var (top0, min0, ok0) = await ScrollStateAsync(ctx);
        if (!ok0) return (false, false);
        string sig0 = await PageSigAsync(cdp, ctx);   // 页面签名：滚动被接管成"翻页"时靠它判定真的换了内容
        int top = top0, min = min0, steps = 0;
        for (int i = 1; i <= 6; i++)
        {
            // 🔴 2026-12-06 用户口径：翻页 = 滚轮下拉；幅度参照 OCR 板块（720px/次，实际约 0.67×≈480px）。
            //   拟人开启：Human.WheelAsync（分段加减速 + 随机停顿 + 回拉）；
            //   拟人关闭：WheelRawAsync（一次到位）—— 滚动是推进核心，绝不能因为拟人关了就不滚。
            int seg = 600 + Random.Shared.Next(281);   // 600–880px（实际约 400–590px，接近 OCR 的 720 请求级）
            try
            {
                if (Human.Enabled) await Human.WheelAsync(cdp, x, y, seg, token);
                else await WheelRawAsync(cdp, x, y, seg, token);
            }
            catch (OperationCanceledException) { throw; }
            catch { break; }
            await Task.Delay(300 + Random.Shared.Next(450), token);

            var (t, m, ok) = await ScrollStateAsync(ctx);
            if (!ok) break;
            string sig1 = await PageSigAsync(cdp, ctx);
            // 判定「真的动了」的三路信号：
            //   ① scrollTop 增加（原生滚动容器）
            //   ② 活动页内容整体上移（JS 改 transform 的滚动）
            //   ③ 页面签名变化（滚动被客户端接管成"翻页"——此时 ①② 都不变，但内容换了）
            bool scrolled = t > top + 1 || m < min - 1;
            bool flipped = sig1.Length > 0 && sig0.Length > 0 && sig1 != sig0;
            if (!scrolled && !flipped) break;   // 三路都没变 = 真到底 / 不足一屏
            if (flipped)
            {
                Emit($"第 {Round} 轮: 滚轮下拉已推进到下一屏（页面内容已变化）");
                return (true, true);             // 已翻页：下一轮重新快照，按新页作答
            }
            top = t; min = m; sig0 = sig1; steps++;
        }

        if (steps == 0)
        {
            Emit($"第 {Round} 轮: 滚轮下拉无位移（内容不足一屏，或已到底）");
            return (false, false);
        }
        Emit($"第 {Round} 轮: 已滚轮下拉 {steps} 段并到底（滚动条不再停在顶部）");
        return (true, false);
    }

    /// <summary>不受拟人开关影响的「原始滚轮」：翻页是核心功能，不能因为拟人关闭就不滚。
    /// （Human.WheelAsync 在 Enabled=false 时直接 return；这里直发 CDP。）</summary>
    private static async Task WheelRawAsync(CdpClient cdp, int x, int y, int deltaY, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await cdp.CallAsync("Input.dispatchMouseEvent",
            "{\"type\":\"mouseWheel\",\"x\":" + x + ",\"y\":" + y
            + ",\"deltaX\":0,\"deltaY\":" + deltaY + ",\"button\":\"none\",\"clickCount\":0}", 4000);
    }

    /// <summary>只读取页面内容签名（工作帧正文 + 活动 swiper 索引），用于判定「滚轮下拉是否换屏」。</summary>
    private async Task<string> PageSigAsync(CdpClient cdp, long? ctx)
    {
        const string js = @"(() => {
  try {
    const t = (document.body && document.body.innerText ? document.body.innerText : '').replace(/\s+/g, ' ').slice(0, 400);
    const sw = document.querySelector('.swiper-slide-active');
    let idx = '';
    try { const s = document.querySelector('.swiper'); if (s && s.swiper) idx = String(s.swiper.activeIndex); } catch (e) {}
    let n = 0; try { n = document.querySelectorAll('.u3compo-qst').length; } catch (e) {}
    return JSON.stringify({ t: t, i: idx, n: n });
  } catch (e) { return ''; }
})()";
        try { return await cdp.EvaluateStringAsync(js, 5000, ctx); }
        catch { return ""; }
    }

    /// <summary>只读：**真正在滚的容器**的纵向位置 + 活动页内容的最小 top（任一变化即可判定「真的滚动了」）。
    ///
    /// 🔴 2026-12-06 实证修复「下拉幅度不足」：
    ///   通用作答页（resources/&lt;id&gt;/index.html）是 SPA，`document.scrollingElement` 的
    ///   scrollHeight == clientHeight（实测 958/958）——**document 根本不能滚**；
    ///   真正滚动的是活动页里的 `.slide_cont`（实测 scrollHeight 2267 / clientHeight 780）。
    ///   旧实现只读 document.scrollTop → 恒为 0 → `t > top+1` 永远不成立 →
    ///   WalkPageAsync 滚一段就判"没动"退出，用户侧就是"下拉幅度不足"。
    ///   现改为：优先读活动 slide 内 overflow:auto/scroll 且内容溢出的最近容器，读不到再退回 document。
    /// </summary>
    private async Task<(int Top, int MinTop, bool Ok)> ScrollStateAsync(long? ctx)
    {
        const string js = @"(() => {
  try {
    const active = document.querySelector('.swiper-slide-active') || document.body;
    // 找活动页里真正可滚的容器（内容高度 > 可视高度）
    let sc = null;
    for (const el of [active, ...active.querySelectorAll('*')]) {
      try {
        const st = getComputedStyle(el);
        if (st.overflowY !== 'auto' && st.overflowY !== 'scroll' && st.overflowY !== 'overlay') continue;
        if (el.scrollHeight <= el.clientHeight + 4) continue;
        sc = el; break;
      } catch (e) {}
    }
    if (!sc) { const se = document.scrollingElement || document.documentElement; if (se && se.scrollHeight > se.clientHeight + 4) sc = se; }
    let min = null;
    active.querySelectorAll('.u3compo-qst, .u3-option, .u3-question-text').forEach(qc => {
      try { const r = qc.getBoundingClientRect(); if (r.width > 1 && r.height > 1) { if (min === null || r.top < min) min = r.top; } } catch (e) {}
    });
    return JSON.stringify({ top: sc ? Math.round(sc.scrollTop || 0) : 0, min: min === null ? -99999 : Math.round(min) });
  } catch (e) { return JSON.stringify({ top: 0, min: -99999 }); }
})()";
        try
        {
            string json = await _cdp!.EvaluateStringAsync(js, 5000, ctx);
            using var d = JsonDocument.Parse(json);
            return (d.RootElement.GetProperty("top").GetInt32(),
                    d.RootElement.GetProperty("min").GetInt32(), true);
        }
        catch { return (0, -99999, false); }
    }

    /// <summary>长页防漏答：把视口下方、含未选中选项的题「滚进」视口。
    /// 重写（用户反馈「DOM 里模拟滚动无法实现」）：
    ///   原实现只有 `scrollIntoView({behavior:'smooth'})`，且**不核对是否真的滚动就 return true**。
    ///   天学网 flipbook 是 Swiper 横向排列 + `overflow:hidden`，纵向滚动由 JS 接管（改 transform），
    ///   这类页面上 `scrollIntoView` / `scrollTop` 都是空操作 —— 于是它既滚不动、又谎报成功，
    ///   白耗 2 次重试轮次（每轮还会重新快照），下方题目始终漏答。
    ///   现改为三步，每步都可核对：
    ///     ① 只读探测：活动 slide 内、视口下方、含未选中的题 → 取其在**视口内**的落点 (x,y) 与当前 top；
    ///     ② 受信任滚轮：CDP `Input.dispatchMouseEvent{type:'mouseWheel'}` 在该点派发（与 OCR 路径
    ///        的 Win32 `WM_MOUSEWHEEL` 同源、属真实输入事件；原生滚动容器与 JS 接管的滚动都响应），
    ///        ≤6 步、每步 `WheelStepPx`(=240px，由 160 提升 1.5×)、带随机停顿；
    ///        页面看到的 isTrusted 为真，与人工滚轮一致；
    ///     ③ 复核：重新统计「下方未答集合」，**没变化就如实返回 false + 原因**，绝不谎报。
    /// 仅滚动，不点击、不改 DOM 内容。执行上下文沿用工作帧（与 ClickOptionsAsync / TryAdvanceAsync 一致）。
    /// 返回 (是否真的滚动了, 原因)；原因既进日志，也决定「还值不值得再重试」（见 DoRoundAsync）。</summary>
    private async Task<(bool Scrolled, string Reason)> RevealBelowAsync()
    {
        const int MaxWheelSteps = 6;      // 每步 WheelStepPx px、最多约 1.5 屏（原 160px/1 屏）
        // 单步内发送重试次数。CDP 的 ack 会**偶发**收不到（2026-09-30 实测：4s 超时，
        //   而同一时刻 Runtime.evaluate 仍 1ms 返回 → 是偶发丢 ack，不是页面滚不动）。
        const int WheelSendAttempts = 2;
        long workCtx = _work?.Ctx ?? -1;
        long? ctx = workCtx > 0 ? workCtx : null;

        // ① 只读探测：最靠上的那道「视口下方未答题」+ 视口内的滚轮落点
        string probe = @"
/* PROBE_BELOW_V2 */
(() => {
  const M = 4;
  const vw = window.innerWidth || document.documentElement.clientWidth || 0;
  const vh = window.innerHeight || document.documentElement.clientHeight || 0;
  if (vh <= 0 || vw <= 0) return JSON.stringify({ target: false, reason: 'no-viewport' });
  const inActiveSlide = el => { try { const s = el.closest ? el.closest('.swiper-slide') : null; return s ? s.classList.contains('swiper-slide-active') : true; } catch (e) { return true; } };
  const SEL = " + J(OptSel) + @";
  const isSel = el => { try { return el.classList.contains('u3-selected') || el.classList.contains('is-checked') || el.classList.contains('u3-right') || el.classList.contains('u3-wrong'); } catch (e) { return false; } };
  const frozen = el => { " + JsFrozenBody + @" };
  // 🔴 2026-12-06 修复「下拉不足」的第二个根因：
  //   旧探针只认 `.u3compo-qst` 当「一道题」，而通用作答页的题是 `.u3-choice__question--options-cell`
  //   + `.u3-option`，**没有 u3compo-qst** → 探针永远 no-target，一次都不滚。
  //   现改为**以选项为最小单位**：任何「未选中、未冻结、在视口下方」的选项都算待滚目标，与题容器类名无关。
  const scopes = [document.querySelector('.swiper-slide-active') || document.body];
  document.querySelectorAll('iframe,frame').forEach(f => { try { const d = f.contentDocument; if (d && d.body) scopes.push(d.querySelector('.swiper-slide-active') || d.body); } catch (e) {} });
  let best = null, nBelow = 0, minAll = null;
  for (const sc of scopes) {
    sc.querySelectorAll(SEL).forEach(el => {
      try {
        if (!inActiveSlide(el)) return;
        const r = el.getBoundingClientRect();
        if (!(r.width > 1 && r.height > 1)) return;
        if (minAll === null || r.top < minAll) minAll = r.top;
        if (isSel(el) || frozen(el)) return;        // 已答 / 被冻结的不作为滚动目标
        if (r.top < vh - M) return;                 // 不在视口下方
        nBelow++;
        if (best === null || r.top < best.top) best = { top: r.top, left: r.left, w: r.width };
      } catch (e) {}
    });
  }
  if (best === null) return JSON.stringify({ target: false, reason: 'no-target' });
  // 滚轮落点必须**落在视口内**（CDP 派发到视口外的坐标可能被丢弃）；横向取该选项中线。
  // 纵向给**两个**候选（0.6 / 0.25 屏）：万一某点被「吞事件」的元素（音频控件等）挡住，还有备选。
  const cx = Math.round(Math.min(vw - M - 2, Math.max(M + 2, best.left + best.w / 2)));
  const cy = Math.round(Math.min(vh - M - 2, Math.max(M + 2, vh * 0.6)));
  const cy2 = Math.round(Math.min(vh - M - 2, Math.max(M + 2, vh * 0.25)));
  return JSON.stringify({ target: true, x: cx, y: cy, y2: cy2, n: nBelow, minAll: minAll === null ? -99999 : Math.round(minAll) });
})()";
        int tx, ty, ty2, minAllFirst;
        try
        {
            string pj = await _cdp!.EvaluateStringAsync(probe, 8000, ctx);
            using var pd = JsonDocument.Parse(pj);
            var p = pd.RootElement;
            if (!p.TryGetProperty("target", out var tg) || tg.ValueKind != JsonValueKind.True)
                return (false, p.TryGetProperty("reason", out var rr) ? (rr.GetString() ?? "") : "no-target");
            tx = p.TryGetProperty("x", out var xv) ? xv.GetInt32() : 0;
            ty = p.TryGetProperty("y", out var yv) ? yv.GetInt32() : 0;
            ty2 = p.TryGetProperty("y2", out var y2v) ? y2v.GetInt32() : ty;
            minAllFirst = p.TryGetProperty("minAll", out var mv) ? mv.GetInt32() : -99999;
        }
        catch (Exception ex) { return (false, "probe-error:" + ex.GetType().Name); }
        if (tx <= 0 || ty <= 0) return (false, "no-coord");

        // 拟人：先把鼠标移到滚轮落点。人不会在光标停在别处时凭空滚动，
        // 页面若记录 mouseWheel 的坐标，会看到「指针瞬移」这一非人特征。
        if (Human.Enabled)
        {
            try { await Human.HoverAsync(_cdp!, tx, ty, _cts?.Token ?? CancellationToken.None); }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        // ② 受信任滚轮 → ③ 复核（活动页是否真的滚动过）
        // 🔴 判据必须是「活动页最小 top 变小」或「下方未答条数归零」：
        //    下方集合会**从顶部缩减**（上面的题先滚进视口），只盯"下方最小 top"反而会变大 → 误判成没动。
        bool moved = false;
        string why = "wheel-ineffective";
        string sigFirst = await PageSigAsync(_cdp!, ctx);   // 滚动前签名（判「滚轮被接管成翻页」）
        for (int step = 1; step <= MaxWheelSteps; step++)
        {
            int wy = (step % 2 == 1) ? ty : ty2;      // 交替两个落点，绕开"吞事件"的元素
            // 旧写法一次异常就 `return wheel-error`，被上层判成「结构性滚不动」→ 直接放行、**该题漏答**。
            //   现在单步内重试（≤WheelSendAttempts 次、带抖动退避）；连接真的断了就立刻上报 `:disconnected`，
            //   由上层置位强制重挂目标，下一轮重来。
            bool sent = false;
            Exception? sendErr = null;
            for (int a = 1; a <= WheelSendAttempts && !sent; a++)
            {
                try
                {
                    await _cdp!.CallAsync("Input.dispatchMouseEvent",
                        "{\"type\":\"mouseWheel\",\"x\":" + tx + ",\"y\":" + wy
                        + ",\"deltaX\":0,\"deltaY\":" + WheelStepPx + ",\"button\":\"none\",\"clickCount\":0}", 4000);
                    sent = true;
                }
                catch (Exception ex)
                {
                    sendErr = ex;
                    if (_cdp == null || !_cdp.Connected) break;                        // 连接真断了：同一条连接重试没有意义
                    if (a < WheelSendAttempts)
                        await Task.Delay(200 + Random.Shared.Next(150), _cts?.Token ?? CancellationToken.None);
                }
            }
            if (!sent)
            {
                bool dead = _cdp == null || !_cdp.Connected;
                return (false, "wheel-error:" + (sendErr?.GetType().Name ?? "Unknown") + (dead ? ":disconnected" : ""));
            }

            await Task.Delay(80 + Random.Shared.Next(70), _cts?.Token ?? CancellationToken.None);

            var (nNow, minAllNow, ok) = await BelowProbeAsync(ctx);
            if (!ok) { why = "verify-error"; break; }
            if (nNow == 0) return (true, "revealed");                                  // 下方已无可答题 → 目标已进视口
            if (minAllNow < minAllFirst - 1) { moved = true; minAllFirst = minAllNow; why = "partial"; continue; }
            // 🔴 2026-12-05：滚动被客户端接管成「翻页」时，minAll 不变、下方条数也不变，
            //   但页面内容确实换了 —— 旧判定在这里报 wheel-ineffective 并放行，等于把翻页当失败。
            //   补一路「页面签名变化」：变了就视为滚动生效（下一轮会在新页重新探测）。
            string sigNow = await PageSigAsync(_cdp!, ctx);
            if (sigNow.Length > 0 && sigFirst.Length > 0 && sigNow != sigFirst)
                return (true, "flipped");
            why = moved ? "partial" : "wheel-ineffective";                              // 这一步没动：动过算部分生效，否则滚轮无效
            break;
        }
        return (moved, why);
    }

    /// <summary>只读：返回「活动 slide 内、视口下方、含未选中选项」的题数，以及活动页内全部题的**最小 top**
    /// （后者随页面下滚单调下降，是"到底有没有滚动"的可靠判据）。异常/取不到一律 Ok=false。</summary>
    private async Task<(int Below, int MinAllTop, bool Ok)> BelowProbeAsync(long? ctx)
    {
        string js = @"
(() => {
  const M = 4;
  const vh = window.innerHeight || document.documentElement.clientHeight || 0;
  if (vh <= 0) return JSON.stringify({ ok: false });
  const inActiveSlide = el => { try { const s = el.closest ? el.closest('.swiper-slide') : null; return s ? s.classList.contains('swiper-slide-active') : true; } catch (e) { return true; } };
  // 与 RevealBelow 的探测口径完全一致（2026-12-06）：以**选项**为单位，不依赖 u3compo-qst 容器。
  const SEL = " + J(OptSel) + @";
  const isSel = el => { try { return el.classList.contains('u3-selected') || el.classList.contains('is-checked') || el.classList.contains('u3-right') || el.classList.contains('u3-wrong'); } catch (e) { return false; } };
  const frozen = el => { " + JsFrozenBody + @" };
  const scopes = [document.querySelector('.swiper-slide-active') || document.body];
  document.querySelectorAll('iframe,frame').forEach(f => { try { const d = f.contentDocument; if (d && d.body) scopes.push(d.querySelector('.swiper-slide-active') || d.body); } catch (e) {} });
  let n = 0, minAll = null;
  for (const sc of scopes) {
    sc.querySelectorAll(SEL).forEach(el => {
      try {
        if (!inActiveSlide(el)) return;
        const r = el.getBoundingClientRect();
        if (!(r.width > 1 && r.height > 1)) return;
        if (minAll === null || r.top < minAll) minAll = r.top;
        if (isSel(el) || frozen(el)) return;
        if (r.top < vh - M) return;
        n++;
      } catch (e) {}
    });
  }
  return JSON.stringify({ ok: true, n: n, minAll: minAll === null ? -99999 : Math.round(minAll) });
})()";
        try
        {
            string rj = await _cdp!.EvaluateStringAsync(js, 8000, ctx);
            using var d = JsonDocument.Parse(rj);
            var r = d.RootElement;
            if (!r.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) return (0, 0, false);
            int n = r.TryGetProperty("n", out var nv) ? nv.GetInt32() : 0;
            int ma = r.TryGetProperty("minAll", out var mv) ? mv.GetInt32() : -99999;
            return (n, ma, true);
        }
        catch { return (0, 0, false); }
    }

    /// <summary>推进：优先"下一题/下一页"，无则"提交"。翻页成功以 swiper index 前进或正文变化为准。
    /// 在工作帧找按钮，找不到时回退主帧（翻页按钮可能挂在主文档）；验证按工作帧正文变化。</summary>
    /// <summary>推进脚本（抽出为静态方法：探针可反射取到**同一份**脚本并在现场页面执行，
    /// 不再靠"读代码推断"）。</summary>
    private static string AdvanceScript(bool allowSubmit, bool allowNext, bool allowLineSubmit, bool noClick = false) => @"
((allowSubmit, allowNext, allowLineSubmit, noClick) => {
  // v1.5.x 呈现门控：翻页/提交按钮也须真实处于视口内才点击（避免对未呈现的隐藏按钮误操作）
  // 原 `vis` 只判垂直、且直接丢弃「在 DOM 里但滚动到了视口外」的按钮 —— 实测该页
  // 「下一页」按钮 top=905 可见，但某些版式里按钮会落在滚动区外，导致 TryAdvance 永远返回 acted=''
  // （就是卡死的直接原因）。现改为：先找「真实存在且未被禁用」的候选，
  // 可见的直接点；仅因滚动离屏的，先 scrollIntoView 呈现再点。
  const shown = el => { try { return el.offsetParent !== null || el.getClientRects().length > 0; } catch (e) { return false; } };
  const inView = el => { try { const r = el.getBoundingClientRect(); const vh = window.innerHeight || document.documentElement.clientHeight || 0; if (vh <= 0) return true; const M = 4; return !(r.bottom <= -M || r.top >= vh + M); } catch (e) { return false; } };
  const inActiveSlide = el => { try { if (!el || !el.closest) return true; const s = el.closest('.swiper-slide'); return s ? s.classList.contains('swiper-slide-active') : true; } catch (e) { return true; } };
  const normTxt = s => (s || '').replace(/\s+/g, ' ').trim();
  const btnSel = '.x-button, .u3-button, .btn, button, [role=button]';
  // 候选必须在活动 slide 内（常驻的翻页控件可能同时存在于每个 slide，点错页会跳到别人那页）
  // 翻页/提交按钮被客户端冻结（u3-disable 或 disabled 类，CSS pointer-events:none）时**不得点**——
  //   否则客户端弹「还没有播放这里的音频，暂时不能作答哟~」且不翻页，我们却以为推进成功（急着翻页的根因）。
  const ok = el => el && shown(el) && !el.disabled && inActiveSlide(el)
      && !el.classList.contains('u3-disable') && !el.classList.contains('disabled')
      // 🔴 客户端把翻页锁住时按钮带 `btn--locked`（现场 index-legacy 实证：
      //   class: k(['btn', { 'btn--locked': w(N) }])，N = showLineSubmit）。这种按钮**可点但不前进**，
      //   点了只 emit('navigationBlocked')。必须排除，否则每轮点一次「点了也不动」的下一页。
      && !el.classList.contains('btn--locked');
  let hit = null, kind = '';
  // 🔴 已经弹出「确认提交」就优先点它 —— 有未答题时点「提交」会弹二次确认，
  //   不确认就会永远停在弹窗上（既不下发提交，也不前进）。文案现场实证 = 「确认提交」。
  for (const el of document.querySelectorAll(btnSel)) {
    if (!ok(el)) continue;
    if (normTxt(el.textContent) === '确认提交') { hit = el; kind = 'submit-confirm'; break; }
  }
  // u3 诊断测试组件 class 直定位（无文本）
  // **是否允许点「下一页」由调用方按客户端条件决定**（正式模式 ¬isPractise ∧ ¬M 时客户端不推进流程，
  //   点了只是 swiper 滑动 + 弹「暂时不能作答」→ 会造成「一直翻页」，故此时整段跳过 next 分支）。
  const ub = allowNext ? document.querySelector('.u3-pagination-button-next') : null;
  if (ok(ub)) { hit = ub; kind = 'next'; }
  if (!hit && allowNext) {
    for (const want of ['下一题', '下一页']) {
      for (const el of document.querySelectorAll(btnSel)) {
        if (!ok(el)) continue;
        if (normTxt(el.textContent) === want) { hit = el; kind = 'next'; break; }
      }
      if (hit) break;
    }
  }
  if (!hit && allowSubmit) {
    // 🔴 现场实证的最终提交按钮是 .submit_btn（下划线）+ 文案「 提交 」；
    //   旧代码只认 .submit-btn（连字符）→ 永远找不到，最后一页只能干等。
    let sb = document.querySelector('.submit-btn, .submit_btn');
    if (!ok(sb)) sb = null;
    if (!sb) {
      for (const el of document.querySelectorAll(btnSel)) {
        if (ok(el) && normTxt(el.textContent) === '提交') { sb = el; break; }
      }
    }
    if (ok(sb)) { hit = sb; kind = 'submit'; }
  }
  if (!hit && allowSubmit) {
    for (const el of document.querySelectorAll(btnSel)) {
      if (!ok(el)) continue;
      if (/^提交(答卷|答案)?$/.test(normTxt(el.textContent))) { hit = el; kind = 'submit'; break; }
    }
  }
  // 🔴 下一页被客户端锁住（btn--locked）时，真正的下一步是「提交本题」。
  //   现场源码实证（通用作答页 index-legacy）：
  //     re = () => { N.value ? emit('navigationBlocked') : W+1 !== U && setActiveIndex(W+1) }   // N = showLineSubmit
  //     N 为真时渲染 <button class=line_submit_btn>提交本题</button>（disabled / 「提交中」时不可点）
  //   所以锁定时不要点 next，点 line_submit_btn；它不可用时就不点，等客户端放行。
  if (!hit && allowLineSubmit && allowNext) {
    const ls = document.querySelector('.line_submit_btn');
    if (ok(ls) && !/提交中/.test(normTxt(ls.textContent))) { hit = ls; kind = 'line-submit'; }
  }
  if (!hit) {
    // 如实回报「被客户端锁住」，C# 侧据此打日志（不再盲点）
    let nb = document.querySelector('.u3-pagination-button-next');
    if (!nb) {
      for (const el of document.querySelectorAll(btnSel)) {
        if (normTxt(el.textContent) === '下一页') { nb = el; break; }
      }
    }
    const locked = !!(nb && nb.classList.contains('btn--locked'));
    return JSON.stringify({ acted: '', locked: locked });
  }
  // 仅因滚动离屏 → 先滚进来再点（Presentation 门控：避免对未呈现按钮操作）
  if (!inView(hit)) {
    try { hit.scrollIntoView({ block: 'center', behavior: 'instant' }); } catch (e) {}
    if (!inView(hit)) {
      // 把按钮在**视口内**的落点交给 C#，由 C# 派发「受信任滚轮」把它滚进来后重跑本脚本。
      // 旧实现此处直接 return acted=''（=放弃），而 注释已记录：按钮落在滚动区外时
      // TryAdvance 永远返回 acted='' —— 正是翻页卡死的直接原因。
      // 注意：不能在 JS 里自己造 wheel 事件 —— 合成事件 isTrusted=false，天学网这类
      // 「纵向滚动由 JS 接管」的页面不认。
      const rb = hit.getBoundingClientRect();
      const vwc = window.innerWidth || document.documentElement.clientWidth || 0;
      const vhc = window.innerHeight || document.documentElement.clientHeight || 0;
      const bx = Math.round(Math.min(vwc - 6, Math.max(6, rb.left + rb.width / 2)));
      const by = Math.round(Math.min(vhc - 6, Math.max(6, vhc * 0.6)));
      return JSON.stringify({ acted: '', offscreen: true, x: bx, y: by });
    }
  }
  // 🔴 2026-12-05 修复「翻页实现并未做到」：
  //   旧实现无论拟人开关都直接 hit.click()（JS 合成点击，isTrusted=false）——
  //   天学网这类前端对合成点击的信任度低于真实鼠标，表现为「日志说已翻页、实际没翻」。
  //   现在：noClick=true 时**只回报坐标**，由 C# 用 CDP 真实鼠标点击（与选项点击同源）；
  //   JS 点击仅作为真实点击失败后的兜底。
  if (noClick) {
    const rb = hit.getBoundingClientRect();
    const vwc = window.innerWidth || document.documentElement.clientWidth || 0;
    const vhc = window.innerHeight || document.documentElement.clientHeight || 0;
    const bx = Math.round(Math.min(vwc - 6, Math.max(6, rb.left + rb.width / 2)));
    const by = Math.round(Math.min(vhc - 6, Math.max(6, rb.top + rb.height / 2)));
    return JSON.stringify({ acted: kind, x: bx, y: by, defer: true });
  }
  hit.click();
  return JSON.stringify({ acted: kind });
})(" + (allowSubmit ? "true" : "false") + ", " + (allowNext ? "true" : "false") + ", " + (allowLineSubmit ? "true" : "false") + ", " + (noClick ? "true" : "false") + ")";

    private async Task<(bool Advanced, string Acted)> TryAdvanceAsync(CdpClient cdp, DomSnapshot snap, bool allowNext, bool allowSubmit, bool allowLineSubmit)
    {
        string before = snap.FullText.Length > 500 ? snap.FullText[..500] : snap.FullText;
        // 拟人开启：先「只定位不点击」拿到按钮坐标，用真实鼠标点；失败再回退 JS 点击。
        bool realClick = Human.Enabled;
        string script = AdvanceScript(allowSubmit, allowNext, allowLineSubmit, noClick: realClick);
        long workCtx = _work?.Ctx ?? -1;
        string json = "";
        try { json = await cdp.EvaluateStringAsync(script, 8000, workCtx > 0 ? workCtx : null); }
        catch { }
        string acted = "";
        bool offscreen = false;
        bool locked = false;
        bool defer = false;
        int fox = 0, foy = 0;
        try
        {
            using var d = JsonDocument.Parse(json);
            var r = d.RootElement;
            acted = r.TryGetProperty("acted", out var a) ? a.GetString() ?? "" : "";
            offscreen = r.TryGetProperty("offscreen", out var o) && o.ValueKind == JsonValueKind.True;
            locked = r.TryGetProperty("locked", out var lk) && lk.ValueKind == JsonValueKind.True;
            defer = r.TryGetProperty("defer", out var df) && df.ValueKind == JsonValueKind.True;
            fox = r.TryGetProperty("x", out var ox) ? ox.GetInt32() : 0;
            foy = r.TryGetProperty("y", out var oy) ? oy.GetInt32() : 0;
        }
        catch { }
        // 按钮「存在但被滚动推到视口外」→ 旧实现直接放弃（acted=''），对外表现为
        //         「本页无未答内容，也未见可用的“下一页/提交”按钮」并就此卡住。
        //         现改为：用受信任滚轮把它滚进视口，再**重跑同一脚本**（脚本自己会判 inView 通过后 click）。
        if (acted.Length == 0 && offscreen && fox > 0 && foy > 0)
        {
            // 拟人：先把鼠标移到按钮所在落点，再滚（避免「指针不在那却滚那里」）
            if (Human.Enabled)
            {
                try { await Human.HoverAsync(cdp, fox, foy, _cts?.Token ?? CancellationToken.None); }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
            for (int step = 1; step <= 4 && acted.Length == 0; step++)
            {
                // 单步内重试（偶发丢 ack）；旧写法 `catch { break; }` 一次超时就放弃整条路径且**不留痕**。
                bool sent = false;
                Exception? sErr = null;
                for (int a = 1; a <= 2 && !sent; a++)
                {
                    try
                    {
                        await cdp.CallAsync("Input.dispatchMouseEvent",
                            "{\"type\":\"mouseWheel\",\"x\":" + fox + ",\"y\":" + foy
                            + ",\"deltaX\":0,\"deltaY\":" + WheelStepPx + ",\"button\":\"none\",\"clickCount\":0}", 4000);
                        sent = true;
                    }
                    catch (Exception ex)
                    {
                        sErr = ex;
                        if (!cdp.Connected) break;                                    // 连接已断：不再空耗
                        if (a < 2) await Task.Delay(200 + Random.Shared.Next(150), _cts?.Token ?? CancellationToken.None);
                    }
                }
                if (!sent)
                {
                    Emit($"“下一页/提交”按钮在视口外但滚轮派发失败（{sErr?.GetType().Name ?? "Unknown"}）—— 本轮放弃滚入");
                    break;
                }
                await Task.Delay(90 + Random.Shared.Next(60), _cts?.Token ?? CancellationToken.None);
                try
                {
                    json = await cdp.EvaluateStringAsync(script, 8000, workCtx > 0 ? workCtx : null);
                    using var d3 = JsonDocument.Parse(json);
                    acted = d3.RootElement.TryGetProperty("acted", out var a3) ? a3.GetString() ?? "" : "";
                }
                catch { }
                if (acted.Length > 0)
                    Emit($"“下一页/提交”按钮原在视口外 —— 已用滚轮滚入后点击（第 {step} 步）");
            }
        }
        if (acted.Length == 0 && workCtx > 0)
        {
            // 工作帧无按钮 → 回退主帧（第一帧）再试一次
            try
            {
                var frames = await EnsureFramesAsync(cdp);
                if (frames.Count > 0 && frames[0].Ctx != workCtx)
                {
                    json = await cdp.EvaluateStringAsync(script, 8000, frames[0].Ctx);
                    using var d2 = JsonDocument.Parse(json);
                    acted = d2.RootElement.TryGetProperty("acted", out var a2) ? a2.GetString() ?? "" : "";
                }
            }
            catch { }
        }
        if (acted.Length == 0)
        {
            // 🔴 把「客户端锁了下一页」如实说出来 —— 这不是“没按钮”，而是本段还没提交。
            if (locked && Round % 5 == 1)
                Emit($"第 {Round} 轮: 客户端锁定了「下一页」（btn--locked / showLineSubmit）—— 本段需先「提交本题」；"
                     + "提交按钮当前不可用则等客户端放行");
            return (false, "");
        }

        // 🔴 2026-12-05：拟人模式下脚本只回报坐标（defer）→ 这里用**真实鼠标**点它。
        //   点完不等它在 JS 里 click —— 由下面的「页面变化」判定确认是否真的翻页；
        //   若真实点击后页面无变化，下一轮会重试（JS 点击兜底在下面 executed 分支）。
        bool realClickDone = false;
        if (defer && fox > 0 && foy > 0 && Human.Enabled)
        {
            try
            {
                realClickDone = await Human.ClickAsync(cdp, fox, foy, _cts?.Token ?? CancellationToken.None);
                if (realClickDone)
                {
                    try { await Human.RetreatAsync(cdp, _lastVw, _lastVh, _cts?.Token ?? CancellationToken.None); }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
            if (!realClickDone)
                Emit($"“{(acted == "next" ? "下一页" : acted == "submit" ? "提交" : "按钮")}”真实点击派发失败 → 回退 JS 点击");
            else
                Emit($"第 {Round} 轮: 已用真实鼠标点击“{(acted == "next" ? "下一页" : acted == "submit" ? "提交" : acted == "line-submit" ? "提交本题" : "按钮")}”");
        }
        // 真实点击未派发成功 → 用同一脚本的「会点击」版本兜底
        if (realClick && !realClickDone)
        {
            try
            {
                json = await cdp.EvaluateStringAsync(
                    AdvanceScript(allowSubmit, allowNext, allowLineSubmit, noClick: false),
                    8000, workCtx > 0 ? workCtx : null);
                using var df2 = JsonDocument.Parse(json);
                var a2 = df2.RootElement.TryGetProperty("acted", out var a2e) ? a2e.GetString() ?? "" : "";
                if (a2.Length > 0) acted = a2;
            }
            catch { }
        }

        // 等待页面变化（swiper index 前进、活动页指纹变化、或工作帧正文变化）
        // 新增 PageSig 判定 —— 很多 flipbook 没有 Swiper 实例（索引恒为 -1），
        // 只靠索引+文本前 500 字判定会漏掉「题干相同但换页了」的情况，导致误判“无变化”。
        // 判定顺序：索引前进 → 指纹变化 → 正文变化。
        for (int k = 0; k < 8; k++)
        {
            await Task.Delay(250);
            try
            {
                string j2 = await cdp.EvaluateStringAsync(ProbeScript(), 8000, workCtx > 0 ? workCtx : null);
                var s2 = ParseSnapshot(j2);
                if (s2 == null) continue;
                if (s2.SwiperIndex >= 0 && snap.SwiperIndex >= 0 && s2.SwiperIndex != snap.SwiperIndex)
                {
                    Emit($"{(acted == "next" ? "已翻页" : "已提交")}（swiper 第 {s2.SwiperIndex + 1} 页）");
                    return (true, acted);
                }
                if (s2.PageSig.Length > 0 && snap.PageSig.Length > 0 && s2.PageSig != snap.PageSig)
                {
                    Emit(acted == "next" ? "已翻页（页面内容已变化）" : "已点击提交（页面内容已变化）");
                    return (true, acted);
                }
                string now = s2.FullText.Length > 500 ? s2.FullText[..500] : s2.FullText;
                if (now != before)
                {
                    Emit(acted == "next" ? "已翻页（页面内容已变化）" : "已点击提交（页面内容已变化）");
                    return (true, acted);
                }
            }
            catch { return (false, acted); }
        }
        Emit($"点击“{(acted == "next" ? "下一页" : acted == "line-submit" ? "提交本题" : "提交")}”后页面无变化（可能已是最后一页）");
        return (false, acted);
    }

    // ---------------- 终止判定 / 工具 ----------------

    /// <summary>开考倒计时 / 考试已结束等「等待态」文本签名。
    /// 出处（exam-zdcs.js 实证）：c.beginTime - Q &gt; 0 显示倒计时；Q &gt;= c.endTime 置 E=已结束；
    /// 且比对的是**服务器时间**（改本机时间无效）。命中即应停止作答与推进，只等待。</summary>
    private static bool IsWaitState(string fullText, out string matched)
    {
        matched = "";
        if (string.IsNullOrEmpty(fullText)) return false;
        var m = Regex.Match(fullText,
            @"(距离开始|距离考试|未开始|尚未开始|考试已结束|已结束|已截止|等待开始|开始时间[:：])",
            RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        matched = m.Value;
        return true;
    }

    /// <summary>成绩/得分页签名（与 OCR 引擎 AutoEngine.IsEndPage 同一词表）。</summary>
    private static bool IsEndPage(string fullText, out string matched)
    {
        matched = "";
        if (string.IsNullOrEmpty(fullText)) return false;
        var m = Regex.Match(fullText,
            @"(得分|成绩|正确率)\s*[:：]?\s*[0-9０-９]" +
            @"|(提交成功|练习完成|试卷完成|作答完成|已交卷|本卷完成|重新测试|查看回顾|finished|submitted|completed)" +
            @"|(失分分析|考点分析|词汇分析|语音分析|同类题练习|已生成个性化|快去完成吧|生成.{0,8}练习|本次.{0,4}[0-9１-９]+\s*错)",
            RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        matched = m.Value;
        return true;
    }

    static string Trunc(string s, int n) => string.IsNullOrEmpty(s) ? "" : s.Length <= n ? s : s[..n] + "…";
    static string Matcher_Priv_Norm(string s) =>
        Regex.Replace(Regex.Replace((s ?? "").ToLowerInvariant(), "[^a-z0-9\u4e00-\u9fff ]", " "), @"\s+", " ").Trim();
}
