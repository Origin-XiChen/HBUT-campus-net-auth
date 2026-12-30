namespace CampusNetAuth.Tests;

using System.Net.Http;
using System.Text.Json.Nodes;
using CampusNetAuth.App;

/// <summary>
/// 界面新增的「开机认证」页与「运行状况」卡片依赖两个只读接口：
/// `/api/service/status`（决定显示大按钮还是仪表盘）与 `/api/status` 里的 stats。
/// </summary>
public static class ServiceUiTests
{
    private static HttpClient Client() =>
        new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(8) };

    private static bool WaitFor(Func<bool> check, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (check()) return true;
            Thread.Sleep(25);
        }
        return check();
    }

    internal static JsonObject Get(ApiServer server, string path, string? body = null)
    {
        using var req = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, $"http://127.0.0.1:{server.Port}{path}");
        if (body != null) req.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        req.Headers.TryAddWithoutValidation("X-CNA-Token", server.Token);
        using var http = Client();
        var text = http.Send(req).Content.ReadAsStringAsync().Result;
        return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
    }

    /// <summary>本版本还没带服务组件：必须明确回 not_installed + supported=false。</summary>
    public static void ServiceStatusIsNotInstalled()
    {
        using var server = new ApiServer(firstDeploy: false, foreignFiles: new List<string>());
        server.Start();

        var r = Get(server, "/api/service/status");
        // 开发机可能真装了服务（锁屏测试），只校验接口如实反映真实状态
        Assert.Equal(ServiceControl.IsInstalled() ? "installed" : "not_installed",
            r["state"]?.GetValue<string>() ?? "", "state 应与真实安装状态一致");
        if (ServiceControl.IsInstalled())
        {
            // 已装服务的机器：即便在正式版也必须继续开放（否则升级后被锁在门外）
            Assert.True(r["supported"]?.GetValue<bool>() ?? false, "已装服务时不应被开关挡住");
        }
        else
        {
            Assert.False(r["supported"]?.GetValue<bool>() ?? true, "未装服务时不应开放");
            Assert.Contains("实验性", r["reason"]?.GetValue<string>() ?? "", "应说明为何没有开放");
        }
    }

    /// <summary>安装/卸载/重启在组件缺失时都必须"如实失败"，不能假装成功。</summary>
    public static void ServiceActionsFailHonestly()
    {
        Assert.False(ServiceControl.IsInstalled());
        Assert.False(AppInfo.Version.Contains('-'), "预发布版本需模拟关闭服务权限后再测试");
        Assert.False(Config.Load().GetBool("experimental_service"));

        using var server = new ApiServer(firstDeploy: false, foreignFiles: new List<string>());
        server.Start();
        using var http = Client();

        foreach (var path in new[] { "/api/service/install", "/api/service/uninstall", "/api/service/restart" })
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{server.Port}{path}")
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("X-CNA-Token", server.Token);
            var r = JsonNode.Parse(http.Send(req).Content.ReadAsStringAsync().Result) as JsonObject;
            Assert.False(r?["ok"]?.GetValue<bool>() ?? true, path + " 不应报成功");
            // 自检宿主是稳定版本号且没开实验性开关，接口应拒绝；提权不在自检里触发
            Assert.Contains("实验性",
                r?["message"]?.GetValue<string>() ?? "", path + " 应给出可读原因");
        }
    }

    internal static JsonObject LoopbackConfig(int port)
    {
        var cfg = Config.Defaults();
        cfg["portal_host"] = "127.0.0.1";
        cfg["portal_port"] = port;
        cfg["proxy_guard"] = "off";
        cfg["detect_targets"] = new JsonArray(new JsonObject { ["host"] = "127.0.0.1", ["port"] = port, ["path"] = "/probe" });
        return cfg;
    }

    public static void StatusExposesStats()
    {
        using var portal = new FakePortal((_, path) => new FakePortal.Reply(200,
            path.Contains("method=getOnlineUserInfo")
                ? "{\"userIndex\":\"test-session\",\"service\":\"LT\",\"userIp\":\"127.0.0.1\",\"extra\":true}"
                : "online"));
        Assert.True(Config.Save(LoopbackConfig(portal.Port)));
        AuthGate.Mark(AuthGate.User);
        State.Update(new JsonObject { ["userIndex"] = "test-session" });
        using var server = new ApiServer(firstDeploy: false, foreignFiles: new List<string>());
        server.Start();

        JsonObject? st = null;
        Assert.True(WaitFor(() =>
        {
            st = Get(server, "/api/status");
            return st["online"]?.GetValue<bool>() == true;
        }), "后台探测最终应报告在线");
        Assert.False(st!["probe_pending"]?.GetValue<bool>() ?? true);
        Assert.True(st["stats"] is JsonObject,
            "status 应包含 stats 对象；error=" + (st["error"]?.ToString() ?? ""));
        Assert.True(st["events"] is JsonArray, "status 仍应包含 events（仪表盘复用）");
        Assert.Equal("user", st.GetString("auth_owner"));
        Assert.True(st.GetInt64("auth_at") > 0);
        Assert.Equal("LT", st.GetObject("info")?.GetString("service"));
        Assert.Equal(2, st.GetObject("info")?.Count);
        Assert.DoesNotContain("test-session", st.ToJsonString());
        Assert.Equal(typeof(ApiServer).Assembly.GetName().Version!.ToString(3), st.GetString("app_version").Split('-')[0]);
    }

    public static void LogScopesAreSeparated()
    {
        var originalLog = File.Exists(AppInfo.LogPath) ? File.ReadAllText(AppInfo.LogPath) : null;
        var originalServicePath = Path.Combine(AppInfo.ServiceDataDir, "campusnet.log");
        var originalService = File.Exists(originalServicePath) ? File.ReadAllText(originalServicePath) : null;
        try
        {
            File.WriteAllText(AppInfo.LogPath, "USER_SCOPE_MARKER");
            Directory.CreateDirectory(AppInfo.ServiceDataDir);
            File.WriteAllText(originalServicePath, "SERVICE_SCOPE_MARKER");
            using var server = new ApiServer(false, []);
            server.Start();
            var user = Get(server, "/api/log?scope=user");
            var service = Get(server, "/api/log?scope=service");
            Assert.Contains("USER_SCOPE_MARKER", user.GetString("text"));
            Assert.DoesNotContain("SERVICE_SCOPE_MARKER", user.GetString("text"));
            Assert.Contains("SERVICE_SCOPE_MARKER", service.GetString("text"));
            Assert.DoesNotContain("USER_SCOPE_MARKER", service.GetString("text"));
            var invalid = Get(server, "/api/log?scope=other");
            Assert.False(invalid.GetBool("ok"));
        }
        finally
        {
            if (originalLog == null) File.Delete(AppInfo.LogPath);
            else File.WriteAllText(AppInfo.LogPath, originalLog);
            if (originalService == null) File.Delete(originalServicePath);
            else File.WriteAllText(originalServicePath, originalService);
        }
    }

    public static void SlowProbeDoesNotBlockStatus()
    {
        var calls = 0;
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Assert.True(Config.Save(LoopbackConfig(FakePortal.FreePort())));
        using var server = new ApiServer(false, [])
        {
            ProbeOverride = () =>
            {
                Interlocked.Increment(ref calls);
                started.Set();
                if (!release.Wait(5000)) throw new TimeoutException("探测闸门未释放");
                return (true, new JsonObject(), null);
            },
        };
        server.Start();

        var startedAt = Environment.TickCount64;
        try
        {
            var first = Get(server, "/api/status");
            var elapsed = Environment.TickCount64 - startedAt;
            Assert.True(elapsed < 900, "网络探测不应阻塞状态响应，实际 " + elapsed + "ms");
            Assert.True(first.GetBool("probe_pending"), "探测尚未结束时应明确返回 pending");
            Assert.True(started.IsSet, "后台探测应已启动");
            Assert.False(release.IsSet, "状态响应返回时网络探测仍应在等待");
            var overlap = Get(server, "/api/status");
            Assert.True(overlap.GetBool("probe_pending"), "等待中的状态应复用同一探测");
            Assert.Equal(1, Volatile.Read(ref calls), "连续刷新不得启动第二组并行探测");
        }
        finally { release.Set(); }
        Assert.True(WaitFor(() => Get(server, "/api/status")["online"]?.GetValue<bool>() == true, 1500),
            "探测完成后应发布结果");
    }
}
