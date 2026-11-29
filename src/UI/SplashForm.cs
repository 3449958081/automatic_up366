using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using TxwExtract.Core;

namespace TxwExtract.UI;

/// <summary>
/// 开屏动画（单层自绘表面，独立 STA 线程运行，见 Program.Main）：
/// 起幕 → 商标回弹跳出并居中（文档打勾渐进描画 + 落定涟漪）→【居中等待：加载期，三点律动】
/// → 沿贝塞尔弧线飞向左上角（webui 侧栏 .brand-mark 的落点，含残影与轻微倾斜）→ 落定涟漪、背景渐变为品牌底色
/// → 落定后商标右侧三点脉冲（等待页面加载的加载指示）→ 由 Program 在最短展示时长后撤下——落点与 webui logo 完全重合，淡出即"无缝交接"。
///
/// 时间轴说明（曾改为"事件驱动"，实测观感不理想，已回退为此固定定时版）：
///   飞行在固定时刻（1480ms）触发，与页面加载进度无关；Program 在页面真实绘制后（onReady）
///   再额外等满最短展示时长（≈2700ms）才撤下遮罩。这是有意设计：商标从中央飞到左上角是纯装饰动效，
///   不应被页面加载阻塞；若页面就绪晚于此时长，则按实际就绪时间撤下（商标已停在 webui logo 位置，淡出即无缝交接）。
///
/// 设计要点（踩过的坑）：
/// 1. 尺寸与主窗体一致并四周各多留 4px，完整覆盖主窗体（含边框/阴影边缘）；
/// 2. 必须 TopMost —— 主窗体（含 WebView2 Chromium 子窗口）创建后会成为活动窗口；
/// 3. 必须运行在独立 STA 线程，WebView2 初始化阻塞主 UI 线程时动画也不冻结；
/// 4. 商标为纯图形（单色圆角方块 + 文档打勾，与 webui .brand-mark 一致），全程不出现文字；
/// 5. 飞行落点由 MainForm.ClientScreenRect（客户区屏幕矩形）换算，自动适配 DPI 与窗口实际位置；
/// 6. 撤下时机：由 Program 在最短展示时长后调用 <see cref="FadeOut"/>，本窗体交叉淡出后关闭。
/// </summary>
public sealed class SplashForm : Form
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 8 };
    private readonly DateTime _t0 = DateTime.Now;
    private bool _fadingOut;
    private bool _flyInit;
    private PointF _flyStart, _flyCtrl, _flyEnd;

    // ---- 编排时间轴（ms，固定定时）----
    private const int TBounce0 = 160;   // 纯白静默结束，商标开始跳出
    private const int TBounce1 = 840;   // 跳出完成（回弹 + 对勾描画 + 涟漪）
    private const int TFly0    = 1480;  // 飞行起点（固定时刻，与页面加载无关）
    private const int TFly1    = 2160;  // 飞行终点（飞行时长 680ms，与跳出 1.48s 衔接）
    private const int TLandDur = 400;   // 落定背景 白→品牌底色 的过渡时长

    // 品牌色随主题取（与 webui 的 CSS 变量一一对应）。
    // 新前端的 logo 已从「蓝色渐变 + 白对勾」改为 .brand-mark「单色方块 + 文档打勾」，
    // 落定背景/方块/图标/强调色必须同色，否则飞落与淡出时会有可见色跳。
    private readonly bool _dark;
    private readonly Color _bg, _label, _icon, _accent;

    public SplashForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 840);
        Size = new Size(Math.Min(1288, wa.Width), Math.Min(848, wa.Height));
        Text = "天学网答案提取 - 正在启动";
        BackColor = Color.White;
        ShowInTaskbar = false;
        TopMost = true;
        Opacity = 0;                    // 入场淡入从 0 开始（背景纯白，视觉无感）
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Font = new Font("Microsoft YaHei UI", 9f);

        // 与 webui 的 html[data-theme] 对应：--bg / --label / --accent
        _dark = ResolveDark();
        _bg = _dark ? Color.FromArgb(0x00, 0x00, 0x00) : Color.FromArgb(0xf5, 0xf5, 0xf7);
        _label = _dark ? Color.FromArgb(0xf5, 0xf5, 0xf7) : Color.FromArgb(0x1d, 0x1d, 0x1f);
        _icon = _dark ? Color.FromArgb(0x00, 0x00, 0x00) : Color.FromArgb(0xf5, 0xf5, 0xf7);
        _accent = _dark ? Color.FromArgb(0x0a, 0x84, 0xff) : Color.FromArgb(0x00, 0x71, 0xe3);

        Paint += OnPaintSplash;
        _timer.Tick += OnTick;
        _timer.Start();

        State("SplashForm ctor size=" + Size.Width + "x" + Size.Height);
        Load += (_, _) => State("SplashForm Load");
        timeBeginPeriod(1);   // 提升系统定时器精度到 1ms：否则 WM_TIMER 粒度 ~15.6ms，8ms 间隔实际只有 ~64fps，快速移动会拖影
    }

    [DllImport("winmm.dll")] private static extern int timeBeginPeriod(int ms);
    [DllImport("winmm.dll")] private static extern int timeEndPeriod(int ms);

    private void OnTick(object? sender, EventArgs e)
    {
        double ms = (DateTime.Now - _t0).TotalMilliseconds;

        // 交叉淡出：由 Program 在最短展示时长后调用 FadeOut 触发（不在此自行决定撤下时机）
        if (_fadingOut)
        {
            Opacity -= 0.07;
            if (Opacity <= 0) { try { _timer.Stop(); Close(); } catch { } return; }
        }
        else if (Opacity < 1)
        {
            Opacity = Math.Min(1, Opacity + 0.09);
        }
        Invalidate();   // 全程整面重绘（双缓冲，30ms 一次开销可控）
    }

    /// <summary>交叉淡出并关闭（由 Program 在最短展示时长后调用）。</summary>
    public void FadeOut()
    {
        if (_fadingOut) return;
        _fadingOut = true;
    }

    private void OnPaintSplash(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        double ms = (DateTime.Now - _t0).TotalMilliseconds;
        float k = DeviceDpi / 96f;      // DPI 缩放系数（本窗体与主窗体同进程同屏，比例一致）

        // ---- 时间轴：飞行在固定时刻 TFly0 触发 ----
        if (ms >= TFly0 && !_flyInit) InitFly(new PointF(ClientSize.Width / 2, ClientSize.Height / 2));
        double landMs = TFly1;

        // ---- 背景：纯白 →（落定时 TLandDur 内）→ 品牌底色，淡出时与 webui 同底色无缝衔接 ----
        var startBg = _dark ? Color.Black : Color.White;
        g.Clear(LerpColor(startBg, _bg, EaseInOutCubic(Clamp01((ms - landMs) / TLandDur))));

        int cx = ClientSize.Width / 2, cy = ClientSize.Height / 2;
        float sMax = 84f * k;           // 居中阶段商标边长（视觉主角）
        float sEnd = 26f * k;           // webui .brand-mark 的 CSS 尺寸 26px

        // ---- 商标状态机：跳出 → 居中等待（加载）→ 飞行 → 落定 ----
        PointF logoC = default;
        float logoS = 0, rot = 0;
        int alpha = 0;
        double checkP = 1;              // 对勾描画进度

        if (ms < TBounce1)
        {
            // ① 跳出：easeOutBack 回弹缩放 + 对勾渐进描画
            double p = Clamp01((ms - TBounce0) / (TBounce1 - TBounce0));
            logoS = sMax * (float)Math.Max(0, EaseOutBack(p));
            logoC = new PointF(cx, cy);
            alpha = Clamp255((ms - TBounce0) / 200.0);
            checkP = EaseOutCubic(Clamp01((ms - TBounce0 - 240) / 420.0));
        }
        else if (_flyInit && ms < TFly1)
        {
            // ③ 飞行：贝塞尔弧线 + 缩小 + 轻微倾斜 + 彗星尾
            double p = Clamp01((ms - TFly0) / (TFly1 - TFly0));
            double eFly = EaseInOutCubic(p);
            logoC = Bezier(_flyStart, _flyCtrl, _flyEnd, eFly);
            logoS = Lerp(sMax, sEnd, (float)eFly);
            alpha = 255;
            rot = (float)(-6 * Math.Sin(Math.PI * p));   // 途中轻倾，落定回正

            // 彗星尾拖影：沿轨迹密集取样历史位置，尺寸与主商标一致、透明度指数衰减。
            // 密集重叠 → 连续的运动模糊光尾（而非多个图标的离散重影）；
            // 起步时 pi<=0 的样本自然跳过（尾巴从无到有），落定时样本收敛于终点、尾巴自然收拢消失。
            const int n = 12;
            const double dp = 0.016;          // 每级回溯的轨迹参数（飞行 680ms ≈ 每级 11ms）
            for (int i = n; i >= 1; i--)      // 越旧越先画，压在主商标下面
            {
                double pi = p - dp * i;
                if (pi <= 0) continue;
                var gc = Bezier(_flyStart, _flyCtrl, _flyEnd, EaseInOutCubic(pi));
                int ga = (int)(120 * Math.Exp(-i * 0.28));
                float gr = (float)(-6 * Math.Sin(Math.PI * pi));
                DrawLogo(g, gc, logoS, ga, gr, 1, sEnd);
            }
        }
        else if (_flyInit)
        {
            // ④ 已落定
            logoC = _flyEnd;
            logoS = sEnd;
            alpha = 255;
        }
        else
        {
            // ② 居中等待 = 加载期：轻微呼吸
            double breathe = 1 + 0.018 * Math.Sin((ms - TBounce1) * 2 * Math.PI / 1400);
            logoS = sMax * (float)breathe;
            logoC = new PointF(cx, cy);
            alpha = 255;
        }

        DrawLogo(g, logoC, logoS, alpha, rot, checkP, sEnd);

        // ---- 落定涟漪（居中跳出结束时一次、抵达左上角时一次）----
        Ripple(g, new PointF(cx, cy), TBounce1, ms, sMax / 2, _accent);
        if (_flyInit) Ripple(g, _flyEnd, landMs, ms, sEnd / 2, _accent);

        // ---- 居中等待期：商标下方三点律动（加载指示）----
        if (ms >= TBounce1 && !_flyInit)
        {
            float dy = cy + sMax / 2 + 34 * k;
            for (int i = 0; i < 3; i++)
            {
                double u = (ms / 520.0 + i * 0.16) % 1.0;
                float lift = (float)Math.Abs(Math.Sin(u * Math.PI)) * 8 * k;
                int a2 = (int)(255 * (0.45 + 0.55 * Math.Abs(Math.Sin(u * Math.PI))));
                using var b = new SolidBrush(Color.FromArgb(a2, _accent));
                g.FillEllipse(b, cx - 24 * k + i * 18 * k - 3.5f * k, dy - lift - 3.5f * k, 7 * k, 7 * k);
            }
        }

        // ---- 落定后：商标右侧三点脉冲（等待页面加载的加载指示，原版行为）----
        if (_flyInit && ms >= TFly1)
        {
            float dx = _flyEnd.X + sEnd / 2 + 16 * k;
            float dy = _flyEnd.Y;
            for (int i = 0; i < 3; i++)
            {
                double u = (ms / 520.0 + i * 0.16) % 1.0;
                int a2 = (int)(200 * Math.Abs(Math.Sin(u * Math.PI)));
                if (a2 <= 0) continue;
                using var b = new SolidBrush(Color.FromArgb(a2, _accent));
                g.FillEllipse(b, dx + i * 14 * k - 3.5f * k, dy - 3.5f * k, 7 * k, 7 * k);
            }
        }
    }

    /// <summary>绘制商标：单色圆角方块 + 文档打勾图标（与 webui .brand-mark 同形同色；checkP 控制打勾描画进度）。</summary>
    private void DrawLogo(Graphics g, PointF c, float size, int alpha, float rotDeg, double checkP, float endSize)
    {
        if (alpha <= 0 || size <= 1) return;
        var state = g.Save();
        g.TranslateTransform(c.X, c.Y);
        if (Math.Abs(rotDeg) > 0.01f) g.RotateTransform(rotDeg);

        var r = new RectangleF(-size / 2, -size / 2, size, size);
        float rad = size * 6.5f / 26f;    // .brand-mark 圆角 6.5/26 = 25%

        // 居中阶段的柔和投影
        if (size > endSize * 1.15f)
        {
            var rs = new RectangleF(r.Left, r.Top + size * 0.05f, size, size);
            using (var path = RoundedRectF(rs, rad))
            using (var b = new SolidBrush(Color.FromArgb(alpha * 26 / 255, 15, 23, 42)))
                g.FillPath(b, path);
        }

        using (var path = RoundedRectF(r, rad))
        using (var b = new SolidBrush(Color.FromArgb(alpha, _label)))
            g.FillPath(b, path);

        // 图标：.brand-mark 内 15/26，SVG viewBox 24、stroke 2
        float icon = size * 15f / 26f;
        float sc = icon / 24f;
        float ox = -icon / 2, oy = -icon / 2;
        PointF Q(float x, float y) => new(ox + x * sc, oy + y * sc);
        using var pen = new Pen(Color.FromArgb(alpha, _icon), Math.Max(1f, 2f * sc))
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };

        // 文档轮廓 M6 3.5h8.5L19 8v12.5H6z
        g.DrawLines(pen, new[] { Q(6, 3.5f), Q(14.5f, 3.5f), Q(19, 8), Q(19, 20.5f), Q(6, 20.5f), Q(6, 3.5f) });
        // 折角 M14 3.5V8h4.5
        g.DrawLines(pen, new[] { Q(14, 3.5f), Q(14, 8), Q(19, 8) });

        // 打勾 m9.2 13.6 1.9 1.9 3.6-3.8（按进度描画）
        var a = Q(9.2f, 13.6f); var b2 = Q(11.1f, 15.5f); var c2 = Q(14.7f, 11.7f);
        double lab = Dist(a, b2), lbc = Dist(b2, c2);
        double want = Clamp01(checkP) * (lab + lbc);
        if (want > 0) g.DrawLine(pen, a, want >= lab ? b2 : LerpP(a, b2, want / lab));
        if (want > lab) g.DrawLine(pen, b2, LerpP(b2, c2, (want - lab) / lbc));

        g.Restore(state);
    }

    // ================= 飞行轨迹与落点 =================

    /// <summary>起飞时刻计算：起点=当前屏幕中心，终点=主窗体客户区内 webui logo 中心，控制点在上方形成弧线。</summary>
    private void InitFly(PointF start)
    {
        _flyInit = true;
        _flyStart = start;
        _flyEnd = FlyTarget();
        float dx = _flyEnd.X - _flyStart.X, dy = _flyEnd.Y - _flyStart.Y;
        _flyCtrl = new PointF(_flyStart.X + dx * 0.55f,
                              Math.Min(_flyStart.Y, _flyEnd.Y) - Math.Abs(dy) * 0.18f - 40);
        State("Splash InitFly at +" + (int)(DateTime.Now - _t0).TotalMilliseconds + "ms");
    }

    /// <summary>落点：主窗体客户区左上角 + webui 侧栏 .brand-mark 中心（sidebar padding 10 + brand padding 8 + 26/2；top 14 + 26/2）。</summary>
    private PointF FlyTarget()
    {
        float k = DeviceDpi / 96f;
        int ox = (int)Math.Round(31 * k), oy = (int)Math.Round(28 * k);
        var cr = MainForm.ClientScreenRect;             // 主窗体客户区的屏幕矩形（跨线程只读缓存）
        if (cr.Width > 0)
        {
            var p = PointToClient(new Point(cr.Left + ox, cr.Top + oy));
            return new PointF(p.X, p.Y);
        }
        // 兜底估算：主窗体居中 1280×840 + 标准边框/标题栏偏移
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 840);
        int mw = Math.Min(1280, wa.Width), mh = Math.Min(840, wa.Height);
        int mx = wa.Left + (wa.Width - mw) / 2, my = wa.Top + (wa.Height - mh) / 2;
        return new PointF(mx + 9 * k + ox, my + 31 * k + oy);
    }

    private static PointF Bezier(PointF s, PointF c, PointF e, double t)
    {
        double u = 1 - t;
        return new PointF(
            (float)(u * u * s.X + 2 * u * t * c.X + t * t * e.X),
            (float)(u * u * s.Y + 2 * u * t * c.Y + t * t * e.Y));
    }

    private static void Ripple(Graphics g, PointF c, double start, double now, float r0, Color color)
    {
        double u = (now - start) / 480.0;
        if (u < 0 || u > 1) return;
        float r = r0 * (float)(1 + 0.9 * EaseOutCubic(u));
        using var pen = new Pen(Color.FromArgb((int)(130 * (1 - u)), color), 2f);
        g.DrawEllipse(pen, c.X - r, c.Y - r, r * 2, r * 2);
    }

    // ================= 基础工具 =================

    private static PointF P(RectangleF r, float ux, float uy) => new(r.Left + ux * r.Width, r.Top + uy * r.Height);
    private static double Dist(PointF a, PointF b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    private static PointF LerpP(PointF a, PointF b, double t) => new((float)(a.X + (b.X - a.X) * t), (float)(a.Y + (b.Y - a.Y) * t));
    private static float Lerp(float a, float b, double t) => (float)(a + (b - a) * t);
    private static double Clamp01(double v) => v < 0 ? 0 : v > 1 ? 1 : v;
    private static int Clamp255(double v) => v < 0 ? 0 : v > 1 ? 255 : (int)(255 * v);
    private static Color LerpColor(Color a, Color b, double t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    private static double EaseOutCubic(double p) => 1 - Math.Pow(1 - Clamp01(p), 3);
    private static double EaseInOutCubic(double p)
    {
        p = Clamp01(p);
        return p < 0.5 ? 4 * p * p * p : 1 - Math.Pow(-2 * p + 2, 3) / 2;
    }
    private static double EaseOutBack(double p)
    {
        p = Clamp01(p);
        const double c1 = 1.70158, c3 = c1 + 1;
        return 1 + c3 * Math.Pow(p - 1, 3) + c1 * Math.Pow(p - 1, 2);
    }

    private static GraphicsPath RoundedRectF(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        radius = Math.Min(radius, Math.Min(r.Width, r.Height) / 2);
        if (radius <= 0) { p.AddRectangle(r); return p; }
        float d = radius * 2;
        p.AddArc(r.Left, r.Top, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    /// <summary>
    /// 开屏主题：先读前端持久化的 theme.txt（light/dark/system），没有就跟随系统。
    /// 不这样做的话，深色主题下开屏会以浅色收尾、随后闪成黑底。
    /// </summary>
    private static bool ResolveDark()
    {
        try
        {
            var p = Path.Combine(AppPaths.DataDir, "theme.txt");
            if (File.Exists(p))
            {
                var t = File.ReadAllText(p).Trim().ToLowerInvariant();
                if (t == "dark") return true;
                if (t == "light") return false;
            }
        }
        catch { }
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (k?.GetValue("AppsUseLightTheme") is int v) return v == 0;
        }
        catch { }
        return false;
    }

    private static void State(string msg)
    {
        LogFiles.AppendCapped(Path.Combine(AppPaths.DataDir, "startup_state.txt"), $"[{DateTime.Now:HH:mm:ss}] {msg}\r\n");
        LogFiles.Session("boot | " + msg);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { try { _timer.Stop(); _timer.Dispose(); } catch { } try { timeEndPeriod(1); } catch { } }
        base.Dispose(disposing);
    }
}
