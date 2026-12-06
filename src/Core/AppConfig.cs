using System.Text.Json;
using System.Text.Json.Serialization;

namespace TxwExtract.Core;

/// <summary>置信度档位。数值越大越严格；用户选择"最低置信度"，只有 ≥ 该档位的匹配才会被点击。</summary>
public enum ConfLevel { Low = 1, Mid = 2, High = 3 }

public static class ConfLevelEx
{
    public static ConfLevel Parse(string s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "high" or "高" => ConfLevel.High,
        "low" or "低" => ConfLevel.Low,
        _ => ConfLevel.Mid,
    };
    public static string Key(this ConfLevel c) => c switch { ConfLevel.High => "high", ConfLevel.Low => "low", _ => "mid" };
    public static string Name(this ConfLevel c) => c switch { ConfLevel.High => "高", ConfLevel.Low => "低", _ => "中" };
    /// <summary>把题库匹配得到的中文置信度标签映射为档位。</summary>
    public static ConfLevel FromLabel(string conf)
    {
        if (string.IsNullOrEmpty(conf)) return ConfLevel.Low;
        if (conf.StartsWith("高置信")) return ConfLevel.High;
        if (conf.StartsWith("中置信")) return ConfLevel.Mid;
        return ConfLevel.Low; // 未命中
    }
}

/// <summary>持久化配置（%LOCALAPPDATA%\TxwExtract\config.json）。</summary>
public sealed class AppConfig
{
    public string MinConf { get; set; } = "mid";
    /// <summary>OCR 引擎轮询间隔（毫秒）：一轮要截图 + 识别，慢是正常的。</summary>
    public int IntervalMs { get; set; } = 20000;
    /// <summary>
    /// DOM 引擎轮询间隔（毫秒）。旧版与 OCR 共用 <see cref="IntervalMs"/>（默认 20 秒），
    /// 结果是 DOM 一轮毫秒级完成却要干等 20 秒、点击延迟在 0~20 秒间随机浮动（重试 8 次可拖到分钟级）。
    /// DOM 一轮毫秒级完成 → 默认 **1000ms（1 秒）**（；原 1500ms）。
    /// 下限见 <c>DomEngine.IntervalFloorMs</c>(800ms)；界面输入框最低 1 秒。
    /// </summary>
    public int IntervalMsDom { get; set; } = 1000;
    public string ClientExe { get; set; } = "";      // 天学网客户端 exe 路径（本工具唯一记录处，存 config.json；无其它同步副本）
    public string ScanDir { get; set; } = "";        // 客户端数据目录（默认从客户端 config 推导）
    public bool FirstRunDone { get; set; } = false;  // 首次启动须知弹窗是否已确认
    /// <summary>
    /// 课程目录后台监视开关。旧版这个偏好存在前端 localStorage；改为后端 CourseWatchService 定时扫描后，
    /// 状态与偏好一并归后端，落 config.json，启动时由 UiBridge.ResumeWatch 恢复（否则重启即失效）。
    /// </summary>
    public bool WatchEnabled { get; set; } = false;

    /// <summary>
    /// 「下载JSON / 下载HTML」的落盘目录。留空 = 用户「下载」文件夹下的 TxwExtract 子目录。
    /// 界面上会明确显示该路径并提供「打开文件夹」入口，解决「下载完找不到文件」。
    /// </summary>
    public string ExportDir { get; set; } = "";

    /// <summary>
    /// 拟人化强度：0 关 / 1 轻 / 2 常规 / 3 高。**默认 0（关）**。
    /// 2026-12-05 用户口径：拟人动作会显著拉长作答时间、且当前实现仍不稳，故改为**手动开启**，
    /// 界面上标注 beta。只影响「怎么点」（延迟、鼠标轨迹、悬停、回看），**不改变作答判据**。
    /// </summary>
    public int HumanLevel { get; set; } = 0;
    /// <summary>是否允许「先点干扰项再改回正确答案」的模拟。**默认关**——
    /// 改选项会先产生一个错误答案，一旦第二次点击失败就永久留下错项（2026-12-05 用户反馈"怎么还有错误答案"的真因之一）。</summary>
    public bool HumanRevise { get; set; } = false;
    /// <summary>是否允许每页一次的小幅回看（上滚再回原位）。</summary>
    public bool HumanReview { get; set; } = true;
    /// <summary>
    /// 错误率（百分比 0–100）。**默认 0 = 满分，绝不故意答错**。
    /// 用户口径（2026-12-05）：「错误率由人类确定，但是默认满分，因为本校学生要是真错了真要被老师骂」。
    /// &gt;0 时按每题独立概率故意选择一个干扰项（模拟真人会错），仅作用于**高置信**题；
    /// 该开关与拟人强度解耦：即使拟人关闭也可单独设置。
    /// </summary>
    public int ErrorRate { get; set; } = 0;
    /// <summary>
    /// 一次性迁移标记（v2.0.1）：把「拟人默认开（旧默认 HumanLevel=2 / HumanRevise=true）」迁到
    /// 「默认关」。旧默认值会被持久化进 config.json，光改代码里的初始值对老用户永不生效
    /// —— 典型的「坏值持久化短路新默认」（项目规则 6）。只迁一次，之后用户主动选 2 会保留。
    /// </summary>
    public bool HumanDefaultOffMigrated { get; set; } = false;

