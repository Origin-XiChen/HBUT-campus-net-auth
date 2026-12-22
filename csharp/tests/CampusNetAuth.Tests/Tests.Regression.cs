using System.Text.Json.Nodes;
using CampusNetAuth.App;
using static CampusNetAuth.Tests.ServiceUiTests;

namespace CampusNetAuth.Tests;

public static class RegressionTests
{
    public static void SaveFailures()
    {
        using var portal = new FakePortal((_, _) => new FakePortal.Reply(200, "online"));
        var cfg = LoopbackConfig(portal.Port);
        cfg["username"] = "1234567890";
        Assert.True(Config.Save(cfg));
        Assert.True(CredentialStore.Save("first-synthetic"));
        using var api = new ApiServer(false, []);
        api.Start();
        var path = AppInfo.ConfigPath + ".tmp";
        Directory.CreateDirectory(path);
        try
        {
            Assert.False(Get(api, "/api/config", "{\"interval\":70}").GetBool("ok"));
            Assert.False(Get(api, "/api/connect", "{\"username\":\"test-two\",\"password\":\"second-synthetic\"}").GetBool("ok"));
            Assert.False(Daemon.ApplyConfig(cfg, "{\"interval\":70}").Ok);
            Assert.Equal(30, cfg.GetInt("interval"));
            Assert.Equal(30, Config.Load().GetInt("interval"));
            Assert.True(CredentialStore.Load() == "first-synthetic");
            Assert.Equal(0, portal.Hits.Count);
        }
        finally { Directory.Delete(path); }
        Assert.False(Get(api, "/api/connect", "{\"username\":\"test-two\"}").GetBool("ok"));
        Assert.Equal("1234567890", Config.Load().GetString("username"));
        Assert.True(Get(api, "/api/connect", "{\"username\":\"test-two\",\"password\":\"second-synthetic\"}").GetBool("ok"));
        Assert.Equal("test-two", Config.Load().GetString("username"));
        Assert.True(CredentialStore.Load() == "second-synthetic");
    }

    public static void NotifyMerge()
    {
        using var api = new ApiServer(false, []);
        api.Start();
        Parallel.ForEach(new[] { "update", "maintenance", "auth_error" }, key =>
        {
            var result = Get(api, "/api/config", new JsonObject { ["notify"] = new JsonObject { [key] = false } }.ToJsonString());
            Assert.True(result.GetBool("ok"));
        });
        var notify = Config.Load().GetObject("notify")!;
        Assert.False(notify.GetBool("update", true));
        Assert.False(notify.GetBool("maintenance", true));
        Assert.False(notify.GetBool("auth_error", true));
        Assert.True(notify.GetBool("enabled"));
    }

    public static void PairRollback()
    {
        var original = Config.Load();
        var replacement = (JsonObject)original.DeepClone();
        replacement["username"] = "test-replacement";
        Assert.True(CredentialStore.Save("synthetic-before"));
        var error = Config.SavePair(AppInfo.ConfigPath, replacement, AppInfo.CredPath,
            file => CredentialStore.SaveAt(file, "synthetic-after"), () => false);
        Assert.True(error != null);
        Assert.True(JsonNode.DeepEquals(original, Config.Load()));
        Assert.True(CredentialStore.Load() == "synthetic-before");
        Assert.False(File.Exists(AppInfo.CredPath + ".bak"));
        Assert.False(File.Exists(AppInfo.CredPath + ".new"));
        try
        {
            File.WriteAllText(AppInfo.ConfigPath, "[1]");
            Assert.False(Config.Edit(c => c["interval"] = 90));
            Assert.Equal("[1]", File.ReadAllText(AppInfo.ConfigPath));
        }
        finally { Assert.True(Config.Save(original)); }
    }

    public static void ServiceTransitions()
    {
        var states = new Queue<int>([4, 3, 3, 1]);
        Assert.True(ServiceControl.WaitForState(1, 1, states.Dequeue, _ => { }).Ok);
        Assert.Equal(0, states.Count);
        Assert.False(ServiceControl.WaitForState(1, 0, () => 3).Ok);
        Assert.False(ServiceControl.WaitForState(1, 1, () => 0).Ok);
        Assert.False(ServiceControl.WaitForState(4, 1, () => 1).Ok);
        var original = ServiceControl.QueryOverride;
        try
        {
            ServiceControl.QueryOverride = () => new ServiceSnapshot { Installed = true, State = 1, StartType = "manual" };
            using var api = new ApiServer(false, []);
            api.Start();
            var snap = Get(api, "/api/service/status");
            Assert.True(snap.GetBool("supported"));
            Assert.False(snap.GetBool("running"));
            Assert.Equal("manual", snap.GetString("start_type"));
            ServiceControl.QueryOverride = () => new ServiceSnapshot { Error = "查询失败" };
            Assert.False(ServiceControl.StopService().Ok);
        }
        finally { ServiceControl.QueryOverride = original; }
    }

