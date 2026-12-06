namespace CampusNetAuth.Tests;

using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

/// <summary>
/// 守护主循环的端到端节奏：离线退避 → 门户恢复清零 → 探测无结论继续退避 → STOP 优雅退出。
/// 这是 issue #1（"重新开机永远上不了网"）那一类死循环唯一的回归入口，所以必须跑真循环。
///
/// 隔离手段：守护端口用随机端口（CNA_SINGLETON_PORT 同机制），门户用假门户的可达性切换，
/// proxy_guard=off 保证不碰真实系统代理，detect_targets 置空让"探测无结论"可复现。
/// </summary>
public static class DaemonLoopTests
{
    private static string LogText()
    {
        try { return File.ReadAllText(AppInfo.LogPath); } catch { return ""; }
    }

    private static bool WaitFor(Func<bool> cond, int timeoutMs = 8000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (cond()) return true;
            Thread.Sleep(50);
        }
        return cond();
    }

    private static void ResetArtifacts()
    {
        foreach (var p in new[] { AppInfo.LogPath, AppInfo.DaemonPidPath })
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }

    public static void RecoversFromOfflineBackoff()
    {
        AppInfo.SingletonPort = FakePortal.FreePort();
        var portalPort = FakePortal.FreePort();
        ResetArtifacts();
        Assert.True(CredentialStore.Save("selftest-password"), "应能写入测试凭据");

        var cfg = new JsonObject
        {
            ["username"] = "1234567890",
            ["portal_host"] = "127.0.0.1",
            ["portal_port"] = portalPort,
            ["portal_base"] = "/eportal",
            ["service"] = "default",
            ["interval"] = 1,
            ["retry_interval"] = 1,
            ["max_interval"] = 4,
            ["offline_interval"] = 1,
            ["recheck_interval"] = 1,
            ["timeout"] = 1,
            ["probe_timeout"] = 1,
            ["verify_interval"] = 1,
            ["proxy_guard"] = "off",          // 不碰真实系统代理
            ["pin_pubkey"] = false,
            ["login_page_hints"] = new JsonObject(),
            ["detect_targets"] = new JsonArray(), // 探测永远无结论 → online=null
        };

        var exit = -1;
        var task = Task.Factory.StartNew(() => exit = Daemon.Run(cfg),
            TaskCreationOptions.LongRunning);
        try
        {
            Assert.True(WaitFor(() => LogText().Contains("守护启动")), "守护应启动");
            Assert.True(WaitFor(() => LogText().Contains("未检测到校园网门户")),
                "门户不可达时应进入静默等待");
            Assert.True(WaitFor(() => LogText().Contains("仍不在校园网")),
                "连续失败后应记录退避次数（不是零延时空转）");

            // 门户上线（同端口）：循环应发现恢复、清零退避并立即重试
            using var portal = new FakePortal(portalPort,
                (_, _) => new FakePortal.Reply(200, "<html>not a login page</html>"));
            Assert.True(WaitFor(() => LogText().Contains("校园网门户已恢复，重置检测退避")),
                "门户恢复应立即清零退避");

            // 门户可达但公网探测无结论：不得当成在线，失败计数应继续累加
            Assert.True(WaitFor(() => LogText().Contains("公网探测仍无结论")),
                "探测无结论时应继续退避，不能静默放行");

            using (var client = new TcpClient())
            {
                client.Connect("127.0.0.1", AppInfo.SingletonPort);
                var stream = client.GetStream();
                stream.ReadTimeout = 1000;
                stream.Write(Encoding.UTF8.GetBytes("STOP"));
                try { stream.Read(new byte[8], 0, 8); } catch { }
            }

            Assert.True(task.Wait(6000), "收到 STOP 应退出");
            Assert.Equal(0, exit, "正常退出码应为 0");
            Assert.False(File.Exists(AppInfo.DaemonPidPath), "退出应清理 pid 文件");
        }
        finally
        {
            if (!task.IsCompleted)
            {
                try { task.Wait(3000); } catch { }
            }
        }
    }
}
