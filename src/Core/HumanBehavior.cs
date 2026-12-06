using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace TxwExtract.Core;

/// <summary>
/// 拟人化行为原语：思考延迟、鼠标轨迹、真实点击、分段滚轮、回看与改选项决策。
///
/// 设计口径（与项目既有约定一致）：
///  · **不改变「答不答」的判据** —— 能否作答仍只看客户端 u3-disable，答没答仍只看 u3-selected/is-checked。
///    本类只负责「怎么点」，不参与「点不点」的决定。
///  · 所有动作都走 CDP <c>Input.dispatchMouseEvent</c>，浏览器视角 <c>isTrusted=true</c>，
///    与真实鼠标同源；JS <c>el.click()</c> 只作为坐标不可用时的回退（它 isTrusted=false）。
///  · 坐标一律是**主 frame 视口 CSS 像素**。iframe 内的元素由调用方回退到 JS 点击
///    （跨域 iframe 的坐标换算需要 DOM.getFrameOwner，代价高且收益低）。
///
/// 强度档位（0 关 / 1 轻 / 2 常规 / 3 高）：
///  · 0：不加任何延迟、不发鼠标移动，调用方应直接走旧 JS 点击路径；
///  · 1：短停顿、短轨迹，适合赶时间；
///  · 2：默认，接近普通学生答题节奏；
///  · 3：慢、停顿长、偶尔长时间犹豫，适合高风险场景。
/// </summary>
public sealed class HumanBehavior
{
    private readonly Random _rng = new();
    private readonly object _lock = new();
    private readonly Queue<double> _intervals = new();   // 相邻两次点击的间隔（ms），供节奏审计
    // 🔴 用单调时钟而不是 DateTime.UtcNow：间隔会被 EnvAudit.CheckCadence 拿去算均值/标准差，
    //    一旦系统时间被 NTP 回拨或手动改过，UtcNow 会产出负数或离谱的间隔，直接污染审计结论。
    private long _lastClickTick;
    private bool _hasClick;

    /// <summary>0 关 / 1 轻 / 2 常规 / 3 高。</summary>
    public int Level { get; private set; } = 2;
    /// <summary>是否允许「先点一个再改回正确答案」的改选项模拟（仅高置信题）。</summary>
    public bool AllowRevise { get; private set; } = true;
    /// <summary>是否允许答完一页后小幅回看（上滚再回到原位）。</summary>
    public bool AllowReview { get; private set; } = true;

    /// <summary>当前鼠标位置（主 frame 视口 CSS 像素）。-1 表示尚未定位。</summary>
    private double _mx = -1, _my = -1;

    public bool Enabled => Level > 0;

    public IReadOnlyList<double> Intervals
    {
        get { lock (_lock) return _intervals.ToArray(); }
    }

    public void Configure(int level, bool revise, bool review)
    {
        Level = Math.Clamp(level, 0, 3);
        AllowRevise = revise;
        AllowReview = review;
        if (Level == 0) { _mx = _my = -1; }
    }

