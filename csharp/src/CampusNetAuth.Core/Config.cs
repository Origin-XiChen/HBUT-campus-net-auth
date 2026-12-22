using System.Text.Json.Nodes;

namespace CampusNetAuth;

/// <summary>config.json 的默认值、归一与读写（与 Python 版 _sanitize_config 语义一致）。</summary>
public static class Config
{
    private static readonly string[] IntKeys =
    {
        "portal_port", "interval", "retry_interval", "max_interval",
        "offline_interval", "timeout", "probe_timeout",
        "keepalive_interval", "verify_interval", "recheck_interval",
        "logout_pause",
    };

    /// <summary>通知主题键（与 NotifyTopics 对应，新增主题要两处一起加）。</summary>
    private static readonly string[] NotifyKeys =
    {
        "auth_ok", "auth_ok_service", "auth_ok_user", "auth_error", "update", "maintenance",
    };

    public static JsonObject Defaults()
    {
        return new JsonObject
        {
            ["portal_host"] = "172.16.54.18",
            ["portal_port"] = 80,
            ["portal_base"] = "/eportal",
            ["username"] = "",
            ["service"] = "default",
            ["interval"] = 30,
            ["retry_interval"] = 30,
            ["max_interval"] = 600,
            ["offline_interval"] = 60,
            ["timeout"] = 8,
            ["probe_timeout"] = 3,
            ["keepalive_interval"] = 300,
            ["verify_interval"] = 5,
            ["recheck_interval"] = 30,
            ["logout_pause"] = 600,
            ["detect_targets"] = new JsonArray
            {
                new JsonObject
                {
                    ["host"] = "www.msftconnecttest.com",
                    ["path"] = "/connecttest.txt",
                    ["expect"] = "Microsoft Connect Test",
                },
                new JsonObject
                {
                    ["host"] = "captive.apple.com",
                    ["path"] = "/hotspot-detect.html",
                    ["expect"] = "Success",
                },
                new JsonObject
                {
                    ["host"] = "www.baidu.com",
                    ["path"] = "/",
                    ["expect"] = "",
                },
            },
            ["login_page_hints"] = new JsonObject
            {
                ["wlanacname"] = "logic",
                ["nasip"] = "10.253.0.17",
                ["url"] = "",
            },
            ["pin_pubkey"] = true,
            ["proxy_guard"] = "auto",
            ["update_mirror"] = "github",
            ["log_level"] = "INFO",
            // 开发人员设置：调试侧栏与更新通道
            ["dev_mode"] = false,
            ["update_channel"] = "stable",
            // 实验性：在正式版里也允许启用开机认证（默认关，用户自己开）
            ["experimental_service"] = false,
            // 服务态：off = 用户态自启；on = 由 CampusNetAuthSvc 托管（账号绑定安装者）
            ["service_mode"] = "off",
            ["service_owner_sid"] = "",
            ["notify"] = new JsonObject
            {
                ["enabled"] = true,
                ["auth_ok"] = true,
                ["auth_ok_service"] = true,   // 开机服务（锁屏阶段）认证成功
                ["auth_ok_user"] = true,      // 登录后自启动认证成功
                ["auth_error"] = true,
                ["update"] = true,
                ["maintenance"] = true,
            },
        };
    }

    public static JsonObject Load() => Read() ?? Defaults();

    private static JsonObject? Read()
    {
        var cfg = Defaults();
        if (File.Exists(AppInfo.ConfigPath))
        {
            try
            {
                var user = Json.LoadObject(AppInfo.ConfigPath);
                foreach (var kv in user)
                {
                    cfg[kv.Key] = kv.Value?.DeepClone();
                }
            }
            catch (Exception e)
            {
                Log.Warn("配置文件读取失败，使用默认配置: {0}", e.Message);
                return null;
            }
        }
        return Sanitize(cfg);
    }

    public static bool Save(JsonObject cfg) => SaveAt(AppInfo.ConfigPath, cfg);

    // 配置必须读改写串行化；与可降级的运行状态不同，拿不到锁不能覆盖别人的更改。
    private static CrossProcessLock WriteLock() => new(AppInfo.ConfigPath + ".lock", deleteOnClose: true);

    public static bool Edit(Action<JsonObject> edit)
    {
        using var guard = WriteLock();
        if (!guard.Acquired) return false;
        var cfg = Read();
        if (cfg == null) return false;
        edit(cfg);
        return Save(Sanitize(cfg));
    }

