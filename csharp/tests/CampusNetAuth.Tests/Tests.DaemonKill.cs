namespace CampusNetAuth.Tests;

using System.Diagnostics;

/// <summary>
/// STOP 失效后的按 pid 强杀：唯一允许杀的是"exe 路径与本程序一致"的进程。
/// pid 会被系统复用，所以读不到路径时必须当作"不是我们的"。
/// </summary>
public static class DaemonKillTests
{
    private const string OurExe = @"C:\Apps\CampusNetAuth\CampusNetAuth.exe";

    /// <summary>路径匹配才结束，并回报"已结束"。</summary>
    public static void OwnPathIsKilled()
    {
        var killed = -1;
        var r = Daemon.KillDaemonByPid(
            4242, OurExe,
            pathOf: _ => OurExe,
            kill: pid => { killed = pid; return true; });

        Assert.True(r.Killed, "本程序路径应被结束");
        Assert.Equal(4242, killed, "应结束请求的那个 pid");
        Assert.Equal("", r.Reason, "成功时不该有原因");
    }

    /// <summary>路径不同（pid 复用）→ 绝不碰。</summary>
    public static void ForeignPathIsIgnored()
    {
        var killCalled = false;
        var r = Daemon.KillDaemonByPid(
            4242, OurExe,
            pathOf: _ => @"C:\Windows\System32\calc.exe",
            kill: _ => { killCalled = true; return true; });

        Assert.False(r.Killed, "无关进程不得被结束");
        Assert.False(killCalled, "不该调用结束逻辑");
        Assert.Contains("不属于本程序", r.Reason, "原因应可读");
    }

    /// <summary>读不到路径（权限不足 / 已退出）→ 保守放弃，这是本轮修掉的旧行为。</summary>
    public static void UnknownPathIsIgnored()
    {
        var killCalled = false;
        var r = Daemon.KillDaemonByPid(
            4242, OurExe,
            pathOf: _ => null,
            kill: _ => { killCalled = true; return true; });

        Assert.False(r.Killed, "读不到路径不得结束进程");
        Assert.False(killCalled, "不该调用结束逻辑");
        Assert.Contains("读不到进程路径", r.Reason, "原因应可读");
    }

    /// <summary>pid 文件为空 / 非数字时读出来是 0，不得做任何动作。</summary>
    public static void InvalidPidDoesNothing()
    {
        foreach (var pid in new[] { 0, -1 })
        {
            var r = Daemon.KillDaemonByPid(pid, OurExe, pathOf: _ => OurExe, kill: _ => true);
            Assert.False(r.Killed, $"pid={pid} 不应结束任何进程");
            Assert.Contains("pid", r.Reason, "原因应说明 pid 非法");
        }
    }

    /// <summary>查询路径本身抛异常时降级为"不是我们的"，不能崩。</summary>
    public static void PathLookupThrowsIsSafe()
    {
        var r = Daemon.KillDaemonByPid(4242, OurExe,
            pathOf: _ => throw new InvalidOperationException("denied"),
            kill: _ => true);
        Assert.False(r.Killed, "异常时不得结束进程");
        Assert.Contains("强制结束异常", r.Reason, "原因应说明异常类型来源");
    }

    /// <summary>结束失败（进程受保护等）要如实回报，而不是假装成功。</summary>
    public static void KillFailureIsReported()
    {
        var r = Daemon.KillDaemonByPid(4242, OurExe, pathOf: _ => OurExe, kill: _ => false);
        Assert.False(r.Killed, "结束失败不应报成功");
        Assert.Contains("强制结束失败", r.Reason, "原因应说明失败");
    }

    /// <summary>真进程：路径不符时它必须活着，路径相符时才被结束。</summary>
    public static void RealProcessOwnership()
    {
        using var child = Process.Start(new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        });
        Assert.True(child != null, "应能启动测试子进程");
        Thread.Sleep(300);
        var childPath = child!.MainModule?.FileName ?? "";
        Assert.True(childPath.Length > 0, "应能读到子进程路径");

        // 1) 声明别的 exe 是自己的路径 → 不杀
        var foreign = Daemon.KillDaemonByPid(child.Id, @"C:\Windows\System32\notepad.exe");
        Assert.False(foreign.Killed, "路径不符时不得结束");
        Assert.False(child.HasExited, "无关子进程应仍然存活");

        // 2) 声明子进程路径就是"本程序" → 结束
        var own = Daemon.KillDaemonByPid(child.Id, childPath);
        Assert.True(own.Killed, "路径相符时应结束");
        child.WaitForExit(5000);
        Assert.True(child.HasExited, "结束后子进程应退出");
    }

    /// <summary>pid 文件兼容旧的两行格式（首行是自身 pid）。</summary>
    public static void PidFileParsing()
    {
        var path = AppInfo.DaemonPidPath;
        File.WriteAllText(path, "1234\n5678");
        Assert.Equal(1234, Daemon.ReadPid(), "旧两行格式应读首行");

        File.WriteAllText(path, " 4321 \r\n");
        Assert.Equal(4321, Daemon.ReadPid(), "应容忍空白与 CRLF");

        File.WriteAllText(path, "not-a-pid");
        Assert.Equal(0, Daemon.ReadPid(), "非数字应返回 0");

        File.Delete(path);
        Assert.Equal(0, Daemon.ReadPid(), "文件缺失应返回 0");
    }
}