    public static void ServicePair()
    {
        var owner = "test-owner";
        var cfg = Config.Load();
        cfg["interval"] = 45;
        var path = Path.Combine(AppInfo.ServiceDataDir, "config.json");
        Assert.IsNull(ServiceControl.SaveServiceAccount(cfg, "synthetic-service", owner));
        Assert.Equal(45, Json.LoadObject(path).GetInt("interval"));
        Assert.True(ServiceCredential.Load() == "synthetic-service");
        Assert.Equal(30, Config.Load().GetInt("interval"));
        var original = ServiceCredential.RestrictOverride;
        try
        {
            ServiceCredential.RestrictOverride = _ => false;
            cfg["interval"] = 60;
            Assert.True(ServiceControl.SaveServiceAccount(cfg, "changed-synthetic", owner) != null);
            Assert.Equal(45, Json.LoadObject(path).GetInt("interval"));
            Assert.True(ServiceCredential.Load() == "synthetic-service");
        }
        finally { ServiceCredential.RestrictOverride = original; ServiceCredential.Delete(); }
    }

    public static void PauseConfirmation()
    {
        var original = ServiceControl.QueryOverride;
        try
        {
            ServiceControl.QueryOverride = () => new ServiceSnapshot { Installed = true, Running = true, State = 4, Pid = 42 };
            var path = Path.Combine(AppInfo.ServiceDataDir, "state.json");
            Directory.CreateDirectory(AppInfo.ServiceDataDir);
            bool Send(bool pause)
            {
                Json.SaveAtomic(path, new JsonObject
                {
                    ["logout_pause"] = 90, [AppInfo.LogoutPauseKey] = pause ? Utils.Now() + 90 : 0,
                });
                return true;
            }
            JsonObject? Snapshot(int pid) => pid == 42 ? Json.LoadObject(path) : null;
            Assert.True(LogoutPause.Coordinate(true, 600, Send, Snapshot).Ok);
            Assert.True(LogoutPause.Left() is > 80 and <= 90);
            Assert.False(LogoutPause.Coordinate(false, 0, _ => true, Snapshot).Ok);
            Assert.True(LogoutPause.Left() > 0);
            Assert.True(LogoutPause.Coordinate(false, 0, Send, Snapshot).Ok);
            Assert.Equal(0L, LogoutPause.Left());
            Assert.Equal(0L, Json.LoadObject(path).GetInt64(AppInfo.LogoutPauseKey));
            Assert.False(LogoutPause.Coordinate(true, 600, _ => false, Snapshot).Ok);
            Assert.False(LogoutPause.Coordinate(true, 600, _ => true, _ => null).Ok);
        }
        finally { ServiceControl.QueryOverride = original; LogoutPause.Clear(); }
    }

    public static void ServiceNotice()
    {
        var seen = 0;
        var snap = new JsonObject { ["auth_owner"] = "service", ["auth_at"] = Utils.Now(), ["auth_epoch"] = 1 };
        var original = Notify.CustomHandler;
        Notify.CustomHandler = _ => seen++;
        try
        {
            Assert.True(Notify.ServiceAuthOnce(snap));
            Assert.False(Notify.ServiceAuthOnce(snap));
            snap["auth_epoch"] = 2;
            Assert.True(Config.Edit(c => c["notify"]!["auth_ok_service"] = false));
            Assert.False(Notify.ServiceAuthOnce(snap));
            Assert.True(Config.Edit(c => c["notify"]!["auth_ok_service"] = true));
            Assert.False(Notify.ServiceAuthOnce(snap));
            Assert.Equal(1, seen);
        }
        finally { Notify.CustomHandler = original; }
    }

    public static void UninstallGate()
    {
        var original = ServiceControl.QueryOverride;
        try
        {
            ServiceControl.QueryOverride = () => new ServiceSnapshot { Installed = true, State = 1 };
            Assert.True(ApiServer.UninstallBlocker() != null);
            ServiceControl.QueryOverride = () => new ServiceSnapshot { Error = "查询失败" };
            Assert.True(ApiServer.UninstallBlocker() != null);
            ServiceControl.QueryOverride = () => new ServiceSnapshot();
            Assert.True(ServiceCredential.SaveAt(ServiceCredential.FallbackPath, "synthetic-service"));
            Assert.True(ApiServer.UninstallBlocker() != null);
            Assert.True(ServiceCredential.Delete());
            Assert.IsNull(ApiServer.UninstallBlocker());
        }
        finally { ServiceControl.QueryOverride = original; ServiceCredential.Delete(); }
    }

    public static void UpdateOutcomes()
    {
        using var api = new ApiServer(false, []);
        api.Start();
        foreach (var status in new[] { "error", "no_update", "restarting", "applied" })
        {
            var id = api.StartUpdateTask(() => (status, "模拟结果"));
            JsonObject? result = null;
            Assert.True(SpinWait.SpinUntil(() =>
            {
                result = Get(api, "/api/task?id=" + id);
                return result.GetString("status") != "running";
            }, 2000));
            Assert.Equal(status, result!.GetString("status"));
            Assert.Equal("模拟结果", result!.GetString("output"));
        }
    }
}