    /// <summary>写到指定路径（服务态配置在 ProgramData，与用户的 %APPDATA% 是两份）。</summary>
    public static bool SaveAt(string path, JsonObject cfg)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
            Json.SaveAtomic(path, cfg);
            return true;
        }
        catch (Exception e)
        {
            Log.Error("保存配置失败: {0}", e.Message);
            return false;
        }
    }

    private static bool SameAccount(JsonObject a, JsonObject b) =>
        a.GetString("username") == b.GetString("username") &&
        a.GetString("portal_host") == b.GetString("portal_host") &&
        a.GetInt("portal_port") == b.GetInt("portal_port");

    public static (JsonObject Config, string? Password) ReadAccount()
    {
        using var guard = WriteLock();
        var cfg = Read();
        return (cfg ?? Defaults(), guard.Acquired && cfg != null ? CredentialStore.Load() : null);
    }

    public static (JsonObject? Config, string Error) SaveAccount(JsonObject fields, string password)
    {
        using var guard = WriteLock();
        if (!guard.Acquired) return (null, "配置正在写入，请稍后重试");
        var old = Read();
        if (old == null) return (null, "原配置无法读取，未覆盖文件");
        var cfg = (JsonObject)old.DeepClone();
        foreach (var key in new[] { "portal_host", "portal_port", "username", "service" })
            if (fields[key] != null) cfg[key] = fields[key]!.DeepClone();
        Sanitize(cfg);
        var changed = !SameAccount(old, cfg);
        if (cfg.GetString("username").Length == 0) return (null, "请填写账号");
        if (password.Length == 0 && (changed || string.IsNullOrEmpty(CredentialStore.Load())))
            return (null, "首次配置或更改账号、门户时请重新输入密码");
        if (password.Length > 0)
        {
            var error = SavePair(AppInfo.ConfigPath, cfg, AppInfo.CredPath,
                path => CredentialStore.SaveAt(path, password));
            if (error != null) return (null, error);
        }
        else if (!Save(cfg)) return (null, "配置写入失败，请检查目录权限或磁盘空间");
        if (changed) State.Update(new JsonObject(), "userIndex", "loginTime", "online_info");
        return (cfg, "");
    }

    // 新密文先就绪；切换账号前移走旧密文。即使中途退出也宁可缺凭据，不串用密码。
    internal static string? SavePair(string configPath, JsonObject cfg, string credentialPath,
        Func<string, bool> stage, Func<bool>? verify = null)
    {
        var pending = credentialPath + ".new";
        var backup = credentialPath + ".bak";
        var moved = false;
        var configChanged = false;
        var installed = false;
        JsonObject? previous = null;
        try
        {
            if (File.Exists(configPath)) previous = Json.LoadObject(configPath);
            if (!stage(pending)) return "密码加密保存失败";
            if (File.Exists(credentialPath))
            {
                File.Move(credentialPath, backup, true);
                moved = true;
            }
            if (!SaveAt(configPath, cfg)) return "配置写入失败，请检查目录权限或磁盘空间";
            configChanged = true;
            File.Move(pending, credentialPath, true);
            installed = true;
            if (verify != null && !verify()) throw new IOException("配置或凭据回读失败");
            if (moved) File.Delete(backup);
            return null;
        }
        catch (Exception e)
        {
            Log.Error("更新配置与凭据失败：{0}", e.GetType().Name);
            if (configChanged)
            {
                try
                {
                    if (installed) File.Delete(credentialPath);
                    if (previous == null) File.Delete(configPath);
                    else Json.SaveAtomic(configPath, previous);
                    configChanged = false;
                }
                catch { return "配置回滚失败，请检查文件权限后重新保存账号和密码"; }
            }
            return "配置或凭据替换失败，请检查文件权限后重试";
        }
        finally
        {
            try
            {
                if (moved && !configChanged) File.Move(backup, credentialPath, true);
            }
            catch (Exception e) { Log.Error("处理凭据备份失败：{0}", e.GetType().Name); }
            try { File.Delete(pending); } catch { }
        }
    }

    private static int ParseInt(JsonNode? node, int def)
    {
        if (node == null) return def;
        try
        {
            var raw = node.ToJsonString().Trim('"');
            return int.TryParse(raw, out var v) ? v : def;
        }
        catch
        {
            return def;
        }
    }

    /// <summary>坏值回退默认或钳到合法区间，避免守护循环被非法配置拖死。</summary>
    public static JsonObject Sanitize(JsonObject cfg)
    {
        var def = Defaults();
        foreach (var k in IntKeys)
        {
            cfg[k] = ParseInt(cfg[k], def.GetInt(k));
        }

        cfg["interval"] = Math.Max(5, cfg.GetInt("interval", 30));
        cfg["retry_interval"] = Math.Max(5, cfg.GetInt("retry_interval", 30));
        cfg["max_interval"] = Math.Max(60, cfg.GetInt("max_interval", 600));
        cfg["offline_interval"] = Math.Max(5, cfg.GetInt("offline_interval", 60));
        cfg["timeout"] = Math.Clamp(cfg.GetInt("timeout", 8), 2, 60);
        cfg["probe_timeout"] = Math.Clamp(cfg.GetInt("probe_timeout", 3), 1, 30);
        cfg["keepalive_interval"] = Math.Max(30, cfg.GetInt("keepalive_interval", 300));
        cfg["verify_interval"] = Math.Max(2, cfg.GetInt("verify_interval", 5));
        cfg["recheck_interval"] = Math.Max(5, cfg.GetInt("recheck_interval", 30));
        cfg["logout_pause"] = Math.Clamp(cfg.GetInt("logout_pause", 600), 0, 86400);

        // 界面「门户地址」是 host:port 形式：归一成 host + 独立端口，避免 :80:80
        var (host, hostPort) = Utils.ParseHostPort(cfg.GetString("portal_host"));
        if (host != null) cfg["portal_host"] = host;
        if (hostPort != null) cfg["portal_port"] = hostPort.Value;
        cfg["portal_port"] = Math.Clamp(cfg.GetInt("portal_port", 80), 1, 65535);

        var targets = cfg["detect_targets"] as JsonArray;
        var cleaned = new JsonArray();
        if (targets != null)
        {
            foreach (var t in targets)
            {
                if (t is JsonObject obj && !string.IsNullOrWhiteSpace(obj.GetString("host")))
                {
                    cleaned.Add(obj.DeepClone());
                }
            }
        }
        cfg["detect_targets"] = cleaned.Count > 0
            ? cleaned
            : def["detect_targets"]!.DeepClone();

        if (string.IsNullOrEmpty(cfg.GetString("portal_host")))
        {
            cfg["portal_host"] = def.GetString("portal_host");
        }

        cfg["username"] = cfg.GetString("username").Trim();

        var svc = cfg.GetString("service").Trim();
        var lower = svc.ToLowerInvariant();
        if (lower is "default" or "auto")
        {
            cfg["service"] = lower;
        }
        else if (svc.ToUpperInvariant() is "DX" or "LT" or "YD")
        {
            cfg["service"] = svc.ToUpperInvariant();
        }
        else
        {
            if (svc.Length > 0)
            {
                Log.Warn("配置里的 service={0} 不是合法值，已回落 default（可选：default / DX / LT / YD / auto）", svc);
            }
            cfg["service"] = "default";
        }

        var basePath = cfg.GetString("portal_base").Trim();
        if (!basePath.StartsWith('/')) basePath = "/" + basePath;
        cfg["portal_base"] = basePath.TrimEnd('/') is { Length: > 0 } b ? b : "/eportal";

        var hints = cfg["login_page_hints"] as JsonObject;
        if (hints == null || hints.Count == 0)
        {
            cfg["login_page_hints"] = new JsonObject();
        }
        else
        {
            var merged = (JsonObject)Defaults()["login_page_hints"]!.DeepClone();
            foreach (var kv in hints)
            {
                var v = kv.Value;
                if (v is JsonValue jv)
                {
                    try
                    {
                        var kind = jv.GetValueKind();
                        if (kind is System.Text.Json.JsonValueKind.String
                            or System.Text.Json.JsonValueKind.Number)
                        {
                            merged[kv.Key] = v.DeepClone();
                        }
                    }
                    catch { }
                }
            }
            var result = new JsonObject();
            foreach (var k in new[] { "wlanacname", "nasip", "wlanuserip", "wlanparameter", "url" })
            {
                result[k] = merged.GetString(k).Trim();
            }
            cfg["login_page_hints"] = result;
        }

        var pin = cfg["pin_pubkey"];
        cfg["pin_pubkey"] = pin is JsonValue pv2 && pv2.GetValueKind() is System.Text.Json.JsonValueKind.True
            or System.Text.Json.JsonValueKind.False
            ? pin!.DeepClone()
            : true;

        var pg = cfg.GetString("proxy_guard", "auto").Trim().ToLowerInvariant();
        cfg["proxy_guard"] = pg is "auto" or "off" ? pg : "auto";

        // 镜像 id 只在已知列表内保留，未知/空值一律回落直连
        cfg["update_mirror"] = UpdateMirrors.Find(cfg.GetString("update_mirror"))?.Id
                               ?? UpdateMirrors.Direct.Id;

        // 通知开关：只保留已知主题键；非布尔值按默认 true（脏配置不该把提醒全静音）
        var raw = cfg["notify"] as JsonObject ?? new JsonObject();
        var notify = new JsonObject { ["enabled"] = raw.GetBool("enabled", true) };
        foreach (var key in NotifyKeys) notify[key] = raw.GetBool(key, true);
        cfg["notify"] = notify;

        // 开发人员设置：dev_mode 只认布尔；更新通道只认 stable/dev，其余回落稳定版
        cfg["dev_mode"] = cfg["dev_mode"] is JsonValue dv
                          && dv.GetValueKind() is System.Text.Json.JsonValueKind.True
                              or System.Text.Json.JsonValueKind.False
            ? cfg["dev_mode"]!.DeepClone()
            : false;
        cfg["experimental_service"] = cfg["experimental_service"] is JsonValue ev
                                      && ev.GetValueKind() is System.Text.Json.JsonValueKind.True
                                          or System.Text.Json.JsonValueKind.False
            ? cfg["experimental_service"]!.DeepClone()
            : false;
        var channel = cfg.GetString("update_channel").Trim().ToLowerInvariant();
        cfg["update_channel"] = channel is "dev" ? "dev" : "stable";

        return cfg;
    }
}
