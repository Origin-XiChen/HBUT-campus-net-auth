using System.Text.Json.Nodes;

namespace CampusNetAuth.App;

internal static class UserConnection
{
    public static void RecordLogin(JsonObject result)
    {
        AuthGate.Mark(AuthGate.User);
        State.Update(new JsonObject
        {
            ["userIndex"] = result.GetString("userIndex"),
            ["loginTime"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        }, "last_error", "online_info");
    }

    public static JsonObject Logout()
    {
        var (cfg, cred) = Config.ReadAccount();
        var client = new PortalClient(cfg);
        // 先让实际守护确认静默，避免下线与下一轮自动重连交错。
        var alreadyPaused = LogoutPause.Left() > 0;
        var pause = LogoutPause.Coordinate(true, cfg.GetInt("logout_pause", 600));
        if (!pause.Ok) return new JsonObject { ["ok"] = false, ["error"] = "未执行下线：" + pause.Error };
        var result = client.Logout(State.Load().GetString("userIndex"));
        if (result.GetString("result") != "success" && !string.IsNullOrEmpty(cred))
            result = client.Logout(null, forceByCred: true, username: cfg.GetString("username"), password: cred);
        if (!result.GetString("result").Equals("success", StringComparison.OrdinalIgnoreCase))
        {
            var error = "门户未确认下线";
            if (!alreadyPaused && !LogoutPause.Coordinate(false, 0).Ok) error += "，自动重连未确认恢复";
            return new JsonObject { ["ok"] = false, ["error"] = error };
        }
        State.Update(new JsonObject(), "userIndex", "loginTime", "last_error", "online_info");
        return new JsonObject { ["ok"] = true, ["rc"] = 0, ["pause"] = LogoutPause.Left() };
    }
}
