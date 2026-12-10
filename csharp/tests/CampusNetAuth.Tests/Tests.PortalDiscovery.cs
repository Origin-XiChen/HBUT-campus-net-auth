namespace CampusNetAuth.Tests;

using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;

/// <summary>
/// 门户发现与凭据提交门槛：用 127.0.0.1 上的假门户跑真实 HTTP 路径，全程离线。
/// 重点是"什么时候**不**提交凭据"——跨主机重定向、无 query、缺加密字段都必须拦住。
/// </summary>
public static class PortalDiscoveryTests
{
    private static JsonObject Cfg(int port, bool pin = false) => new()
    {
        ["portal_host"] = "127.0.0.1",
        ["portal_port"] = port,
        ["portal_base"] = "/eportal",
        ["timeout"] = 2,
        ["probe_timeout"] = 1,
        ["pin_pubkey"] = pin,
        ["login_page_hints"] = new JsonObject(),
        ["detect_targets"] = new JsonArray(),
    };

    private static string LoginHtml(string encrypt = "true", bool withKeys = true) =>
        "<html><body><form action=\"index.jsp\" method=\"post\">" +
        "<input id=\"userId\" name=\"userId\" value=\"\">" +
        "<input id=\"pwd\" name=\"pwd\" value=\"\">" +
        $"<input id=\"passwordEncrypt\" name=\"passwordEncrypt\" value=\"{encrypt}\">" +
        (withKeys
            ? $"<input id=\"publicKeyExponent\" name=\"publicKeyExponent\" value=\"{RsaGoldenTests.Exp}\">" +
              $"<input id=\"publicKeyModulus\" name=\"publicKeyModulus\" value=\"{RsaGoldenTests.Mod}\">"
            : "") +
        "</form></body></html>";

    private static int ClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>
    /// 清空状态。**不用 File.Delete**：工作区里的删除在沙箱中可能不生效，
    /// 上一轮的 portal_pubkey_fp 会被带进来造成假失败（pinning/登录用例都踩过）。
    /// </summary>
    private static void ResetState() => State.Save(new System.Text.Json.Nodes.JsonObject());

    /// <summary>优先跟随门户当次给的 302 位置（比猜三个备用路径更准）。</summary>
    public static void FollowsRedirectFirst()
    {
        using var portal = new FakePortal((method, path) => path switch
        {
            "/" => new FakePortal.Reply(302, Location: "/eportal/index.jsp?mac=aabbccddee01"),
            var p when p.StartsWith("/eportal/index.jsp") => new FakePortal.Reply(200, LoginHtml()),
            _ => null,
        });
        var client = new PortalClient(Cfg(portal.Port));

        var (url, html) = client.DiscoverLoginPage(((bool?)false, (string?)null));
        Assert.True(url != null && url.Contains("index.jsp"), "应跟随重定向定位登录页");
        Assert.True(html != null && html.Contains("publicKeyExponent"), "应取到登录页正文");
    }

    /// <summary>门户把重定向指到别的站点时必须丢弃：凭据只能发给配置的门户。</summary>
    public static void RejectsCrossHostRedirect()
    {
        using var portal = new FakePortal((method, path) => path == "/"
            ? new FakePortal.Reply(302, Location: "http://evil.example.com/eportal/index.jsp?mac=1")
            : null);
        var client = new PortalClient(Cfg(portal.Port));

        var (url, _) = client.DiscoverLoginPage(((bool?)false, (string?)null));
        Assert.IsNull(url, "跨主机重定向不得被采用");
    }

    /// <summary>没有重定向时按备用路径找（/eportal/index.jsp）。</summary>
    public static void FallsBackToKnownPaths()
    {
        using var portal = new FakePortal((method, path) => path switch
        {
            "/" => new FakePortal.Reply(200, "<html>nothing here</html>"),
            "/eportal/index.jsp" => new FakePortal.Reply(200, LoginHtml()),
            _ => null,
        });
        var client = new PortalClient(Cfg(portal.Port));

        var (url, html) = client.DiscoverLoginPage(((bool?)false, (string?)null));
        Assert.True(url != null && url.EndsWith("/eportal/index.jsp"), "应命中备用路径");
        Assert.True(html != null, "应返回正文");
    }

