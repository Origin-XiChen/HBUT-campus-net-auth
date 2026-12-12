namespace CampusNetAuth.Tests;

using System.Text.Json.Nodes;
using CampusNetAuth;

/// <summary>
/// M2 控制通道与认证互斥：都能离线验证（不碰真实端口、不依赖 service）。
/// 真正的 SNAP/CONFIG 走 socket 的部分留给 e2e_service.ps1。
/// </summary>
public static class ControlChannelTests
{
    /// <summary>服务刚认证过 → 用户态本轮取消；超过窗口或归属是 user → 照常登录。</summary>
    public static void SkipWindowLogic()
    {
        const double now = 1000;
        Assert.True(AuthGate.SkipWithin(now, AuthGate.Service, now - 5), "5 秒前服务认证过应跳过");
        Assert.True(AuthGate.SkipWithin(now, "SERVICE", now - 5), "归属大小写不敏感");
        Assert.False(AuthGate.SkipWithin(now, AuthGate.Service, now - 60), "超出窗口不应跳过");
        Assert.False(AuthGate.SkipWithin(now, AuthGate.User, now - 5), "用户态自己的认证不触发跳过");
        Assert.False(AuthGate.SkipWithin(now, "", now - 5), "无归属不跳过");
        Assert.False(AuthGate.SkipWithin(now, AuthGate.Service, 0), "没有时间戳不跳过");
        Assert.False(AuthGate.SkipWithin(now, AuthGate.Service, now + 30), "未来时间戳（时钟漂移）不跳过");
    }

    /// <summary>归属要落进 state，界面与守护都读它。</summary>
    public static void AuthOwnerPersisted()
    {
        State.Update(new JsonObject { ["auth_owner"] = "", ["auth_at"] = 0, ["auth_epoch"] = 0 },
            "last_error");
        AuthGate.Mark(AuthGate.Service);
        Assert.Equal("service", AuthGate.CurrentOwner(), "归属应写入 state");
        Assert.True(AuthGate.LastAuthAt() > 0, "时间戳应写入");
        var epoch1 = State.Load().GetInt64("auth_epoch");
        AuthGate.Mark(AuthGate.User);
        var epoch2 = State.Load().GetInt64("auth_epoch");
        Assert.Equal("user", AuthGate.CurrentOwner(), "后一次认证覆盖归属");
        Assert.Equal(epoch1 + 1, epoch2, "epoch 应自增");
    }

    /// <summary>SNAP 快照：单行、字段齐全、事件有上限。</summary>
    public static void SnapshotIsSingleLine()
    {
        var cfg = Config.Sanitize(Config.Defaults());
        var json = Daemon.SnapshotJson(cfg);
        Assert.False(json.Contains('\n'), "快照必须是单行，否则按行读会被截断");

        var obj = JsonNode.Parse(json) as JsonObject;
        Assert.True(obj != null, "快照应是 JSON 对象");
        Assert.Equal("user", obj!["mode"]?.GetValue<string>() ?? "", "非服务态应报 user");
        Assert.True(obj["stats"] is JsonObject, "应带累计统计");
        // 控制通道同机任意进程可连，账号必须脱敏
        var cfgUser = Config.Sanitize(Config.Defaults());
        cfgUser["username"] = "1234567890";
        var masked = Daemon.SnapshotJson(cfgUser);
        Assert.DoesNotContain("1234567890", masked, "SNAP 不应回显完整账号");
        Assert.Contains("12******90", masked, "应脱敏为 12******90");
        var events = obj["events"] as JsonArray;
        Assert.True(events != null && events.Count <= 8, "事件最多 8 条");
    }

    /// <summary>服务配置要写到 ProgramData 那一份，不能只写用户的。</summary>
    public static void SaveAtWritesGivenPath()
    {
        var path = Path.Combine(AppInfo.DataDir, "svc", "config.json");
        var cfg = Config.Sanitize(Config.Defaults());
        cfg["username"] = "1234567890";
        Config.SaveAt(path, cfg);
        Assert.True(File.Exists(path), "应写到指定路径");
        var back = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        Assert.Equal("1234567890", back?.GetString("username") ?? "", "内容应可读回");
    }

    /// <summary>CONFIG 指令：合法配置合并生效并落盘；坏 JSON 必须拒绝且不改配置。</summary>
    public static void ConfigCommandApplies()
    {
        var cfg = Config.Sanitize(Config.Defaults());
        var (ok, _) = Daemon.ApplyConfig(cfg, "{\"interval\":45,\"offline_interval\":1}");
        Assert.True(ok, "合法配置应接受");
        Assert.Equal(45, cfg.GetInt("interval"), "interval 应就地生效");
        Assert.Equal(5, cfg.GetInt("offline_interval"), "归一后下限 5 秒");
        Assert.Equal(45, Config.Load().GetInt("interval"), "应写入 config.json");

        // 服务态必须拒绝远程改配置：否则同机任何进程都能把凭据发到别的主机
        var (remote, remoteMsg) = Daemon.ApplyConfig(cfg, "{\"interval\":30}", allowRemote: false);
        Assert.False(remote, "服务态应拒绝 CONFIG");
        Assert.Contains("服务态", remoteMsg, "应说明拒绝原因");

        var before = cfg.GetInt("interval", 0);
        var (bad, msg) = Daemon.ApplyConfig(cfg, "{oops");
        Assert.False(bad, "坏 JSON 应拒绝");
        Assert.True(msg.Length > 0, "应给出原因");
        Assert.Equal(before, cfg.GetInt("interval", 0), "拒绝时不得改动运行中的配置");
    }
}
