using System.Text.Json.Nodes;

namespace CampusNetAuth;

/// <summary>
/// 认证归属：服务态与用户态都可能想认证，谁先成功谁作数。
///
/// 真正的并发其实已被端口仲裁挡掉（服务在跑时用户态守护启动即退出）；这里处理的是
/// **时间窗重叠**：服务刚认证完，用户态守护紧接着起来，看到门户一瞬间"未认证"就再提交
/// 一次凭据。所以只需要一个短窗口（<see cref="ServiceWindow"/> 秒）的抑制。
/// </summary>
public static class AuthGate
{
    public const string Service = "service";
    public const string User = "user";

    /// <summary>服务认证成功后的抑制窗口（秒）。够覆盖开机→登录的交接，又不至于掩盖真的掉线。</summary>
    public const double ServiceWindow = 20;

    public static string CurrentOwner()
    {
        try { return State.Load().GetString("auth_owner"); }
        catch { return ""; }
    }

    public static double LastAuthAt()
    {
        try
        {
            var node = State.Load()["auth_at"];
            return node is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number
                ? v.GetValue<double>()
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>登录成功后记录归属；epoch 自增便于日志/界面判断"这是第几次认证"。</summary>
    public static void Mark(string owner)
    {
        try
        {
            var epoch = State.Load().GetInt64("auth_epoch") + 1;
            State.Update(new JsonObject
            {
                ["auth_owner"] = owner,
                ["auth_at"] = Utils.Now(),
                ["auth_epoch"] = epoch,
            });
        }
        catch (Exception e)
        {
            Log.Debug("记录认证归属失败: {0}", e.Message);
        }
    }

    /// <summary>纯判定：服务在最近 <paramref name="window"/> 秒内认证过，则本次登录应取消。</summary>
    public static bool SkipWithin(double now, string? owner, double authAt, double window = ServiceWindow)
    {
        if (!string.Equals(owner, Service, StringComparison.OrdinalIgnoreCase)) return false;
        if (authAt <= 0) return false;
        var age = now - authAt;
        return age >= 0 && age <= window;
    }

    /// <summary>用户态守护在提交凭据前调用：服务刚认证过就跳过本轮（服务自身不复用这条规则）。</summary>
    public static bool ShouldSkipForUser()
    {
        if (AppInfo.IsServiceMode) return false;
        return SkipWithin(Utils.Now(), CurrentOwner(), LastAuthAt());
    }
}
