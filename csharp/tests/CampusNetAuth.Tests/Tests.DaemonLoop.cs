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
        // 本机若真装了服务并正在跑，47667 归服务所有，无法在这里模拟"用户态守护"。
        // CI 上没有服务，用例照常执行；本地跑请先 service stop。
        if (ServiceControl.IsInstalled() && ServiceControl.IsRunning())
        {
            Console.WriteLine("       [SKIP] 本机系统服务正在运行，跳过守护级用例（CI 无服务，照常跑）");
            return;
        }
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
            Assert.False(Daemon.IsRunning(), "守护退出后不应再监听控制端口");
        }
        finally
        {
            if (!task.IsCompleted)
            {
                try { task.Wait(3000); } catch { }
            }
        }
    }

    /// <summary>
    /// 残留会话自愈：门户登录返回 success，但会话并未建立（探测仍判未认证）。
    /// 守护必须主动下线清残留再重试，而不是把"登录成功"当成已联网。
    /// </summary>
    public static void StaleSessionRecovery()
    {
        AppInfo.SingletonPort = FakePortal.FreePort();
        var portalPort = FakePortal.FreePort();
        // 本机若真装了服务并正在跑，47667 归服务所有，无法在这里模拟"用户态守护"。
        // CI 上没有服务，用例照常执行；本地跑请先 service stop。
        if (ServiceControl.IsInstalled() && ServiceControl.IsRunning())
        {
            Console.WriteLine("       [SKIP] 本机系统服务正在运行，跳过守护级用例（CI 无服务，照常跑）");
            return;
        }
        ResetArtifacts();
        Assert.True(CredentialStore.Save("selftest-password"), "应能写入测试凭据");

        var page = "<html><body><form action=\"index.jsp\" method=\"post\">" +
                   "<input id=\"pwd\" name=\"pwd\" value=\"\">" +
                   "<input id=\"passwordEncrypt\" name=\"passwordEncrypt\" value=\"true\">" +
                   $"<input id=\"publicKeyExponent\" name=\"publicKeyExponent\" value=\"{RsaGoldenTests.Exp}\">" +
                   $"<input id=\"publicKeyModulus\" name=\"publicKeyModulus\" value=\"{RsaGoldenTests.Mod}\">" +
                   "</form></body></html>";

        using var portal = new FakePortal(portalPort, (method, path) =>
        {
            if (path == "/probe") return new FakePortal.Reply(200, "<html>eportal</html>");
            if (path == "/")
                return new FakePortal.Reply(302, Location: "/eportal/index.jsp?mac=aabbccddee01");
            if (path.Contains("method=login")) return new FakePortal.Reply(200, "{\"result\":\"success\"}");
            if (path.Contains("method=logout")) return new FakePortal.Reply(200, "{\"result\":\"success\"}");
            if (path.StartsWith("/eportal/index.jsp")) return new FakePortal.Reply(200, page);
            return null;
        });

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
            ["proxy_guard"] = "off",
            ["pin_pubkey"] = false,
            ["login_page_hints"] = new JsonObject(),
            // 探测目标指向假门户：返回 200 且正文含 eportal → 判定"未认证"而不是"在线"
            ["detect_targets"] = new JsonArray(new JsonObject
            {
                ["host"] = "127.0.0.1",
                ["port"] = portalPort,
                ["path"] = "/probe",
            }),
        };

        var exit = -1;
        var task = Task.Factory.StartNew(() => exit = Daemon.Run(cfg),
            TaskCreationOptions.LongRunning);
        try
        {
            Assert.True(WaitFor(() => LogText().Contains("登录成功")), "假门户应让登录返回成功");
            Assert.True(WaitFor(() => LogText().Contains("登录后复核未通过")),
                "登录成功但会话未建立时应识别为残留会话");
            Assert.True(WaitFor(() => LogText().Contains("主动下线")),
                "应主动下线清理残留会话后再重试");

            // 立刻 STOP：避免跑到第 3 轮触发系统通知
            using (var client = new TcpClient())
            {
                client.Connect("127.0.0.1", AppInfo.SingletonPort);
                var stream = client.GetStream();
                stream.ReadTimeout = 1000;
                stream.Write(Encoding.UTF8.GetBytes("STOP"));
                try { stream.Read(new byte[8], 0, 8); } catch { }
            }
            Assert.True(task.Wait(6000), "收到 STOP 应退出");
            Assert.Equal(0, exit, "退出码应为 0");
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