    /// <summary>哪都拿不到登录页时返回 null —— 调用方据此拒绝提交凭据。</summary>
    public static void ReturnsNullWhenNoLoginPage()
    {
        using var portal = new FakePortal((method, path) =>
            new FakePortal.Reply(200, "<html>welcome</html>"));
        var client = new PortalClient(Cfg(portal.Port));

        var (url, html) = client.DiscoverLoginPage(((bool?)false, (string?)null));
        Assert.IsNull(url, "无登录页应返回 null");
        Assert.IsNull(html, "无登录页应返回 null");
    }

    /// <summary>已在线时不该再为找登录页浪费请求。</summary>
    public static void SkipsWhenAlreadyOnline()
    {
        using var portal = new FakePortal((method, path) => new FakePortal.Reply(200, LoginHtml()));
        var client = new PortalClient(Cfg(portal.Port));

        var (url, _) = client.DiscoverLoginPage(((bool?)true, (string?)null));
        Assert.IsNull(url, "已在线应直接返回");
        Assert.Equal(0, portal.Hits.Count, "已在线不应再打门户");
    }

    /// <summary>登录页没有 queryString 时不算可用页（拿不到 mac 就无法正确加密密码）。</summary>
    public static void RejectsLoginPageWithoutQuery()
    {
        using var portal = new FakePortal((method, path) => path switch
        {
            "/" => new FakePortal.Reply(302, Location: "/eportal/index.jsp"),
            "/eportal/index.jsp" => new FakePortal.Reply(200, LoginHtml()),
            _ => null,
        });
        var client = new PortalClient(Cfg(portal.Port));

        var (online, page) = client.CheckAuthentication();
        Assert.IsNull(online, "证据不足应返回 unknown");
        Assert.IsNull(page, "无 query 的登录页不得被当作可提交页");
    }

    /// <summary>声明要加密却没给公钥字段 → 拒绝（否则会把明文密码发出去）。</summary>
    public static void RejectsEncryptedPageWithoutKeys()
    {
        using var portal = new FakePortal((method, path) => path switch
        {
            "/" => new FakePortal.Reply(302, Location: "/eportal/index.jsp?mac=aabbccddee01"),
            var p when p.StartsWith("/eportal/index.jsp") =>
                new FakePortal.Reply(200, LoginHtml("true", withKeys: false)),
            _ => null,
        });
        var client = new PortalClient(Cfg(portal.Port));

        var (online, page) = client.CheckAuthentication();
        Assert.IsNull(online, "证据不足应返回 unknown");
        Assert.IsNull(page, "缺公钥字段的加密页不得被接受");
    }

    /// <summary>完整的加密登录页应被接受为"可提交"，且带回当次 URL。</summary>
    public static void AcceptsCompleteEncryptedPage()
    {
        using var portal = new FakePortal((method, path) => path switch
        {
            "/" => new FakePortal.Reply(302, Location: "/eportal/index.jsp?mac=aabbccddee01"),
            var p when p.StartsWith("/eportal/index.jsp") => new FakePortal.Reply(200, LoginHtml()),
            _ => null,
        });
        var client = new PortalClient(Cfg(portal.Port));

        var (online, page) = client.CheckAuthentication();
        Assert.Equal((bool?)false, online, "应为未认证");
        Assert.True(page != null, "应带回登录页");
        Assert.Contains("mac=aabbccddee01", page!.Value.Url, "URL 应保留当次 queryString");
    }

    // ---------- 公钥 pinning（TOFU） ----------

