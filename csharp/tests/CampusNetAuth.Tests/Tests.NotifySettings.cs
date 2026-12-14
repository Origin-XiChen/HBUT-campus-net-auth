namespace CampusNetAuth.Tests;

using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using CampusNetAuth.App;

/// <summary>
/// 通知管理：配置里的 notify 开关（总开关 + 四类主题），以及"通知测试"不受限制的约定。
/// 判定发生在 Notify.Allows，守护进程与界面进程共用同一份 config.json。
/// </summary>
public static class NotifySettingsTests
{
    private static void WriteConfig(JsonObject? notify)
    {
        var cfg = Config.Defaults();
        if (notify != null) cfg["notify"] = notify;
        Config.Save(Config.Sanitize(cfg));
    }

    private static void CleanConfig()
    {
        try { if (File.Exists(AppInfo.ConfigPath)) File.Delete(AppInfo.ConfigPath); } catch { }
    }

    /// <summary>没配置过时默认全部提醒都开。</summary>
    public static void DefaultsAllowAll()
    {
        CleanConfig();
        Assert.True(Notify.Allows(NotifyTopics.AuthOk), "默认放行认证成功");
        Assert.True(Notify.Allows(NotifyTopics.AuthError), "默认放行认证异常");
        Assert.True(Notify.Allows(NotifyTopics.Update), "默认放行版本更新");
        Assert.True(Notify.Allows(NotifyTopics.Maintenance), "默认放行维护提示");
        CleanConfig();
    }

    /// <summary>总开关关闭：除「通知测试」外全部静音（否则关掉后就无法验证通道）。</summary>
    public static void MasterSwitchSilencesAllButTest()
    {
        WriteConfig(new JsonObject
        {
            ["enabled"] = false,
            ["auth_ok"] = true,
            ["auth_error"] = true,
            ["update"] = true,
            ["maintenance"] = true,
        });

        Assert.False(Notify.Allows(NotifyTopics.AuthOk), "总开关关闭应静音认证成功");
        Assert.False(Notify.Allows(NotifyTopics.AuthError), "总开关关闭应静音认证异常");
        Assert.False(Notify.Allows("custom-topic"), "总开关关闭时未知主题也静音");
        Assert.True(Notify.Allows(NotifyTopics.Test), "通知测试不受开关限制");
        Assert.True(Notify.Allows(""), "无主题的调用不受开关限制");

        CleanConfig();
    }

    /// <summary>单个主题关闭只影响该类，其它照旧。</summary>
    public static void TopicSwitchIsIndependent()
    {
        WriteConfig(new JsonObject
        {
            ["enabled"] = true,
            ["auth_ok"] = true,
            ["auth_error"] = false,
            ["update"] = true,
            ["maintenance"] = true,
        });

        Assert.False(Notify.Allows(NotifyTopics.AuthError), "关掉的主题应静音");
        Assert.True(Notify.Allows(NotifyTopics.AuthOk), "其他主题不受影响");
        Assert.True(Notify.Allows("something-new"), "未知主题默认放行，便于后续新增");

        CleanConfig();
    }

    /// <summary>脏配置不能把提醒全静音：非布尔按默认 true，未知键丢弃。</summary>
    public static void SanitizeNormalizesNotify()
    {
        var clean = Config.Sanitize(new JsonObject
        {
            ["notify"] = new JsonObject
            {
                ["enabled"] = "yes",
                ["auth_ok"] = false,
                ["bogus"] = true,
            },
        });

        var n = clean["notify"] as JsonObject;
        Assert.True(n != null, "notify 段应存在");
        Assert.True(n!.GetBool("enabled", false), "非布尔的总开关回落到 true");
        Assert.False(n.GetBool("auth_ok", true), "合法布尔值要保留");
        Assert.True(n.GetBool("auth_error", true), "缺失主题补默认 true");
        Assert.True(n.GetBool("update", true), "缺失主题补默认 true");
        Assert.True(n.GetBool("maintenance", true), "缺失主题补默认 true");
        Assert.IsNull(n["bogus"], "未知键应丢弃");
    }

    /// <summary>老配置文件没有 notify 段时自动补全，不需要用户手动改。</summary>
    public static void SanitizeAddsMissingSection()
    {
        var n = Config.Sanitize(new JsonObject())["notify"] as JsonObject;
        Assert.True(n != null, "缺省时应补出 notify 段");
        Assert.True(n!.GetBool("enabled", false), "默认开启");
    }

    /// <summary>界面走 /api/config 保存，读回来必须与保存值一致且不含未知键。</summary>
    public static void ApiPersistsNotifySettings()
    {
        CleanConfig();
        using var server = new ApiServer(firstDeploy: false, foreignFiles: new List<string>());
        server.Start();
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(8),
        };

        var body = new StringContent(
            "{\"notify\":{\"enabled\":true,\"auth_ok\":true,\"auth_error\":false," +
            "\"update\":true,\"maintenance\":true,\"bogus\":1}}",
            Encoding.UTF8, "application/json");
        var save = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{server.Port}/api/config")
        {
            Content = body,
        };
        save.Headers.TryAddWithoutValidation("X-CNA-Token", server.Token);
        Assert.Equal(200, (int)http.Send(save).StatusCode, "保存通知设置应成功");

        var read = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/api/config");
        read.Headers.TryAddWithoutValidation("X-CNA-Token", server.Token);
        var json = JsonNode.Parse(http.Send(read).Content.ReadAsStringAsync().Result) as JsonObject;
        var n = json!["cfg"]!["notify"] as JsonObject;
        Assert.True(n != null, "读回配置应含 notify 段");
        Assert.False(n!.GetBool("auth_error", true), "auth_error=false 应持久化");
        Assert.True(n.GetBool("auth_ok", false), "auth_ok=true 应持久化");
        Assert.IsNull(n["bogus"], "未知键不得写入配置");

        CleanConfig();
    }

    /// <summary>认证成功拆成两类：父开关关闭则两类都静音；关子项只影响自己。</summary>
    public static void AuthOkParentAndChildren()
    {
        WriteConfig(new JsonObject { ["enabled"] = true, ["auth_ok"] = false });
        Assert.False(Notify.Allows(NotifyTopics.AuthOkService), "父开关关闭，开机服务认证应静音");
        Assert.False(Notify.Allows(NotifyTopics.AuthOkUser), "父开关关闭，登录后认证应静音");

        WriteConfig(new JsonObject
        {
            ["enabled"] = true, ["auth_ok"] = true,
            ["auth_ok_service"] = false, ["auth_ok_user"] = true,
        });
        Assert.False(Notify.Allows(NotifyTopics.AuthOkService), "关掉开机服务认证后应静音");
        Assert.True(Notify.Allows(NotifyTopics.AuthOkUser), "登录后认证不受影响");
        CleanConfig();
    }
}
