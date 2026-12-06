namespace CampusNetAuth.Tests;

/// <summary>
/// 门户恢复退避：公式与"可打断等待"。原来这两处埋在双层 while 里，
/// issue #1 的"wait=0 空转、永不认证"正是这种不可测的代码造成的。
/// </summary>
public static class BackoffTests
{
    /// <summary>首轮等待必须大于 0（回归：wait=0 富造成零延时死循环）。</summary>
    public static void FirstProbeWaitIsPositive()
    {
        var w = Backoff.ProbeWait(0, 60, 600);
        Assert.Equal(60.0, w, "首轮应等一个 offline_interval");
        Assert.True(w > 0, "首轮不得为 0");
    }

    /// <summary>按失败轮数线性放大（n+1 倍）。</summary>
    public static void ProbeWaitGrows()
    {
        Assert.Equal(60.0, Backoff.ProbeWait(0, 60, 600), "第 1 轮");
        Assert.Equal(120.0, Backoff.ProbeWait(1, 60, 600), "第 2 轮");
        Assert.Equal(180.0, Backoff.ProbeWait(2, 60, 600), "第 3 轮");
        Assert.Equal(240.0, Backoff.ProbeWait(3, 60, 600), "第 4 轮");
    }

    /// <summary>最多放大 10 轮，且不得超过 max_interval。</summary>
    public static void ProbeWaitIsCapped()
    {
        Assert.Equal(600.0, Backoff.ProbeWait(9, 60, 600), "第 10 轮刚好到上限");
        Assert.Equal(600.0, Backoff.ProbeWait(20, 60, 600), "超过 10 轮不再放大");
        Assert.Equal(300.0, Backoff.ProbeWait(9, 60, 300), "max 更小时以 max 为准");
        Assert.Equal(300.0, Backoff.ProbeWait(4, 60, 300), "第 5 轮就碰到 max");
    }

    /// <summary>异常输入（负数）当第 1 轮处理，不能返回 0 或负数。</summary>
    public static void ProbeWaitHandlesNegativeStreak()
    {
        Assert.Equal(60.0, Backoff.ProbeWait(-5, 60, 600), "负数按首轮处理");
        Assert.Equal(0.0, Backoff.ProbeWait(-5, 0, 600), "offline=0 时结果才是 0");
    }

    /// <summary>登录失败重试：retry×次数，首轮按 1 次计。</summary>
    public static void LoginWaitSemantics()
    {
        Assert.Equal(30.0, Backoff.LoginWait(0, 30, 600), "首轮按 1 次计");
        Assert.Equal(30.0, Backoff.LoginWait(1, 30, 600), "第 1 次失败");
        Assert.Equal(90.0, Backoff.LoginWait(3, 30, 600), "第 3 次失败");
        Assert.Equal(600.0, Backoff.LoginWait(40, 30, 600), "封顶 max_interval");
    }

    /// <summary>无人打断时睡满整段，且按 recheck 切片。</summary>
    public static void WaitCompletes()
    {
        var calls = 0;
        var (exit, slept) = Backoff.WaitWithSignals(10, 3,
            seg => { calls++; return null; },
            () => false);

        Assert.Equal(Backoff.Exit.Completed, exit, "应睡满");
        Assert.Equal(10.0, slept, "累计睡眠应等于 wait");
        Assert.Equal(4, calls, "10/3 应切成 4 段");
    }

    /// <summary>STOP 立即中断，不再等待剩余时间。</summary>
    public static void WaitStops()
    {
        var (exit, slept) = Backoff.WaitWithSignals(60, 5, _ => "STOP", () => false);
        Assert.Equal(Backoff.Exit.Stop, exit, "应报告 STOP");
        Assert.Equal(0.0, slept, "未睡任何一段");
    }

    /// <summary>CHECK 立即中断（用于"立即连接"这类显式请求）。</summary>
    public static void WaitChecks()
    {
        var calls = 0;
        var (exit, _) = Backoff.WaitWithSignals(60, 5, _ => { calls++; return "CHECK"; }, () => false);
        Assert.Equal(Backoff.Exit.Check, exit, "应报告 CHECK");
        Assert.Equal(1, calls, "只等了一段就退出");
    }

    /// <summary>探测拿到新结论时提前结束，不睡满。</summary>
    public static void WaitEndsEarlyOnProbe()
    {
        var probes = 0;
        var (exit, slept) = Backoff.WaitWithSignals(60, 10,
            _ => null,
            () => ++probes >= 2);

        Assert.Equal(Backoff.Exit.Probed, exit, "应报告探测提前结束");
        Assert.True(slept < 60, "不应睡满整段，实际 " + slept);
        Assert.Equal(20.0, slept, "第二段结束时累计 20s");
    }

    /// <summary>recheck 配成 0 时退化成整段等待，绝不能空转。</summary>
    public static void WaitWithZeroRecheckDoesNotSpin()
    {
        var calls = 0;
        var (exit, slept) = Backoff.WaitWithSignals(5, 0, _ => { calls++; return null; }, () => false);
        Assert.Equal(Backoff.Exit.Completed, exit, "应正常结束");
        Assert.Equal(5.0, slept, "一次睡满");
        Assert.Equal(1, calls, "只调用一次，不存在 seg=0 的空转");
    }
}
