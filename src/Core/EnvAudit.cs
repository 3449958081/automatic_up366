using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace TxwExtract.Core;

/// <summary>一条自检结论。Severity: high（可直接被检测）/ mid（可能引起注意）/ info（现状说明）。</summary>
public sealed record EnvFinding(string Id, string Severity, string Title, string Detail, string Advice);

public sealed class EnvAuditResult
{
    public bool Ok { get; init; } = true;
    public string At { get; init; } = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    public List<EnvFinding> Findings { get; init; } = new();
    public int High => Findings.Count(f => f.Severity == "high");
    public int Mid => Findings.Count(f => f.Severity == "mid");
    public string Summary => High > 0
        ? $"发现 {High} 项高暴露、{Mid} 项需注意"
        : Mid > 0 ? $"未发现高暴露，{Mid} 项需注意" : "未发现明显暴露";
}

/// <summary>
/// 本工具在「客户端环境」里留下的可检测痕迹，做**只读**盘点。
///
/// 检测面（与用户口径一一对应）：
///  ① 调试端口：9222（页面 CDP）/ 9229（Node 主进程 --inspect）是否监听、监听在哪个地址；
///  ② 进程注入痕迹：客户端进程里加载了哪些非系统/非客户端目录的模块，是否出现已知注入库；
///  ③ 已知工具特征：本工具的进程名/窗口标题、数据目录文件、单实例互斥量、卸载注册表项；
///  ④ 页面侧：navigator.webdriver、document.hasFocus、工具遗留的全局变量；
///  ⑤ 节奏：连续点击间隔的变异系数，过于整齐即为机器特征。
///
/// 只报告、不修改；唯一会动文件的是 <see cref="CleanTraceLogs"/>（只删本工具自己的日志）。
/// </summary>
public static class EnvAudit
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    private static readonly string[] InjectLibs =
    {
        "frida", "easyhook", "detours", "minhook", "dbghelp", "inject", "hook32", "hook64",
        "python3", "pyhook", "cheat", "xinput1_3", "speedhack",
    };

    public static async Task<EnvAuditResult> RunAsync(int port, CdpClient? cdp, IReadOnlyList<double> intervals)
    {
        var list = new List<EnvFinding>();
        try
        {
            list.AddRange(await CheckPortsAsync(port));
            list.AddRange(CheckCmdline());
            list.AddRange(CheckModules());
            list.AddRange(CheckToolSignatures());
            if (cdp != null && cdp.Connected)
                list.AddRange(await CheckPageAsync(cdp));
            list.AddRange(CheckCadence(intervals));
        }
        catch (Exception ex)
        {
            list.Add(new EnvFinding("audit.error", "mid", "自检未完成", ex.Message, "可直接重试；若持续失败，检查是否被杀软拦截进程枚举。"));
        }
        // 高暴露排前面，便于阅读
        list = list.OrderBy(f => f.Severity == "high" ? 0 : f.Severity == "mid" ? 1 : 2).ToList();
        return new EnvAuditResult { Findings = list };
    }

    // ---------------- ① 调试端口 ----------------

    private static async Task<List<EnvFinding>> CheckPortsAsync(int port)
    {
        var res = new List<EnvFinding>();
        string netstat = RunCapture("netstat.exe", "-ano -p tcp", 5000);
        foreach (int p in new[] { port, 9229 }.Distinct())
        {
            var endpoints = ListeningEndpoints(netstat, p);
            if (endpoints.Count == 0)
            {
                res.Add(new EnvFinding("port." + p, "info", $"调试端口 {p} 未监听",
                    p == port ? "DOM 直连模式需要它；当前可能未以调试模式启动客户端。" : "主进程调试口未开，这是好事。",
                    "无需处理。"));
                continue;
            }
            bool open = endpoints.Any(e => e.Contains("0.0.0.0") || e.Contains("[::]") || e.Contains(":::"));
            string addrs = string.Join(" / ", endpoints);
            if (open)
                res.Add(new EnvFinding("port." + p + ".open", "high", $"调试端口 {p} 对局域网开放",
                    "监听地址：" + addrs,
                    "客户端应只绑定 127.0.0.1。检查是否额外加了 --remote-debugging-address；必要时用防火墙限制该端口。"));
            else
                res.Add(new EnvFinding("port." + p, "info", $"调试端口 {p} 仅本机监听",
                    "监听地址：" + addrs,
                    p == 9229
                        ? "Node 主进程调试口（--inspect）对页面脚本可见性更高，非必要时不要带这个参数。"
                        : "CDP 直连必需，属预期暴露。"));
        }

        // 实际 HTTP 探测：确认端口背后确实是 Electron 调试端点
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            string ver = await Http.GetStringAsync($"http://127.0.0.1:{port}/json/version", cts.Token);
            using var d = JsonDocument.Parse(ver);
            string browser = d.RootElement.TryGetProperty("Browser", out var b) ? b.GetString() ?? "" : "";
            res.Add(new EnvFinding("port.http", "info", "调试端点可访问",
                "Browser=" + browser, "说明客户端确实以调试模式在跑；这是本工具工作的前提。"));
        }
        catch
        {
            res.Add(new EnvFinding("port.http", "info", "调试端点无响应",
                $"http://127.0.0.1:{port}/json/version 未返回", "若 DOM 模式连不上，先完全退出客户端再带调试参数重启。"));
        }
        return res;
    }

    /// <summary>从 netstat 输出中取某端口的本地地址（只认 LISTEN 行：外部地址为 0.0.0.0:0 / [::]:0）。</summary>
    private static List<string> ListeningEndpoints(string netstat, int port)
    {
        var found = new List<string>();
        foreach (var raw in netstat.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            var t = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (t.Length < 3) continue;
            string local = t[1], foreign = t[2];
            if (!local.EndsWith(":" + port, StringComparison.Ordinal)) continue;
            // 监听态的外部地址恒为 0.0.0.0:0 或 [::]:0；不依赖本地化后的状态词
            bool listen = foreign.EndsWith(":0", StringComparison.Ordinal);
            if (listen) found.Add(local);
        }
        return found.Distinct().ToList();
    }

    // ---------------- ② 客户端命令行 ----------------

    private static List<EnvFinding> CheckCmdline()
    {
        var res = new List<EnvFinding>();
        string outp = RunCapture("cmd.exe",
            "/c wmic process where \"name like '%up366%'\" get CommandLine /format:list", 6000);
        if (outp.Trim().Length == 0 || outp.Contains("无效", StringComparison.Ordinal) || outp.Contains("No Instance", StringComparison.OrdinalIgnoreCase))
        {
            // wmic 在新系统可能已移除 → 退回 PowerShell
            outp = RunCapture("powershell.exe",
                "-NoProfile -NonInteractive -Command \"Get-CimInstance Win32_Process | Where-Object { $_.Name -like '*up366*' } | ForEach-Object { $_.CommandLine }\"", 9000);
        }
        var cmds = outp.Split('\n').Select(x => x.Trim())
            .Where(x => x.Contains("CommandLine=", StringComparison.Ordinal) || x.Contains(".exe", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Replace("CommandLine=", "").Trim())
            .Where(x => x.Length > 0).Distinct().ToList();

        if (cmds.Count == 0)
        {
            res.Add(new EnvFinding("cmd.none", "info", "未读到客户端命令行",
                "可能客户端未运行，或进程枚举被权限/安全软件拦截。", "先启动客户端后重试。"));
            return res;
        }
        foreach (var c in cmds)
        {
            string low = c.ToLowerInvariant();
            if (low.Contains("--remote-debugging-port-u3") || low.Contains("--remote-debugging-port="))
                res.Add(new EnvFinding("cmd.debug", "high", "客户端命令行带调试端口开关",
                    Shorten(c), "任何进程都能通过 WMI 读到这条命令行。关闭工具后应以普通方式重启客户端，不要长期保留调试参数。"));
            if (low.Contains("--inspect"))
                res.Add(new EnvFinding("cmd.inspect", "high", "客户端带 Node 调试开关（--inspect）",
                    Shorten(c), "主进程调试口会暴露内部对象，非排障时不要带 --inspect。"));
            if (low.Contains("--no-sandbox"))
                res.Add(new EnvFinding("cmd.nosandbox", "mid", "客户端以 --no-sandbox 运行",
                    Shorten(c), "沙箱关闭本身是异常信号，且降低客户端安全性。"));
            if (low.Contains("--disable-web-security"))
                res.Add(new EnvFinding("cmd.cors", "mid", "客户端禁用了同源策略",
                    Shorten(c), "这是明显的调试特征，不要长期使用。"));
        }
        return res;
    }

    // ---------------- ③ 注入痕迹（客户端进程模块） ----------------

    private static List<EnvFinding> CheckModules()
    {
        var res = new List<EnvFinding>();
        Process? p = null;
        try
        {
            p = Process.GetProcesses().FirstOrDefault(x =>
            {
                try { return x.ProcessName.Contains("up366", StringComparison.OrdinalIgnoreCase); }
                catch { return false; }
            });
        }
        catch { }
        if (p == null)
        {
            res.Add(new EnvFinding("mod.none", "info", "客户端进程未运行", "无法枚举模块。", "启动客户端后重试。"));
            return res;
        }

        try
        {
            string? exeDir = null;
            try { exeDir = Path.GetDirectoryName(p.MainModule?.FileName ?? ""); } catch { }
            var suspicious = new List<string>();
            int total = 0;
            foreach (ProcessModule m in p.Modules)
            {
                total++;
                string? f = null;
                try { f = m.FileName; } catch { }
                if (string.IsNullOrEmpty(f)) continue;
                string low = f.ToLowerInvariant();
                bool known = low.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows).ToLowerInvariant())
                          || low.Contains("\\program files")
                          || (exeDir != null && low.StartsWith(exeDir.ToLowerInvariant()))
                          || low.Contains("\\appdata\\local\\microsoft\\");
                if (!known || InjectLibs.Any(k => Path.GetFileName(low).Contains(k)))
                    suspicious.Add(f);
            }
            if (suspicious.Count == 0)
                res.Add(new EnvFinding("mod.clean", "info", "客户端进程模块干净",
                    $"共 {total} 个模块，均来自系统/客户端目录。", "本工具不注入 DLL，这一项应长期保持干净。"));
            else
                res.Add(new EnvFinding("mod.suspicious", "high", "客户端进程加载了可疑模块",
                    string.Join("；", suspicious.Take(6)) + (suspicious.Count > 6 ? $" …共 {suspicious.Count} 个" : ""),
                    "这些模块来自客户端/系统目录之外，属典型注入痕迹。确认是否为本工具或其他软件注入。"));
        }
        catch (Exception ex)
        {
            res.Add(new EnvFinding("mod.denied", "info", "无法读取客户端模块列表",
                ex.GetType().Name + "：" + ex.Message, "需要与客户端同权限（管理员）运行才能枚举模块。"));
        }
        finally { try { p.Dispose(); } catch { } }
        return res;
    }

    // ---------------- ④ 工具自身特征 ----------------

    private static List<EnvFinding> CheckToolSignatures()
    {
        var res = new List<EnvFinding>();
        try
        {
            var me = Process.GetCurrentProcess();
            string path = "";
            try { path = me.MainModule?.FileName ?? ""; } catch { }
            res.Add(new EnvFinding("tool.proc", "info", "本工具进程可被枚举",
                $"进程名={me.ProcessName}，路径={path}",
                "任何本机进程都能看到它。这是所有外挂类工具的共同特征，无法完全消除；降低驻留时间即可。"));
            res.Add(new EnvFinding("tool.title", "mid", "窗口标题含工具名",
                "主窗口标题为「天学网答案提取」",
                "若在意窗口被截图/录屏识别，可最小化到托盘运行（本项目已有托盘逻辑可复用）。"));
        }
        catch { }

        // 数据目录
        try
        {
            string dir = AppPaths.DataDir;
            if (Directory.Exists(dir))
            {
                var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
                long bytes = 0;
                foreach (var f in files) { try { bytes += new FileInfo(f).Length; } catch { } }
                res.Add(new EnvFinding("tool.data", files.Length > 0 ? "mid" : "info", "运行数据目录",
                    $"{dir} —— {files.Length} 个文件，{bytes / 1024.0 / 1024.0:0.0} MB",
                    "config.json / logs / keys.json 都是可被检测的文件痕迹。不需要排障时可清理日志（见下方按钮）。"));
            }
        }
        catch { }

        // 单实例互斥量
        try
        {
            using var m = Mutex.OpenExisting(AppPaths.SingleInstanceMutex);
            res.Add(new EnvFinding("tool.mutex", "info", "单实例互斥量存在",
                AppPaths.SingleInstanceMutex, "全局命名对象可被枚举；属低风险特征。"));
        }
        catch { }

        // 卸载注册表项
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var un = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                if (un == null) continue;
                foreach (var sub in un.GetSubKeyNames())
                {
                    using var k = un.OpenSubKey(sub);
                    string? name = k?.GetValue("DisplayName") as string;
                    if (name != null && name.Contains("天学网答案提取", StringComparison.Ordinal))
                    {
                        res.Add(new EnvFinding("tool.reg", "mid", "卸载表登记了本工具",
                            (hive == Registry.CurrentUser ? "HKCU" : "HKLM") + @"\...\Uninstall\" + sub + " → " + name,
                            "安装版会留这条记录；绿色版不会。属常规软件痕迹。"));
                        break;
                    }
                }
            }
            catch { }
        }
        return res;
    }

    // ---------------- ⑤ 页面侧痕迹 ----------------

    private static async Task<List<EnvFinding>> CheckPageAsync(CdpClient cdp)
    {
        var res = new List<EnvFinding>();
        const string js = @"(() => {
  const out = { ok: true };
  try { out.webdriver = navigator.webdriver === true; } catch (e) { out.webdriver = null; }
  try { out.focus = document.hasFocus(); } catch (e) { out.focus = null; }
  try { out.visibility = document.visibilityState || ''; } catch (e) { out.visibility = ''; }
  try {
    const names = ['__txw','__txwAudit','__cdp','__pw','__playwright','__puppeteer','__selenium','_phantom','callPhantom'];
    out.globals = names.filter(n => n in window);
  } catch (e) { out.globals = []; }
  try { out.langs = (navigator.languages || []).join(','); } catch (e) { out.langs = ''; }
  try { out.plugins = navigator.plugins ? navigator.plugins.length : -1; } catch (e) { out.plugins = -1; }
  return JSON.stringify(out);
})()";
        try
        {
            string json = await cdp.EvaluateStringAsync(js, 6000);
            using var d = JsonDocument.Parse(json);
            var r = d.RootElement;
            bool wd = r.TryGetProperty("webdriver", out var w) && w.ValueKind == JsonValueKind.True;
            bool focus = r.TryGetProperty("focus", out var f) && f.ValueKind == JsonValueKind.True;
            string vis = r.TryGetProperty("visibility", out var v) ? v.GetString() ?? "" : "";
            var globals = r.TryGetProperty("globals", out var g) && g.ValueKind == JsonValueKind.Array
                ? g.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s.Length > 0).ToList()
                : new List<string>();
            string langs = r.TryGetProperty("langs", out var l) ? l.GetString() ?? "" : "";

            if (wd)
                res.Add(new EnvFinding("page.webdriver", "high", "页面 navigator.webdriver 为 true",
                    "这是自动化框架最经典的指纹。", "本工具不应设置该值；若出现，检查是否有其他自动化框架同时接管了客户端。"));
            if (!focus)
                res.Add(new EnvFinding("page.focus", "mid", "作答时页面没有焦点",
                    "visibility=" + vis, "真人作答时窗口在前台。可切到客户端窗口再开始自动回答，或忽略此项（不影响功能）。"));
            if (globals.Count > 0)
                res.Add(new EnvFinding("page.globals", "high", "页面存在自动化框架遗留全局变量",
                    string.Join(", ", globals), "这些变量可被页面脚本直接探测。清理注入脚本或改用纯 CDP。"));
            if (langs.Length == 0)
                res.Add(new EnvFinding("page.langs", "info", "navigator.languages 为空",
                    "Electron 常见默认值。", "低风险，可在启动参数里补 --lang=zh-CN。"));
            if (res.Count == 0)
                res.Add(new EnvFinding("page.clean", "info", "页面侧未发现自动化指纹",
                    $"webdriver=false, focus={focus}, visibility={vis}", "保持现状即可。"));
        }
        catch (Exception ex)
        {
            res.Add(new EnvFinding("page.error", "info", "页面侧检查未完成",
                ex.GetType().Name + "：" + ex.Message, "通常是无工作帧/页面正在切换，下一轮重试即可。"));
        }
        return res;
    }

    // ---------------- ⑥ 作答节奏 ----------------

    private static List<EnvFinding> CheckCadence(IReadOnlyList<double> intervals)
    {
        var res = new List<EnvFinding>();
        if (intervals == null || intervals.Count < 6)
        {
            res.Add(new EnvFinding("cadence.na", "info", "作答节奏样本不足",
                $"目前 {intervals?.Count ?? 0} 个间隔，至少 6 个才有统计意义。", "继续答题后再自检。"));
            return res;
        }
        double mean = intervals.Average();
        double sd = Math.Sqrt(intervals.Select(x => (x - mean) * (x - mean)).Average());
        double cv = mean > 0 ? sd / mean : 0;
        if (mean < 350)
            res.Add(new EnvFinding("cadence.fast", "mid", "连续作答速度偏快",
                $"平均间隔 {mean:0}ms（{intervals.Count} 次）", "真人读题通常 ≥1 秒/题；建议把拟人化档位调到「常规」以上。"));
        if (cv < 0.15)
            res.Add(new EnvFinding("cadence.regular", "mid", "点击间隔过于规律",
                $"变异系数 {cv:0.00}（<0.15 即接近固定节拍）", "真人节奏的变异系数通常 >0.3；提高拟人化档位或允许更多犹豫。"));
        if (cv >= 0.15 && mean >= 350)
            res.Add(new EnvFinding("cadence.ok", "info", "作答节奏自然",
                $"平均 {mean:0}ms，变异系数 {cv:0.00}", "无需调整。"));
        return res;
    }

    // ---------------- 清理 ----------------

    /// <summary>只删本工具自己的日志（session*.log / bridge.log / startup_state.txt），返回 (文件数, 字节数)。</summary>
    public static (int Files, long Bytes) CleanTraceLogs()
    {
        int n = 0; long bytes = 0;
        var targets = new List<string>
        {
            Path.Combine(AppPaths.DataDir, "bridge.log"),
            Path.Combine(AppPaths.DataDir, "startup_state.txt"),
        };
        try
        {
            string logs = Path.Combine(AppPaths.DataDir, "logs");
            if (Directory.Exists(logs)) targets.AddRange(Directory.GetFiles(logs, "*", SearchOption.TopDirectoryOnly));
        }
        catch { }
        foreach (var f in targets.Distinct())
        {
            try
            {
                if (!File.Exists(f)) continue;
                bytes += new FileInfo(f).Length;
                File.Delete(f);
                n++;
            }
            catch { }
        }
        return (n, bytes);
    }

    // ---------------- 工具 ----------------

    private static string Shorten(string s) => s.Length <= 220 ? s : s[..220] + "…";

    /// <summary>运行外部命令并抓标准输出（隐藏窗口、带超时；失败返回空串，绝不抛）。</summary>
    private static string RunCapture(string exe, string args, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,      // 必须重定向并**读掉**，否则子进程写满 stderr 会阻塞
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            p.ErrorDataReceived += (_, __) => { };
            p.BeginErrorReadLine();
            string outp = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } }
            return outp;
        }
        catch { return ""; }
    }
}