    [JsonIgnore] public ConfLevel MinConfLevel => ConfLevelEx.Parse(MinConf);
}

public static class AppPaths
{
    /// <summary>
    /// 全局单实例互斥量名。**唯一定义处** —— Program.Main 用它阻止多开，LogFiles 用它探测
    /// 「是否已有实例在跑」（决定本次启动要不要覆盖会话日志）。不要在别处再写字面量。
    /// </summary>
    public const string SingleInstanceMutex = @"Global\TxwExtract_SingleInstance_v1";

    /// <summary>程序安装目录（可能为 Program Files，只读，不写数据）。</summary>
    public static string AppDir => AppContext.BaseDirectory.TrimEnd('\\');

    /// <summary>用户数据目录（可写）。装到 Program Files 后所有运行时数据都放这里。</summary>
    public static string DataDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TxwExtract");

    public static string ConfigPath => Path.Combine(DataDir, "config.json");
    /// <summary>前端主题选择（light/dark/system）。开屏动画在 WebView2 起来之前读它，保证收尾底色与 UI 一致。</summary>
    public static string ThemePath => Path.Combine(DataDir, "theme.txt");
    public static string KeysPath => Path.Combine(DataDir, "keys.json");
    public static string InstallerDir => Path.Combine(DataDir, "installer");
    public static string AutoDir => Path.Combine(DataDir, "auto");

    /// <summary>官方答案快照。客户端会自己清理 flipbooks → 扫描题库静默缩水
    /// （实测 173→163）；把官方答案（绘本/作业自带，不含抓包/实时）有界落盘，Build 时补回缺的那些。
    /// 用户可用界面「清空官方答案快照」删除本文件。</summary>
    public static string OfficialBankPath => Path.Combine(DataDir, "official-bank.json");

    /// <summary>
    /// 导出下载目录。界面上的「下载JSON / 下载HTML」经由 WebView2 的 DownloadStarting
    /// 统一落到这里 —— 之前从未注册下载处理器，文件会落到 WebView2 的默认目录（用户找不到）。
    /// 缺省 = 用户「下载」文件夹下的 TxwExtract 子目录；用户可用 config.json 的 ExportDir 覆盖。
    /// </summary>
    public static string DefaultExportDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "TxwExtract");

    /// <summary>解析导出目录：配置里有就用配置的（并确保存在），否则用缺省值。绝不抛异常。</summary>
    public static string ResolveExportDir(AppConfig cfg)
    {
        string dir = (cfg?.ExportDir ?? "").Trim();
        if (dir.Length == 0) dir = DefaultExportDir;
        try { Directory.CreateDirectory(dir); }
        catch
        {
            // 配置里的路径不可写（盘符不存在 / 无权限）→ 回退缺省，避免导出直接失败
            try { dir = DefaultExportDir; Directory.CreateDirectory(dir); } catch { }
        }
        return dir;
    }

    static AppPaths()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(InstallerDir);
        Directory.CreateDirectory(AutoDir);
    }

    static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static AppConfig Load()
    {
        AppConfig cfg;
        try
        {
            cfg = File.Exists(ConfigPath)
                ? JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath)) ?? new AppConfig()
                : new AppConfig();
        }
        catch { cfg = new AppConfig(); }

        // 把**历史默认值 5000ms** 迁到新默认 1000ms。
        //   背景（真机实证）：5000 是"DOM 与 OCR 间隔分家"**之前**的默认值，会被持久化进 config.json，
        //   于是新默认值对老用户**永不生效**——开发机与用户机的 config 都停在 IntervalMsDom=5000，
        //   日志里 DOM 每轮干等 5 秒（`DOM 引擎启动（… 间隔 5000ms …）`）。
        //   这是「坏值一旦持久化就短路掉新校验」的典型 → 按项目口径：**读取侧独立校验 + 成功路径回写自愈**。
        //   只对**恰好等于旧默认 5000** 的值迁移（=用户没主动改过），避免覆盖用户自己选定的间隔。
        if (cfg.IntervalMsDom == 5000)
        {
            cfg.IntervalMsDom = 1000;
            Save(cfg);   // 回写自愈：只迁一次，之后不再触发
        }

        // v2.0.1：拟人默认关（用户口径：「建议将拟人模式设计为手动开启」）。
        //   老配置里 HumanLevel=2 / HumanRevise=true 是**旧默认值**（用户从没选过），
        //   光改初始值对这些已落盘的配置无效 → 用一次性标记迁移，并同步关掉「改选项」
        //   （它会先产生一个错误答案，是"怎么还有错误答案"的来源之一）。
        if (!cfg.HumanDefaultOffMigrated)
        {
            cfg.HumanLevel = 0;
            cfg.HumanRevise = false;
            cfg.HumanDefaultOffMigrated = true;
            Save(cfg);   // 回写：只迁一次，之后用户在界面上选什么都保留
        }
        return cfg;
    }

    public static void Save(AppConfig cfg)
    {
        try { Directory.CreateDirectory(DataDir); File.WriteAllText(ConfigPath, JsonSerializer.Serialize(cfg, Opts)); }
        catch { }
    }
}