    /// <summary>已 pin 但门户指纹变了 → 拒绝发送凭据（防中间人）。</summary>
    public static void PinningRejectsChangedFingerprint()
    {
        ResetState();
        State.Save(new JsonObject { ["portal_pubkey_fp"] = "deadbeef" });
        var port = ClosedPort();
        var client = new PortalClient(Cfg(port, pin: true));
        var page = ($"http://127.0.0.1:{port}/eportal/index.jsp?mac=aabbccddee01", LoginHtml());

        var res = client.Login("1234567890", "p@ss", null, page);
        Assert.Equal("fail", res.GetString("result"), "应拒绝登录");
        Assert.Contains("公钥", res.GetString("message"), "应给出公钥校验失败原因");
    }

    /// <summary>已 pin 但门户突然不要求加密 → 也拒绝（可能是降级攻击）。</summary>
    public static void PinningRejectsSuddenPlaintext()
    {
        ResetState();
        State.Save(new JsonObject { ["portal_pubkey_fp"] = "deadbeef" });
        var port = ClosedPort();
        var client = new PortalClient(Cfg(port, pin: true));
        var page = ($"http://127.0.0.1:{port}/eportal/index.jsp?mac=aabbccddee01", LoginHtml("false"));

        var res = client.Login("1234567890", "p@ss", null, page);
        Assert.Equal("fail", res.GetString("result"), "应拒绝登录");
        Assert.Contains("未启用加密", res.GetString("message"), "应说明加密被关闭");
    }

    /// <summary>关掉 pin_pubkey 后不再拦（给学校换密钥留出口）。</summary>
    public static void PinningCanBeDisabled()
    {
        ResetState();
        State.Save(new JsonObject { ["portal_pubkey_fp"] = "deadbeef" });
        var port = ClosedPort();
        var client = new PortalClient(Cfg(port, pin: false));
        var page = ($"http://127.0.0.1:{port}/eportal/index.jsp?mac=aabbccddee01", LoginHtml("false"));

        var res = client.Login("1234567890", "p@ss", null, page);
        Assert.DoesNotContain("公钥", res.GetString("message"), "关闭 pinning 后不应报公钥错误");
    }

    /// <summary>首次成功登录要把指纹落进 state.json（TOFU 的锚点）。</summary>
    public static void PinningAnchorsOnFirstSuccess()
    {
        ResetState();
        using var portal = new FakePortal((method, path) => path.Contains("method=login")
            ? new FakePortal.Reply(200, "{\"result\":\"success\",\"userIndex\":\"u1\"}")
            : null);
        var client = new PortalClient(Cfg(portal.Port, pin: true));
        var url = $"http://127.0.0.1:{portal.Port}/eportal/index.jsp?mac=aabbccddee01";

        var res = client.Login("1234567890", "p@ss", "default", (url, LoginHtml()));
        Assert.Equal("success", res.GetString("result"), "登录应成功");

        var fp = State.Load().GetString("portal_pubkey_fp");
        Assert.Equal(64, fp.Length, "应记录 64 位 sha256 指纹");
    }

    /// <summary>已有锚点时不应被同一页面改写（避免可疑页面顺手换掉指纹）。</summary>
    public static void PinningKeepsExistingAnchor()
    {
        ResetState();
        const string pinned = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        State.Save(new JsonObject { ["portal_pubkey_fp"] = pinned });
        using var portal = new FakePortal((method, path) => path.Contains("method=login")
            ? new FakePortal.Reply(200, "{\"result\":\"success\",\"userIndex\":\"u1\"}")
            : null);
        var client = new PortalClient(Cfg(portal.Port, pin: true));
        var url = $"http://127.0.0.1:{portal.Port}/eportal/index.jsp?mac=aabbccddee01";

        // 指纹与页面不一致 → 直接拒绝，锚点保持不变
        var res = client.Login("1234567890", "p@ss", "default", (url, LoginHtml()));
        Assert.Equal("fail", res.GetString("result"), "指纹不符应拒绝");
        Assert.Equal(pinned, State.Load().GetString("portal_pubkey_fp"), "锚点不得被改动");
    }
}
