namespace TxwExtract.Core;

/// <summary>
/// 课程目录变更监视（后端职责）。
///
/// 为什么在后端：课程是否「新到」本来就该由拥有文件系统与 baseline 的这一侧判定。
/// 旧版把 setInterval + mtimeMs 比对写在前端 JS 里，等于让界面自己定时驱动扫描、
/// 再算一遍后端已经算过的东西。现在反过来：本服务在线程池里周期扫描，发现变化后
/// 由 MainForm 通过 PostWebMessageAsString 主动推一个事件；前端只负责订阅并重新取一次
/// 数据用于渲染，不持有定时器、不比对时间、不判定「新」。
///
/// 与 ScanService.IsNew 的区别（两者语义不同，不要混用）：
///   IsNew      相对用户手动「设为基线」的 baseline.json —— 表示「这次要做的课」，没设基线时全部为 true；
///   NewIds     相对本服务启动那一刻的快照 —— 表示「监视期间刚到/被更新的课」。
/// 所以这里刻意不读 IsNew，而是自持一份快照。
/// </summary>
public sealed record CourseWatchChange(string Dir, DateTime At, int Count, List<string> NewIds);

public sealed class CourseWatchService : IDisposable
{
    private readonly object _gate = new();
    private System.Threading.Timer? _timer;
    private string _dir = "";
    private int _intervalMs = 12000;
    private Dictionary<string, long> _snap = new(StringComparer.Ordinal);
    private bool _primed;
    private bool _enabled;
    private int _busy;                 // 防重入：上一轮没扫完就不再叠加
    private long _generation;          // 每次 Start/Stop 递增：让在途的基线扫描结果作废
    private volatile bool _disposed;

    /// <summary>发现新到或被更新的课程时触发（在线程池线程上，订阅方负责切回 UI 线程）。</summary>
    public event Action<CourseWatchChange>? Changed;

    public bool Enabled { get { lock (_gate) return _enabled; } }
    public string Dir { get { lock (_gate) return _dir; } }
    public int IntervalMs { get { lock (_gate) return _intervalMs; } }

    /// <summary>开启/重设监视。第一次先建立基线快照，不把已有课程误报成「新到」。</summary>
    public void Start(string dir, int intervalMs)
    {
        if (_disposed) return;
        dir ??= "";
        int ms;
        long gen;
        lock (_gate)
        {
            _dir = dir;
            _intervalMs = Math.Clamp(intervalMs <= 0 ? 12000 : intervalMs, 5000, 600000);
            ms = _intervalMs;
            _snap = new Dictionary<string, long>(StringComparer.Ordinal);
            _primed = false;
            _enabled = true;
            gen = ++_generation;
            _timer?.Dispose();
            _timer = new System.Threading.Timer(Tick, null, ms, ms);
        }
        // 基线扫描放线程池：启动恢复监视是在 UI 线程上调 Start，同步扫目录会卡住首帧。
        // 定时器首轮在 ms 之后，基线在那之前建好即可；没建好也只是本轮不报「新到」，不会误报。
        System.Threading.ThreadPool.QueueUserWorkItem(_ => Prime(gen));
        LogFiles.Session($"watch | 已开启：{dir} · 每 {ms} ms");
    }

    public void Stop()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            _enabled = false;
            _primed = false;
            _generation++;              // 作废在途的基线扫描结果
            _snap = new Dictionary<string, long>(StringComparer.Ordinal);
        }
    }

    private void Prime(long gen)
    {
        string dir = Dir;
        try
        {
            var r = ScanService.Scan(dir);
            var snap = Snapshot(r.Courses);
            lock (_gate)
            {
                // 扫描期间被 Stop / 换目录重开 → 旧结果作废，别拿旧快照覆盖新基线。
                // _primed 也要挡：若这次基线扫得比首轮 Tick 还慢，Tick 已经用更新的数据建好快照，
                // 此刻再写回 t=0 的旧结果，下一轮就会把启动前就存在的课全报成「新到」。
                if (_disposed || !_enabled || _generation != gen || _primed) return;
                _snap = snap;
                _primed = true;
            }
            LogFiles.Session($"watch | 基线快照 {snap.Count} 门课程");
        }
        catch (Exception e) { LogFiles.Session("watch | 建立基线失败：" + e.Message); }
    }

    private static Dictionary<string, long> Snapshot(List<CourseInfo> courses)
    {
        var d = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var c in courses) d[c.Id] = c.MtimeMs;   // 不用 ToDictionary：目录里出现重名 id 时不该抛
        return d;
    }

    private void Tick(object? _)
    {
        if (_disposed || Interlocked.Exchange(ref _busy, 1) != 0) return;
        try
        {
            string dir = Dir;
            // 目录暂时不可读（客户端正在下载 / 网盘同步回退 / 盘符掉线）时**保留原快照**跳过本轮。
            // 否则会把「读不到」误记成「课程全没了」，等目录回来又误报成「全部新到」。
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;

            var r = ScanService.Scan(dir);
            var now = Snapshot(r.Courses);
            bool primed;
            Dictionary<string, long> prev;
            lock (_gate) { prev = _snap; primed = _primed && Enabled; }

            var newIds = new List<string>();
            if (primed)
                foreach (var kv in now)
                    if (!prev.TryGetValue(kv.Key, out var old) || kv.Value > old) newIds.Add(kv.Key);

            lock (_gate) { _snap = now; _primed = true; }

            if (primed && newIds.Count > 0)
            {
                LogFiles.Session($"watch | 发现 {newIds.Count} 门新到/更新课程");
                Changed?.Invoke(new CourseWatchChange(dir, DateTime.Now, r.Courses.Count, newIds));
            }
        }
        catch (Exception e) { LogFiles.Session("watch | 扫描异常：" + e.Message); }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
