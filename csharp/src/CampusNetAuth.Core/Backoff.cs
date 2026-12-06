namespace CampusNetAuth;

/// <summary>
/// 守护的退避节奏与可打断等待。
/// 抽成纯函数是因为这些公式原本埋在两层 while 里（还重复了两遍），一行都测不到。
/// </summary>
public static class Backoff
{
    /// <summary>
    /// 门户不可达 / 公网探测无结论：第 n 轮（从 0 计）等 offline×(n+1)，
    /// 最多放大到 10 轮，且不超过 max。首轮必须是正数——历史上 wait=0 造成过空转死循环。
    /// </summary>
    public static double ProbeWait(int failStreak, int offlineInterval, int maxInterval)
        => Math.Min((double)offlineInterval * Math.Min(Math.Max(failStreak, 0) + 1, 10), maxInterval);

    /// <summary>登录失败后的重试间隔：retry×次数（首轮按 1 次计），不超过 max。</summary>
    public static double LoginWait(int failStreak, int retryInterval, int maxInterval)
        => Math.Min((double)retryInterval * Math.Max(failStreak, 1), maxInterval);

    /// <summary>退避等待的结束原因。</summary>
    public enum Exit
    {
        /// <summary>睡满，正常继续。</summary>
        Completed,
        /// <summary>收到 STOP。</summary>
        Stop,
        /// <summary>收到 CHECK，立即复核。</summary>
        Check,
        /// <summary>探测拿到了新结论，提前结束。</summary>
        Probed,
    }

    /// <summary>
    /// 可被 STOP/CHECK 打断、也能被探测结果提前结束的分段等待。
    /// waitFn 返回收到的信号文本（"STOP" / "CHECK" / 其他），probe 返回"是否已拿到新结论"。
    /// recheck 非正时退化成整段等待，避免 seg=0 的空转。
    /// </summary>
    public static (Exit Exit, double Slept) WaitWithSignals(
        double wait, double recheck, Func<double, string?> waitFn, Func<bool> probe)
    {
        var slept = 0.0;
        var segment = recheck > 0 ? recheck : wait;
        while (slept < wait)
        {
            var seg = Math.Min(segment, wait - slept);
            if (seg <= 0) break;
            var signal = waitFn(seg);
            if (string.Equals(signal, "STOP", StringComparison.Ordinal)) return (Exit.Stop, slept);
            if (string.Equals(signal, "CHECK", StringComparison.Ordinal)) return (Exit.Check, slept);
            slept += seg;
            if (probe()) return (Exit.Probed, slept);
        }
        return (Exit.Completed, slept);
    }
}