    /// <summary>
    /// 会话边界调用：清空节奏历史与鼠标位置。
    /// 不清的话，第二次「开始」算出的第一个间隔是从**上一次会话最后一次点击**量到现在的
    /// （可能是几分钟甚至几小时），这个离群值会把 EnvAudit 的均值/标准差带偏。
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            _intervals.Clear();
            _lastClickTick = 0;
            _hasClick = false;
        }
        _mx = _my = -1;
    }

    // ---------------- 节奏 ----------------

    /// <summary>进入一页后、开始作答前的「读题」停顿。每页只调用一次。</summary>
    public Task ReadPauseAsync(CancellationToken ct)
    {
        if (!Enabled) return Task.CompletedTask;
        int ms = Level switch
        {
            1 => LognormalMs(300, 0.35, 150, 900),
            2 => LognormalMs(900, 0.45, 400, 3000),
            _ => LognormalMs(1700, 0.55, 700, 6000),
        };
        // 常规/高强度下偶发「这题有点难」的长停顿
        if (Level >= 2 && _rng.NextDouble() < (Level == 2 ? 0.07 : 0.12))
            ms += Level == 2 ? Rand(900, 2200) : Rand(1600, 3800);
        return Task.Delay(ms, ct);
    }

    /// <summary>
    /// 两道题之间的停顿。
    /// 🔴 用对数正态而不是均匀分布：真实答题耗时是重尾的（多数几秒、偶尔十几秒），
    ///    多个均匀分布相加会把尾巴削平，变异系数上不去 —— 这正是「脚本感」的主要来源。
    ///    各档中位数与旧版均值基本持平（平均速度不变），只改形状。
    /// </summary>
    public Task BetweenQuestionsAsync(CancellationToken ct)
    {
        if (!Enabled) return Task.CompletedTask;
        int ms = Level switch
        {
            1 => LognormalMs(260, 0.35, 110, 900),
            2 => LognormalMs(780, 0.50, 240, 4200),
            _ => LognormalMs(1400, 0.62, 400, 9000),
        };
        if (Level >= 2 && _rng.NextDouble() < 0.04)
            ms += Rand(1200, 3200);   // 走神/回看
        return Task.Delay(ms, ct);
    }

    // ---------------- 决策 ----------------

    /// <summary>本次是否模拟「改选项」（先点一个干扰项，再改回正确答案）。</summary>
    public bool WantRevise()
    {
        if (!Enabled || !AllowRevise) return false;
        double p = Level switch { 1 => 0.01, 2 => 0.03, _ => 0.05 };
        return _rng.NextDouble() < p;
    }

    /// <summary>本次是否模拟「回看」（上滚一点再回到原位）。</summary>
    public bool WantReview()
    {
        if (!Enabled || !AllowReview) return false;
        double p = Level switch { 1 => 0.03, 2 => 0.07, _ => 0.12 };
        return _rng.NextDouble() < p;
    }

    // ---------------- 鼠标 ----------------

    /// <summary>
    /// 真实点击：鼠标沿贝塞尔轨迹移到 (x,y)，**几乎不停留**就按下/释放。
    /// 2026-12-05 用户口径：真人不会把鼠标悬在选项上那么久 —— 基本是「点完就走」，
    /// 所以瞄准停顿压到 25–70ms（原来 90–260ms 明显偏长），按下/释放也更短。
    /// 返回 false 表示 CDP 派发失败（调用方应回退到 JS 点击）。
    /// </summary>
    public async Task<bool> ClickAsync(CdpClient cdp, double x, double y, CancellationToken ct)
    {
        if (!Enabled) return false;
        try
        {
            // 人手不会每次都打正中心：±1.5px 抖动（元素通常 ≥20px，安全；过大反而会点到边缘外）
            double jx = x + (_rng.NextDouble() - 0.5) * 3;
            double jy = y + (_rng.NextDouble() - 0.5) * 3;
            await MoveToAsync(cdp, jx, jy, ct);
            // 瞄准停顿：很短（真人移到位就按，不会在选项上"研究"）
            await Task.Delay(Level switch { 1 => Rand(15, 40), 2 => Rand(25, 70), _ => Rand(35, 95) }, ct);

            await SendAsync(cdp, "mousePressed", jx, jy, "left", 1, ct);
            await Task.Delay(Level switch { 1 => Rand(35, 70), 2 => Rand(45, 95), _ => Rand(55, 120) }, ct);
            await SendAsync(cdp, "mouseReleased", jx, jy, "left", 0, ct);

            _mx = jx; _my = jy;
            RecordClick();
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    /// <summary>
    /// 点击后的「手离开」：真人点完不会把鼠标停在选项上 —— 常见两种：
    ///   ① 甩到右半屏空白处随机位置（多数）；② 原地不动（下一题再移过去）。
    /// 由调用方在点击成功后调用。vw/vh 是主 frame 视口 CSS 像素。
    /// 注意：只移动、不点击，绝不改变「答没答」的判据。
    /// </summary>
    public async Task RetreatAsync(CdpClient cdp, double vw, double vh, CancellationToken ct)
    {
        if (!Enabled || vw <= 0 || vh <= 0) return;
        try
        {
            // 约 70% 甩到右半屏（真人鼠标常停在屏幕右侧/滚动条附近），30% 原地不动
            if (_rng.NextDouble() < 0.7)
            {
                double tx = vw * (0.58 + _rng.NextDouble() * 0.32);   // 右半屏 58%~90%
                double ty = vh * (0.12 + _rng.NextDouble() * 0.66);   // 上下都行
                await MoveToAsync(cdp, tx, ty, ct);
            }
            // 原地不动分支：什么都不做（鼠标就停在刚才点的位置附近）
        }
        catch (OperationCanceledException) { throw; }
        catch { }
    }

    /// <summary>
    /// 本次是否模拟「悬停在选项上犹豫」。2026-12-06 用户口径：「纠结概率还是太高了吧…谁纠结这么频繁」。
    /// 根因不只是概率值，而是**判定频率**：一轮最多 5 题、每题每轮都判一次，1 秒一轮；
    /// 若某题点不中会连续几十轮重复判定 → 累积频率被放大一个量级。
    /// 现改为：① 概率再降到 0.05%–0.2%；② **每题最多判定一次**（见 DomEngine 的 _hoveredKeys），
    /// 同一题反复重试不再重复掷骰子。
    /// </summary>
    public bool WantHover()
    {
        if (!Enabled) return false;
        double p = Level switch { 1 => 0.0005, 2 => 0.001, _ => 0.002 };
        return _rng.NextDouble() < p;
    }

    /// <summary>
    /// 「有位移的纠结」：真人真犹豫时鼠标不会定在一个点上，而是在两个选项之间来回微移
    /// （移过去 → 移开几像素 → 再移回）。用户要求：要悬停就必须有这种位移纠结。
    /// 只移动、不点击。
    /// </summary>
    public async Task HesitateAsync(CdpClient cdp, double x, double y, CancellationToken ct)
    {
        if (!Enabled) return;
        try
        {
            await MoveToAsync(cdp, x, y, ct);
            await Task.Delay(Rand(90, 240), ct);
            // 移开一点（法向偏移 8~26px），再移回
            double ox = x + (_rng.NextDouble() - 0.5) * 40;
            double oy = y + (_rng.NextDouble() - 0.5) * 26;
            await MoveToAsync(cdp, ox, oy, ct);
            await Task.Delay(Rand(70, 200), ct);
            await MoveToAsync(cdp, x, y, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch { }
    }

    /// <summary>只移动不点击（用于「犹豫」：移到另一个选项上看看，再移回来）。</summary>
    public async Task<bool> HoverAsync(CdpClient cdp, double x, double y, CancellationToken ct)
    {
        if (!Enabled) return false;
        try { await MoveToAsync(cdp, x, y, ct); return true; }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    /// <summary>沿三次贝塞尔曲线移动鼠标；分段数/时长/抖动都随机。</summary>
    public async Task MoveToAsync(CdpClient cdp, double x, double y, CancellationToken ct)
    {
        if (!Enabled) return;
        if (_mx < 0 || _my < 0)
        {
            // 首次移动：从一个「像人手自然停放」的位置出发（视口右下偏中）
            _mx = x + Rand(-260, 260);
            _my = y + Rand(100, 260);
            _mx = Math.Max(4, _mx); _my = Math.Max(4, _my);
        }

        double x0 = _mx, y0 = _my;
        double dx = x - x0, dy = y - y0;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < 2) { _mx = x; _my = y; return; }

        int steps = Math.Clamp((int)(dist / Rand(18, 34)), 6, 28);
        // 🔴 时长随距离增长（Fitts 定律）：旧写法无论移 30px 还是 900px 都用同一档时长，
        //    短距离显得迟钝、长距离像瞬移。
        double durMs = (Level switch { 1 => Rand(90, 160), 2 => Rand(140, 240), _ => Rand(220, 360) })
                     + dist * (Level switch { 1 => 0.55, 2 => 0.85, _ => 1.25 });
        // 控制点：沿法线方向偏移，制造轻微弧线（人手不是直线）
        double nx = -dy / dist, ny = dx / dist;
        double bow = Math.Min(dist * 0.18, Rand(12, 70)) * (_rng.NextDouble() < 0.5 ? -1 : 1);
        double c1x = x0 + dx * 0.33 + nx * bow, c1y = y0 + dy * 0.33 + ny * bow;
        double c2x = x0 + dx * 0.66 + nx * bow * 0.6, c2y = y0 + dy * 0.66 + ny * bow * 0.6;

        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            double e = t * t * (3 - 2 * t);        // ease-in-out
            double mt = 1 - e;
            double px = mt * mt * mt * x0 + 3 * mt * mt * e * c1x + 3 * mt * e * e * c2x + e * e * e * x;
            double py = mt * mt * mt * y0 + 3 * mt * mt * e * c1y + 3 * mt * e * e * c2y + e * e * e * y;
            // 每步 0.5px 级微抖动：真实手不可能完全平滑
            px += (_rng.NextDouble() - 0.5) * 1.2;
            py += (_rng.NextDouble() - 0.5) * 1.2;
            await SendAsync(cdp, "mouseMoved", px, py, "none", 0, ct);
            await Task.Delay(Math.Max(3, (int)(durMs / steps) + Rand(-2, 5)), ct);
        }
        _mx = x; _my = y;
    }

    /// <summary>分段滚轮：把一次大滚动拆成几小段，带加减速与随机间隔。
    /// 🔴 分段后**总位移严格等于 totalDeltaY**（按权重归一化 + 末段补差）——
    ///    旧写法每段乘了 0.35~1.1 的衰减系数，6 段 340 实际只滚 ~1450px，永远到不了底。</summary>
    public async Task WheelAsync(CdpClient cdp, double x, double y, int totalDeltaY, CancellationToken ct)
    {
        if (!Enabled || totalDeltaY == 0) return;
        int parts = Math.Clamp(Math.Abs(totalDeltaY) / Rand(45, 85), 2, 6);
        var weights = new double[parts];
        double sum = 0;
        for (int i = 0; i < parts; i++)
        {
            double t = (i + 1) / (double)parts;
            double w = 0.35 + 0.9 * Math.Sin(Math.PI * t);   // 起步慢、中间快、收尾慢
            weights[i] = w; sum += w;
        }
        int sentTotal = 0;
        for (int i = 0; i < parts; i++)
        {
            int d = i == parts - 1
                ? totalDeltaY - sentTotal
                : (int)Math.Round(totalDeltaY * weights[i] / sum);
            sentTotal += d;
            if (d == 0) continue;
            try
            {
                await cdp.CallAsync("Input.dispatchMouseEvent",
                    "{\"type\":\"mouseWheel\",\"x\":" + F(x) + ",\"y\":" + F(y)
                    + ",\"deltaX\":0,\"deltaY\":" + d + ",\"button\":\"none\",\"clickCount\":0}", 4000);
            }
            catch (OperationCanceledException) { throw; }
            catch { return; }
            await Task.Delay(Rand(28, 85), ct);
        }
        // 2026-12-05 用户口径：下拉幅度不能固定，要带「一定波动和回拉」。
        // 滚完总位移后再回拉一点（20~70px，约 8%），像人滚过头往回找。
        if (Math.Abs(totalDeltaY) >= 160 && _rng.NextDouble() < 0.75)
        {
            int back = (int)(Math.Abs(totalDeltaY) * (0.05 + _rng.NextDouble() * 0.05)) * Math.Sign(totalDeltaY) * -1;
            if (back != 0)
            {
                try
                {
                    await Task.Delay(Rand(120, 320), ct);
                    await cdp.CallAsync("Input.dispatchMouseEvent",
                        "{\"type\":\"mouseWheel\",\"x\":" + F(x) + ",\"y\":" + F(y)
                        + ",\"deltaX\":0,\"deltaY\":" + back + ",\"button\":\"none\",\"clickCount\":0}", 4000);
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
        }
    }

    /// <summary>
    /// 回看：向上滚一点、停一下（像在回忆上一题），再滚回原位。
    /// 调用方应在解析点击坐标**之前**调用，避免坐标失效。
    /// </summary>
    public async Task ReviewAsync(CdpClient cdp, double x, double y, CancellationToken ct)
    {
        if (!Enabled) return;
        int up = Rand(90, 220);
        await WheelAsync(cdp, x, y, -up, ct);
        await Task.Delay(Rand(320, 900), ct);
        await WheelAsync(cdp, x, y, up, ct);
        await Task.Delay(Rand(220, 620), ct);
    }

    // ---------------- 键盘 ----------------

    /// <summary>
    /// 逐字键入：每个字符发 keyDown(text)+keyUp，页面的 input/keydown/keyup 都会真实触发。
    /// 旧实现用原生 setter 一次性赋值，**没有任何键盘事件** —— 页面一比对就能看出不是人打的。
    /// 低概率模拟打错再退格（仅字母数字），并偶发中途停顿。
    /// </summary>
    public async Task TypeAsync(CdpClient cdp, string text, CancellationToken ct)
    {
        if (!Enabled || string.IsNullOrEmpty(text)) return;
        foreach (char ch in text)
        {
            ct.ThrowIfCancellationRequested();
            // ⚠️ 不做「打错再退格」：退格若未生效会把答案污染成错误值，正确性优先于花活。
            await KeyStrokeAsync(cdp, ch.ToString(), ct);
            await Task.Delay(Rand(45, 145), ct);
            if (_rng.NextDouble() < 0.06) await Task.Delay(Rand(260, 720), ct);   // 边打边想
        }
    }

    /// <summary>
    /// 一次完整按键：rawKeyDown（不带 text，只负责触发 keydown）→ char（真正插入文本）→ keyUp。
    /// 实测（headless Edge 9333，2026-12-02）：只发 keyDown(text) 页面 keydown=0、value 为空；
    /// 只发 char 能插字但 keydown=0；三者组合才同时得到 keydown 与输入。
    /// </summary>
    private async Task KeyStrokeAsync(CdpClient cdp, string s, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(s)) return;   // 直接调用时别让 s[0] 抛 IndexOutOfRange
        char ch = s[0];
        var (code, vk) = KeyMeta(ch);
        await KeyAsync(cdp, "rawKeyDown", s, ct, key: s, code: code.Length > 0 ? code : null, vk: vk > 0 ? vk : null);
        await KeyAsync(cdp, "char", s, ct);
        await KeyAsync(cdp, "keyUp", s, ct, key: s, code: code.Length > 0 ? code : null, vk: vk > 0 ? vk : null);
    }

    private static (string Code, int Vk) KeyMeta(char c)
    {
        if (c >= 'a' && c <= 'z') return ("Key" + char.ToUpperInvariant(c), 65 + (c - 'a'));
        if (c >= 'A' && c <= 'Z') return ("Key" + c, 65 + (c - 'A'));
        if (c >= '0' && c <= '9') return ("Digit" + c, 48 + (c - '0'));
        if (c == ' ') return ("Space", 32);
        // 中文/标点：没有可靠的 windowsVirtualKeyCode，交给 char 插入（keydown 仍会触发）
        return ("", 0);
    }

    private async Task KeyAsync(CdpClient cdp, string type, string text, CancellationToken ct,
        string? key = null, string? code = null, int? vk = null)
    {
        ct.ThrowIfCancellationRequested();
        var sb = new StringBuilder(160);
        sb.Append("{\"type\":\"").Append(type).Append("\",\"key\":\"").Append(Esc(key ?? text)).Append('"');
        // 只有 char（以及显式 keyDown）带 text；rawKeyDown 带 text 会绕过 keydown 语义
        if (type is "char" or "keyDown")
            sb.Append(",\"text\":\"").Append(Esc(text)).Append("\",\"unmodifiedText\":\"").Append(Esc(text)).Append('"');
        if (code != null) sb.Append(",\"code\":\"").Append(code).Append('"');
        if (vk.HasValue) sb.Append(",\"windowsVirtualKeyCode\":").Append(vk.Value)
                            .Append(",\"nativeVirtualKeyCode\":").Append(vk.Value);
        sb.Append('}');
        await cdp.CallAsync("Input.dispatchKeyEvent", sb.ToString(), 4000);
    }

    // ---------------- 内部 ----------------

    private async Task SendAsync(CdpClient cdp, string type, double x, double y, string button, int buttons, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string p = "{\"type\":\"" + type + "\",\"x\":" + F(x) + ",\"y\":" + F(y)
                   + ",\"button\":\"" + button + "\",\"buttons\":" + buttons
                   + (type == "mouseMoved" ? "" : ",\"clickCount\":1") + "}";
        await cdp.CallAsync("Input.dispatchMouseEvent", p, 4000);
    }

    private void RecordClick()
    {
        lock (_lock)
        {
            long now = Stopwatch.GetTimestamp();
            if (_hasClick)
            {
                double ms = (now - _lastClickTick) * 1000.0 / Stopwatch.Frequency;
                _intervals.Enqueue(ms);
                while (_intervals.Count > 60) _intervals.Dequeue();
            }
            _lastClickTick = now;
            _hasClick = true;
        }
    }

    private int Rand(int a, int b) => a >= b ? a : _rng.Next(a, b + 1);

    /// <summary>
    /// 对数正态取样：medianMs 是中位数，sigma 是对数尺度（sigma 越大尾巴越重）。
    /// 变异系数 = sqrt(exp(sigma²) - 1)：0.35→0.36，0.50→0.53，0.62→0.69。
    /// </summary>
    private double LogNormal(double medianMs, double sigma)
    {
        // Box-Muller；1 - NextDouble() 保证 u1 ∈ (0,1]，不会取到 log(0)
        double u1 = 1.0 - _rng.NextDouble();
        double u2 = _rng.NextDouble();
        double z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        return medianMs * Math.Exp(sigma * z);
    }

    private int LognormalMs(double medianMs, double sigma, int lo, int hi)
        => Math.Clamp((int)Math.Round(LogNormal(medianMs, sigma)), lo, hi);
    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>JSON 字符串转义（只用于 CDP 参数里的文本；不含控制字符以外的特殊处理）。</summary>
    private static string Esc(string s)
    {
        // 快路径：没有任何需要转义的字符时直接返回原串。
        // 判据与下面的慢路径**完全等价**（慢路径只会改写 '"'、'\\' 和所有 c < 0x20），
        // 逐字比较 0..0xFFFF 全量验证过（见 _research/_bench/_esc_verify）。
        foreach (char c in s)
        {
            if (c == '"' || c == '\\' || c < 0x20) goto slow;
        }
        return s;

    slow:
        var sb = new StringBuilder(s.Length + 8);
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }
}
