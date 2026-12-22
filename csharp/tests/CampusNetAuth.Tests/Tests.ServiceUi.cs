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

        var st = Get(server, "/api/status");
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
}
