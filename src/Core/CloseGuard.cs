namespace TxwExtract.Core;

/// <summary>
/// 关闭确认的判定与文案（**纯函数**，便于离线验证，不依赖 WinForms / 任何服务实例）。
///
/// 为什么要有这道确认（用户 2026-09-30 要求）：
///   抓包答案在本轮结束前**只存在内存里**（<see cref="BankService"/> 的「实时答案暂存区」）——
///   关得太快，在途的解析/并入就来不及落地。给一个确认键，用用户这点反应时间把收尾做完；
///   顺带避免误点关闭把正在跑的自动回答 / 无痕下载接管打断。
///
/// 只在"确实有关不掉的东西"时才需要确认（平时不打扰用户）：
///   ① 自动回答在跑；② 无痕下载接管在跑；③ 实时答案尚未并入题库。
/// </summary>
public static class CloseGuard
{
    public static (bool Need, string Msg) Build(bool autoRunning, bool mcRunning, int liveCount)
    {
        var parts = new List<string>();
        if (autoRunning) parts.Add("· 自动回答正在运行（关闭后停止）");
        if (mcRunning) parts.Add("· 无痕下载接管正在运行（关闭后还原 hosts）");
        if (liveCount > 0) parts.Add($"· 有 {liveCount} 条「实时答案」尚未并入题库（关闭时会自动并入）");
        if (parts.Count == 0) return (false, "");
        return (true, "确定要关闭「天学网答案提取」吗？\n\n" + string.Join("\n", parts)
                    + "\n\n点「是」会先完成上面的收尾再关闭。");
    }
}
