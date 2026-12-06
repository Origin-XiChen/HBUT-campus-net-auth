namespace CampusNetAuth.Tests;

using System.Net.Http;
using System.Text.Json.Nodes;
using CampusNetAuth.App;

/// <summary>
/// 本地管理 API 的访问控制：Host 必须是回环、/api/* 必须带正确 token、根页必须带 ?token=。
/// 这一层是"网页/别的进程能替你登录"的唯一入口，必须真的打一遍 HTTP。
/// </summary>
public static class ApiAuthTests
{
    private static HttpClient NewHttp() =>
        new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(8) };

    private static ApiServer Start() => new(firstDeploy: false, foreignFiles: new List<string>());

    public static void RejectsMissingToken()
    {
        using var server = Start();
        server.Start();
        using var http = NewHttp();

        var r = http.GetAsync($"http://127.0.0.1:{server.Port}/api/config").Result;
        Assert.Equal(403, (int)r.StatusCode, "无 token 应 403");
    }

    public static void RejectsWrongToken()
    {
        using var server = Start();
        server.Start();
        using var http = NewHttp();
        var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/config");
        req.Headers.TryAddWithoutValidation("X-CNA-Token", "deadbeef");
        var r = http.Send(req);
        Assert.Equal(403, (int)r.StatusCode, "错误 token 应 403");
    }

    /// <summary>Host 头指向别的域名时一律拒绝：防 DNS rebinding 把本地服务暴露给网页。</summary>
    public static void RejectsForeignHost()
    {
        using var server = Start();
        server.Start();
        using var http = NewHttp();
        var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/config");
        req.Headers.Host = "evil.example.com";
        req.Headers.TryAddWithoutValidation("X-CNA-Token", server.Token);
        var r = http.Send(req);
        Assert.Equal(403, (int)r.StatusCode, "非回环 Host 应 403");
    }

    public static void AllowsAuthorizedRequest()
    {
        using var server = Start();
        server.Start();
        using var http = NewHttp();
        var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/config");
        req.Headers.TryAddWithoutValidation("X-CNA-Token", server.Token);
        var r = http.Send(req);
        Assert.Equal(200, (int)r.StatusCode, "正确 token 应放行");

        var body = JsonNode.Parse(r.Content.ReadAsStringAsync().Result) as JsonObject;
        Assert.True(body != null, "应返回 JSON");
        Assert.Equal(true, body!["ok"]!.GetValue<bool>(), "ok=true");
    }

    /// <summary>根页面（UI）也要 token，且 token 必须出现在页面 URL 里。</summary>
    public static void RootPageNeedsToken()
    {
        using var server = Start();
        server.Start();
        using var http = NewHttp();

        var denied = http.GetAsync($"http://127.0.0.1:{server.Port}/").Result;
        Assert.Equal(403, (int)denied.StatusCode, "根页无 token 应 403");

        var allowed = http.GetAsync($"http://127.0.0.1:{server.Port}/?token={server.Token}").Result;
        Assert.Equal(200, (int)allowed.StatusCode, "带 token 应放行");
        Assert.Contains("CampusNetAuth", allowed.Content.ReadAsStringAsync().Result, "应返回内嵌 UI");
        Assert.Contains("token=" + server.Token, server.Url, "URL 必须携带 token");
    }

    public static void UnknownPathIs404()
    {
        using var server = Start();
        server.Start();
        using var http = NewHttp();
        var r = http.GetAsync($"http://127.0.0.1:{server.Port}/foo").Result;
        Assert.Equal(404, (int)r.StatusCode, "未知路径应 404");
    }
}
