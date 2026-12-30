using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace CampusNetAuth;

/// <summary>守护进程：单例端口、控制通道（STOP/CHECK/VER/NOTIFY）、认证循环。</summary>
public static class Daemon
{
    /// <summary>快照只显示当前循环已采纳的配置。</summary>
    private static JsonObject? _liveCfg;
    private static (DateTime Config, DateTime Credential) _loadedAt;
    private static (DateTime, DateTime) AccountStamp() =>
        (File.GetLastWriteTimeUtc(AppInfo.ConfigPath), File.GetLastWriteTimeUtc(AppInfo.CredPath));
    private static volatile bool _stopRequested;
    internal static void RequestStop() => _stopRequested = true;

    public static JsonObject? ServiceSnapshot(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            using var client = new TcpClient();
            if (!client.ConnectAsync("127.0.0.1", AppInfo.SingletonPort).Wait(400)) return null;
            var stream = client.GetStream();
            stream.ReadTimeout = 800;
            stream.WriteTimeout = 500;
            stream.Write("SNAP"u8);
            // 回执随连接结束；一次 TCP 读取不一定包含完整的 UTF-8 JSON。
            var buffer = new byte[32768];
            var count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (count == 0 || count == buffer.Length) return null;
            var snap = JsonNode.Parse(buffer.AsSpan(0, count)) as JsonObject;
            return snap?.GetString("mode") == AuthGate.Service && snap.GetInt("pid") == pid ? snap : null;
        }
        catch { return null; }
    }

    public static bool IsRunning()
    {
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync("127.0.0.1", AppInfo.SingletonPort)
                .Wait(TimeSpan.FromMilliseconds(500)) && client.Connected;
        }
        catch
        {
            return false;
        }
    }

    public static (bool Ok, string? Version, string? ExePath, string Detail) Info(double timeout = 1.5)
    {
        try
        {
            using var client = new TcpClient();
            if (!client.ConnectAsync("127.0.0.1", AppInfo.SingletonPort)
                    .Wait(TimeSpan.FromSeconds(timeout)))
                return (false, null, null, "守护未运行（Timeout）");
            var stream = client.GetStream();
            stream.ReadTimeout = (int)(timeout * 1000);
            stream.Write(Encoding.UTF8.GetBytes("VER"));
            var buffer = new byte[1024];
            var n = stream.Read(buffer, 0, buffer.Length);
            if (n <= 0) return (false, null, null, "无回执（旧版守护，不认识 VER 指令）");
            return ParseVerReply(Encoding.UTF8.GetString(buffer, 0, n));
        }
        catch (Exception e)
        {
            return (false, null, null, "指令发送失败：" + e.GetType().Name);
        }
    }

    /// <summary>
    /// 解析守护对 VER 的回执：`OK &lt;版本&gt;\t&lt;exe 路径&gt;`（路径可缺省）。
    /// 抽成纯函数，旧版守护直接关连接、回执乱码等分支才能离线测。
    /// </summary>
    public static (bool Ok, string? Version, string? ExePath, string Detail) ParseVerReply(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (false, null, null, "无回执（旧版守护，不认识 VER 指令）");
        var text = raw.Trim();
        if (!text.StartsWith("OK", StringComparison.OrdinalIgnoreCase))
            return (false, null, null, "回执无法解析：" + text[..Math.Min(64, text.Length)]);
        var body = text[2..].Trim();
        var parts = body.Split('\t');
        var ver = parts.Length > 0 ? parts[0].Trim() : "";
        var path = parts.Length > 1 ? parts[1].Trim() : null;
        if (ver.Length == 0)
            return (false, null, null, "回执无法解析：" + text[..Math.Min(64, text.Length)]);
        return (true, ver, string.IsNullOrEmpty(path) ? null : path, "");
    }

    /// <summary>从 VER 回执里取运行模式：`mode=service` / `mode=user`；老版本没有这一段。</summary>
    public static string ParseVerMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        foreach (var part in raw.Trim().Split('\t'))
        {
            var p = part.Trim();
            if (p.StartsWith("mode=", StringComparison.OrdinalIgnoreCase))
                return p[5..].Trim().ToLowerInvariant();
        }
        return "";
    }

    public static (bool Stale, string? Version, string Reason) Stale()
        => Stale(IsRunning());

    public static (bool Stale, string? Version, string Reason) Stale(bool running)
    {
        if (!running) return (false, null, "守护未运行");
        var (ok, ver, path, detail) = Info();
        if (ok)
        {
            if (ver != AppInfo.Version)
                return (true, ver, $"守护版本 {ver} ≠ 当前 {AppInfo.Version}");
            if (!string.IsNullOrEmpty(path)
                && !path.Equals(AppInfo.ExePath, StringComparison.OrdinalIgnoreCase))
                return (true, ver, "守护运行的是另一份程序：" + path);
            return (false, ver, "");
        }
        var recorded = State.Load().GetString("daemon_version");
        if (recorded.Length > 0 && recorded == AppInfo.Version)
            return (false, recorded, "");
        return (true, recorded.Length > 0 ? recorded : null,
            detail.Length > 0 ? detail : "守护未报告版本");
    }

    public static bool Start()
    {
        try
        {
            var psi = new ProcessStartInfo(AppInfo.ExePath, "daemon")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppInfo.BaseDir,
            };
            Process.Start(psi);
            return true;
        }
        catch (Exception e)
        {
            Log.Error("守护启动失败: {0}", e.Message);
            return false;
        }
    }

    public static bool Stop(double waitTimeout = 8)
    {
        if (!IsRunning())
        {
            RemovePid();
            return true;
        }

        try
        {
            using var client = new TcpClient();
            if (client.ConnectAsync("127.0.0.1", AppInfo.SingletonPort)
                    .Wait(TimeSpan.FromSeconds(1)))
            {
                var s = client.GetStream();
                s.ReadTimeout = 1000;
                s.Write(Encoding.UTF8.GetBytes("STOP"));
                try { s.Read(new byte[16], 0, 16); } catch { }
            }
        }
        catch { }

        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline)
        {
            if (!IsRunning()) break;
            Thread.Sleep(200);
        }

        if (IsRunning())
        {
            // STOP 不生效：按 pid 文件强杀（归属校验见 KillDaemonByPid）
            var (killed, reason) = KillDaemonByPid(ReadPid(), AppInfo.ExePath);
            if (killed) Log.Info("STOP 未生效，已按 pid 强制结束守护");
            else if (reason.Length > 0) Log.Debug("未强制结束进程：{0}", reason);
        }

        deadline = DateTime.UtcNow.AddSeconds(Math.Max(0, waitTimeout));
        while (DateTime.UtcNow < deadline && IsRunning()) Thread.Sleep(200);
        RemovePid();
        return !IsRunning();
    }

    /// <summary>
    /// 按 pid 强杀守护（STOP 失效时的兜底）。**归属校验**：只结束 exe 路径与本程序一致的进程。
    /// 路径读不到（权限不足 / 刚退出 / 受保护进程）一律按"不是我们的"处理——宁可留下残留进程，
    /// 也不能因为 pid 被系统复用而误杀无关程序。
    /// </summary>
    public static (bool Killed, string Reason) KillDaemonByPid(
        int pid, string ownExePath, Func<int, string?>? pathOf = null, Func<int, bool>? kill = null)
    {
        if (pid <= 0) return (false, "pid 文件为空或非法");
        try
        {
            var path = pathOf != null ? pathOf(pid) : PathOf(pid);
            if (path == null) return (false, "读不到进程路径（可能已退出或权限不足），不视为本程序");
            if (!path.Equals(ownExePath, StringComparison.OrdinalIgnoreCase))
                return (false, "进程路径不属于本程序：" + path);
            var ok = kill != null ? kill(pid) : KillTree(pid);
            return ok ? (true, "") : (false, "强制结束失败：pid=" + pid);
        }
        catch (Exception e)
        {
            return (false, "强制结束异常：" + e.GetType().Name);
        }
    }

    private static string? PathOf(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }

    private static bool KillTree(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            p.Kill(entireProcessTree: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static int ReadPid()
    {
        try
        {
            var text = File.ReadAllText(AppInfo.DaemonPidPath).Trim();
            var first = text.Split('\n')[0].Trim();
            return int.TryParse(first, out var pid) ? pid : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static void WritePid()
    {
        try { File.WriteAllText(AppInfo.DaemonPidPath, Environment.ProcessId.ToString()); }
        catch { }
    }

    private static void RemovePid()
    {
        try { File.Delete(AppInfo.DaemonPidPath); } catch { }
    }

    // ============================ 守护主循环 ============================

    /// <summary>错误提示附带的现场信息：门户 / 学号 / 运营商，方便判断配置是否选错。</summary>
    private static string Diagnostic(JsonObject cfg) =>
        $"门户 {cfg.GetString("portal_host")}:{cfg.GetInt("portal_port", 80)} · " +
        $"学号 {Utils.MaskUser(cfg.GetString("username"))} · " +
        $"运营商 {Utils.ServiceLabel(cfg.GetString("service"))}";

    /// <summary>
    /// 后台进程的简单版本检测：主界面没开时，发现新版本就在右下角提示 20s。
    /// 主界面在跑时交给界面的更新弹窗，不重复打扰；同一版本 12h 内只提示一次。
    /// </summary>
    private static void CheckUpdateNoticeAsync()
    {
        if (Http.LoopbackOnly || UiRunning()) return;
        Task.Run(() =>
        {
            try
            {
                if (UiRunning()) return;
                var info = UpdateCheck.CheckLatest(force: false);
                if (!info.GetBool("ok") || !info.GetBool("available")) return;
                var latest = info.GetString("latest");
                if (latest.Length == 0) return;
                var st = State.Load();
                if (st.GetString("update_notice_version") == latest &&
                    Utils.Now() - st.GetInt64("update_notice_at") < 12 * 3600)
                    return;
                State.Update(new JsonObject
                {
                    ["update_notice_version"] = latest,
                    ["update_notice_at"] = Utils.Now(),
                });
                Notify.Custom(new NotifyRequest
                {
                    Kind = NotifyKind.Success,
                    Position = NotifyPosition.BottomRight,
                    Topic = NotifyTopics.Update,
                    Title = "发现新版本 v" + latest,
                    Message = "点击横幅打开主界面查看更新公告",
                    AutoCloseSeconds = 30,
                    OpenUiOnClick = true,
                });
            }
            catch (Exception e)
            {
                Log.Debug("后台版本检查失败（忽略）: {0}", e.Message);
            }
        });
    }

    /// <summary>主界面是否在运行（UI 进程持有同名 Mutex）。</summary>
    private static bool UiRunning()
    {
        try
        {
            using var mutex = Mutex.OpenExisting("CampusNetAuth.UI");
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>确认在线/登录成功后清掉历史失败标记与失败事件，避免界面一直挂着旧警告。</summary>
    public static void ClearAuthIssues()
    {
        try
        {
            var st = State.Load();
            var hasError = st["last_error"] != null;
            var events = st["events"] as JsonArray;
            var hasBad = events != null && events.Any(e => e is JsonObject o &&
                (o.GetString("kind") == "login_fail" || o.GetString("kind") == "blocked"));
            if (!hasError && !hasBad) return;
            State.Mutate(s =>
            {
                s.Remove("last_error");
                if (s["events"] is JsonArray arr)
                {
                    for (var i = arr.Count - 1; i >= 0; i--)
                    {
                        if (arr[i] is JsonObject e &&
                            e.GetString("kind") is "login_fail" or "blocked")
                            arr.RemoveAt(i);
                    }
                }
            });
            Log.Info("认证已恢复：已清除历史登录错误与失败事件");
        }
        catch (Exception e)
        {
            Log.Debug("清理历史登录错误失败: {0}", e.Message);
        }
    }

    public static int Run(JsonObject cfg, bool autostart = false, Action? ready = null)
    {
        // 服务态与用户态只能有一个在跑：服务已托管时用户态守护直接退出，不抢端口也不弹通知
        // 先查注册表（廉价）：没装服务就不去 spawn sc.exe，避免每次启动都拖慢
        if (!AppInfo.IsServiceMode && ServiceControl.IsInstalled() && ServiceControl.IsRunning())
        {
            Log.Info("系统服务 {0} 正在托管认证，用户态守护退出（避免双份提交凭据）",
                ServiceControl.Name);
            return 0;
        }

        var listener = new TcpListener(IPAddress.Loopback, AppInfo.SingletonPort);
        try
        {
            listener.Start();
        }
        catch (SocketException)
        {
            Log.Warn("已有守护实例在运行（端口 {0} 被占用），本次退出", AppInfo.SingletonPort);
            return 1;
        }

        using var lifetime = new CancellationTokenSource();
        _stopRequested = false;
        JsonObject? totals = null;
        WritePid();
        DaemonGuard.ClearManualStop();
        try
        {
            // 服务态用机器级凭据（SYSTEM 解不开用户 DPAPI）
            _loadedAt = AccountStamp();
            string? cred;
            if (AppInfo.IsServiceMode) cred = ServiceCredential.Load();
            else if (File.Exists(AppInfo.ConfigPath)) (cfg, cred) = Config.ReadAccount();
            else cred = CredentialStore.Load();
            if (string.IsNullOrEmpty(cfg.GetString("username")) || string.IsNullOrEmpty(cred))
            {
                Log.Error("尚未配置账号密码，请先运行 setup");
                return 1;
            }


            if (AppInfo.IsServiceMode && cfg.GetString("service_revision") is { Length: > 0 } revision
                && State.Load().GetString("service_revision") != revision)
            {
                State.Update(new JsonObject { ["service_revision"] = revision }, "userIndex", "loginTime", "online_info");
            }
            try { State.Update(new JsonObject { ["daemon_version"] = AppInfo.Version }); } catch { }
            var client = new PortalClient(cfg);
            _liveCfg = cfg;

            if (autostart && !AppInfo.IsServiceMode && cfg.GetString("proxy_guard", "auto") == "auto")
                _ = ProxyGuard.CheckAtLogonAsync(lifetime.Token);

            var username = cfg.GetString("username");
            var interval = cfg.GetInt("interval", 30);
            var retry = cfg.GetInt("retry_interval", 30);
            var maxInterval = cfg.GetInt("max_interval", 600);
            var offlineInterval = cfg.GetInt("offline_interval", 60);
            var keepaliveIv = cfg.GetInt("keepalive_interval", 300);
            var verifyIv = cfg.GetInt("verify_interval", 5);
            var recheckIv = cfg.GetInt("recheck_interval", 30);

            Log.Info("守护启动 | 账号={0} | 服务={1} | 门户={2}:{3} | 检测周期={4}s | 离线退避={5}s | " +
                     "失败重试={6}s | 最长退避={7}s | 请求超时={8}s | 保活={9}s | 恢复快探={10}s",
                Utils.MaskUser(username), cfg.GetString("service"), client.Host, client.Port,
                interval, offlineInterval, retry, maxInterval, cfg.GetInt("timeout", 8),
                keepaliveIv, recheckIv);
            Log.Info("守护规则：仅当校园网(iHBUT)门户可达且未认证时才登录，校外网络静默等待；" +
                     "在线时每 {0}s 主动续约会话", keepaliveIv);

            totals = StatsTotals.Load();
            var stats = new Dictionary<string, int>
            {
                ["loops"] = 0, ["login_ok"] = 0, ["login_fail"] = 0,
                ["reconnects"] = 0, ["state_flips"] = 0, ["keepalive_ok"] = 0,
                ["stale_recover"] = 0,
            };

            void Bump(string key)
            {
                stats[key] = stats.GetValueOrDefault(key) + 1;
                totals[key] = totals.GetInt(key) + 1;
                try { StatsTotals.Save(totals); } catch { }
            }

            var persistedIndex = State.Load().GetString("userIndex");
            var startedAt = Environment.TickCount64 / 1000.0;
            var lastHeartbeat = 0.0;
            var lastKeepalive = 0.0;
            var failStreak = 0;
            var staleStreak = 0;
            var staleNotified = false;
            var portalOk = false;
            var prevOnline = (bool?)null;
            var pauseLogged = 0L;
            var blockedReason = "";
            var authClean = false;
            double? lastUpdateCheck = null;
            ready?.Invoke();

            while (true)
            {
                try
                {
                    if (_stopRequested) return 0;
                    // 等待期间保存的配置只在轮次边界切换，不能把新密码与旧门户混用。
                    if (!AppInfo.IsServiceMode && AccountStamp() != _loadedAt)
                    {
                        var stamp = AccountStamp();
                        var (next, password) = Config.ReadAccount();
                        if (next.GetString("username").Length == 0 || string.IsNullOrEmpty(password))
                        {
                            Log.Warn("新配置或凭据不可用，暂停认证等待重试");
                            if (Wait(listener, 5, watchConfig: false) == "STOP") return 0;
                            continue;
                        }
                        _loadedAt = stamp;
                        _liveCfg = cfg = next;
                        client = new PortalClient(cfg);
                        cred = password;
                        username = cfg.GetString("username");
                        interval = cfg.GetInt("interval");
                        retry = cfg.GetInt("retry_interval");
                        maxInterval = cfg.GetInt("max_interval");
                        offlineInterval = cfg.GetInt("offline_interval");
                        keepaliveIv = cfg.GetInt("keepalive_interval");
                        verifyIv = cfg.GetInt("verify_interval");
                        recheckIv = cfg.GetInt("recheck_interval");
                        persistedIndex = State.Load().GetString("userIndex");
                        portalOk = authClean = staleNotified = false;
                        failStreak = staleStreak = 0;
                        blockedReason = "";
                        prevOnline = null;
                        Log.Info("用户守护已重新加载配置，检测周期={0}s", interval);
                    }
                    stats["loops"]++;

                    if (!portalOk)
                    {
                        if (!client.PortalReachable())
                        {
                            var wait = Backoff.ProbeWait(failStreak, offlineInterval, maxInterval);
                            if (failStreak == 0)
                                Log.Info("未检测到校园网门户（不在 iHBUT 网络），守护静默等待，不会尝试认证");
                            else if (failStreak % 10 == 1)
                                Log.Info("仍不在校园网：已连续 {0} 次探测不到门户，退避等待 {1}s", failStreak, wait);
                            failStreak++;
                            var (exit, _) = Backoff.WaitWithSignals(wait, recheckIv,
                                seg => Wait(listener, seg),
                                () => client.PortalReachable());
                            if (exit == Backoff.Exit.Stop) return 0;
                            if (exit == Backoff.Exit.Probed)
                                Log.Info("检测到校园网门户，提前结束退避，立即重连");
                            continue;
                        }
                        portalOk = true;
                        if (failStreak > 0)
                        {
                            Bump("state_flips");
                            failStreak = 0;
                            Log.Info("校园网门户已恢复，重置检测退避，立即重试");
                        }
                    }

                    var (online, loginPage) = client.CheckAuthentication();

                    if (online != prevOnline)
                    {
                        if (online == true && prevOnline == false)
                            EventLog.Record("restored", "网络已恢复在线");
                        else if (online == false && prevOnline == true)
                        {
                            if (LogoutPause.Left() > 0)
                                EventLog.Record("offline", "手动下线中，静默期内不会自动重连");
                            else
                                EventLog.Record("lost", "检测到未认证，正在自动重连…");
                        }
                        else if (online == null && prevOnline != null)
                            EventLog.Record("offline", "公网探测无结论，等待复核门户状态…");
                        prevOnline = online;
                    }

                    if (online == true)
                    {
                        if (!authClean)
                        {
                            ClearAuthIssues();
                            authClean = true;
                        }

                        // 联网/认证成功后再做版本检测（没有网络不可能查到更新）
                        var updateNow = Environment.TickCount64 / 1000.0;
                        if (lastUpdateCheck == null || updateNow - lastUpdateCheck >= 6 * 3600)
                        {
                            lastUpdateCheck = updateNow;
                            CheckUpdateNoticeAsync();
                        }

                        if (failStreak > 0) Log.Info("网络已恢复");
                        failStreak = 0;
                        staleStreak = 0;
                        staleNotified = false;
                        blockedReason = "";

                        var now = Environment.TickCount64 / 1000.0;
                        persistedIndex = State.Load().GetString("userIndex");
                        if (LogoutPause.Left() == 0 && !string.IsNullOrEmpty(persistedIndex)
                            && now - lastKeepalive >= keepaliveIv)
                        {
                            lastKeepalive = now;
                            try
                            {
                                var kr = client.Keepalive(persistedIndex);
                                if (kr != null && kr.GetString("result").ToLowerInvariant() == "success")
                                {
                                    Bump("keepalive_ok");
                                    if (AppInfo.IsServiceMode)
                                    {
                                        var details = PortalClient.DisplayInfo(client.OnlineInfo(persistedIndex));
                                        if (details.Count > 0) State.Update(new JsonObject { ["online_info"] = details });
                                    }
                                }
                                else
                                {
                                    Log.Info("keepalive 续约未成功（{0}），立即复核在线状态…",
                                        kr == null ? "无响应" : Utils.SafeMessage(kr));
                                    var (online2, _) = client.CheckOnline();
                                    if (online2 == false) continue;
                                }
                            }
                            catch
                            {
                                lastKeepalive = now;
                            }
                        }

                        if (now - lastHeartbeat >= 300)
                        {
                            lastHeartbeat = now;
                            Log.Info("存活心跳 | 已运行 {0} | 在线 | 累计登录成功={1} 失败={2}（本次运行 +{3}/+{4}）",
                                Utils.FmtUptime(now - startedAt),
                                totals.GetInt("login_ok"), totals.GetInt("login_fail"),
                                stats["login_ok"], stats["login_fail"]);
                        }

                        if (Wait(listener, interval) == "STOP") return 0;
                        continue;
                    }

                    if (online == null)
                    {
                        portalOk = client.PortalReachable();
                        var wait = Backoff.ProbeWait(failStreak, offlineInterval, maxInterval);
                        if (failStreak == 0)
                            Log.Info("公网探测无结论，{0}，等待重试…",
                                portalOk ? "门户可达但页面不满足认证条件" : "校园网门户不可达");
                        else if (failStreak % 10 == 1)
                            Log.Info("公网探测仍无结论：已连续 {0} 次，退避等待 {1}s", failStreak, wait);
                        failStreak++;

                        var (exit, _) = Backoff.WaitWithSignals(wait, recheckIv,
                            seg => Wait(listener, seg),
                            () => client.CheckOnline().Online != null);
                        if (exit == Backoff.Exit.Stop) return 0;
                        if (exit == Backoff.Exit.Probed)
                            Log.Info("公网探测已有结果，提前结束复核，立即复核");
                        continue;
                    }

                    // ---- 手动下线静默期：不自动登回 ----
                    if (_stopRequested) return 0;
                    var left = LogoutPause.Left();
                    if (left > 0)
                    {
                        var deadline = Utils.Now() + left;
                        if (pauseLogged != deadline)
                        {
                            pauseLogged = deadline;
                            Log.Info("处于「手动下线」静默期（剩 {0}s），不自动登录；" +
                                     "点界面「立即连接」或执行 login 可提前恢复", left);
                        }
                        if (Wait(listener, Math.Min(left, interval)) == "STOP") return 0;
                        continue;
                    }
                    pauseLogged = 0;

                    Log.Info("检测到未认证，开始登录…");
                    // 服务刚认证完、用户态守护紧接着起来时，别重复提交凭据（20 秒窗口）
                    if (AuthGate.ShouldSkipForUser())
                    {
                        Log.Info("系统服务 {0} 秒内刚完成认证（归属 {1}），本轮登录取消",
                            AuthGate.ServiceWindow, AuthGate.CurrentOwner());
                        if (Wait(listener, interval) == "STOP") return 0;
                        continue;
                    }
                    if (!AppInfo.IsServiceMode && AccountStamp() != _loadedAt) continue;
                    var res = client.Login(username, cred, loginPage: loginPage);
                    if (res.GetString("result") == "success")
                    {
                        var candidate = res.GetString("userIndex");
                        Log.Info("门户已接受登录，等待联网复核");
                        if (Wait(listener, verifyIv) == "STOP") return 0;
                        if (LogoutPause.Left() > 0 || (!AppInfo.IsServiceMode && AccountStamp() != _loadedAt)) continue;
                        var (online3, _) = client.CheckOnline();
                        if (online3 == false)
                        {
                            staleStreak++;
                            Bump("stale_recover");
                            Log.Warn("登录后复核未通过（疑似门户残留会话/认证异常，连续第 {0} 次），先主动下线清理再重新认证…",
                                staleStreak);
                            var (loOk, loMsg) = LogoutStale(client, candidate.Length > 0 ? candidate : persistedIndex, username, cred);
                            if (!loOk) Log.Warn("主动下线未确认：{0}", loMsg);
                            if (staleStreak >= 3 && !staleNotified)
                            {
                                staleNotified = true;
                                Notify.System("校园网认证异常", "门户返回成功但会话未建立（残留会话），已自动清理并重试",
                                    10, true, NotifyTopics.AuthError);
                            }
                            if (Wait(listener, interval) == "STOP") return 0;
                            continue;
                        }
                        if (online3 == null)
                        {
                            Log.Info("登录后联网复核无结论，等待下一轮检测");
                            if (Wait(listener, interval) == "STOP") return 0;
                            continue;
                        }
                        Bump("login_ok");
                        // 记录这次认证由谁完成：服务态还是用户态（界面据此决定通知配色/来源）
                        AuthGate.Mark(AppInfo.IsServiceMode ? AuthGate.Service : AuthGate.User);
                        ClearAuthIssues();
                        authClean = true;
                        if (failStreak > 0)
                        {
                            Bump("reconnects");
                            Log.Info("断线自动重连成功（累计自动重连 {0} 次）", stats["reconnects"]);
                        }
                        failStreak = 0;

                        persistedIndex = candidate;
                        var info = client.OnlineInfo();
                        State.Update(new JsonObject
                        {
                            ["userIndex"] = persistedIndex,
                            ["loginTime"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                            ["online_info"] = PortalClient.DisplayInfo(info),
                        }, "last_error");
                        var extra = "";
                        if (info != null)
                        {
                            extra = $" | IP={info.GetString("userIp", "?")} 服务={info.GetString("service", "?")}" +
                                    $" 套餐={info.GetString("userGroup", "?")}";
                        }
                        var source = AppInfo.IsServiceMode ? "系统服务" : "用户守护";
                        Log.Info("登录成功（{0}）{1}", source, extra);
                        EventLog.Record("login_ok", "认证成功（" + source + "）" + extra);
                        if (!AppInfo.IsServiceMode) Notify.Custom(new NotifyRequest
                        {
                            Kind = NotifyKind.Success,
                            Topic = NotifyTopics.AuthOkUser,
                            Title = "网络已连接",
                            Message = "校园网认证成功",
                            Context = Diagnostic(cfg),
                            AutoCloseSeconds = 6,
                        });
                        if (Wait(listener, interval) == "STOP") return 0;
                        continue;
                    }

                    // ---- 登录失败 ----
                    Bump("login_fail");
                    failStreak++;
                    authClean = false;
                    var blocked = res.GetString("_blocked");
                    if (blocked.Length > 0)
                    {
                        if (blocked != blockedReason)
                        {
                            blockedReason = blocked;
                            Log.Error("无法自动认证：{0}", blocked);
                            EventLog.Record("blocked", "无法自动认证：" + blocked);
                            State.Update(new JsonObject
                            {
                                ["last_error"] = new JsonObject
                                {
                                    ["t"] = Utils.Now(),
                                    ["msg"] = blocked,
                                },
                            });
                            Notify.Custom(new NotifyRequest
                            {
                                Kind = NotifyKind.Error,
                                Topic = NotifyTopics.AuthError,
                                Title = "需要人工认证",
                                Message = blocked,
                                Context = Diagnostic(cfg),
                                ShowOpenSettings = true,
                                AutoCloseSeconds = 30,
                            });
                        }
                        var blockedWait = Math.Max(maxInterval, 1800);
                        Log.Error("按门户改造处理：{0}s 后再试一次（其间不会反复提交凭据）", blockedWait);
                        if (Wait(listener, blockedWait) == "STOP") return 0;
                        continue;
                    }
                    blockedReason = "";

                    var msg = res.GetString("message");
                    var hint = res.GetString("_hint");
                    var display = msg + (hint.Length > 0 ? $"（{hint}）" : "");
                    var waitFail = Backoff.LoginWait(failStreak, retry, maxInterval);
                    Log.Error("登录失败: {0}{1} | 累计失败={2} | 下次重试={3}s",
                        msg, hint.Length > 0 ? $"（{hint}）" : "",
                        stats["login_fail"], waitFail);
                    EventLog.Record("login_fail", "登录失败：" + (msg.Length > 0 ? msg : hint));

                    var prevMsg = (State.Load()["last_error"] as JsonObject)
                        ?.GetString("msg") ?? "";
                    if (display.Length > 0 && display != prevMsg)
                    {
                        State.Update(new JsonObject
                        {
                            ["last_error"] = new JsonObject
                            {
                                ["t"] = Utils.Now(),
                                ["msg"] = display,
                            },
                        });
                        Notify.Custom(new NotifyRequest
                        {
                            Kind = NotifyKind.Error,
                            Topic = NotifyTopics.AuthError,
                            Title = "认证失败",
                            Message = display,
                            Context = Diagnostic(cfg),
                            ShowOpenSettings = true,
                            AutoCloseSeconds = 30,
                        });
                    }

                    if (new[] { "PASS", "密码", "USER", "账号", "EXIST", "FORBIDDEN" }
                        .Any(k => msg.Contains(k, StringComparison.Ordinal)))
                    {
                        Log.Error("疑似账号/密码问题，请运行 setup 重新配置");
                        waitFail = Math.Min(retry * 20, maxInterval);
                    }

                    if (Wait(listener, waitFail) == "STOP") return 0;
                }
                catch (Exception e)
                {
                    Log.Error("守护循环异常: {0}", e.Message);
                    if (Wait(listener, 10) == "STOP") return 0;
                }
            }
        }
        finally
        {
            lifetime.Cancel();
            if (totals != null) StatsTotals.Save(totals, minGap: 0);
            _liveCfg = null;
            try { listener.Stop(); } catch { }
            RemovePid();
        }
    }

    private static (bool Ok, string Message) LogoutStale(PortalClient client, string? ui,
        string username, string password)
    {
        try
        {
            var res = client.Logout(ui, forceByCred: true, username: username, password: password);
            var ok = res.GetString("result").ToLowerInvariant() == "success";
            return (ok, Utils.SafeMessage(res));
        }
        catch (Exception e)
        {
            return (false, e.Message);
        }
    }

    /// <summary>
    /// 可中断等待：STOP 返回 "STOP"，CHECK 返回 "CHECK"，超时返回 null。
    /// 空连接/VER/NOTIFY 不打断等待。
    /// </summary>
    private static string? Wait(TcpListener listener, double seconds, bool watchConfig = true)
    {
        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(0, seconds));
        var checkAt = 0L;
        while (true)
        {
            if (_stopRequested) return "STOP";
            if (watchConfig && !AppInfo.IsServiceMode && Environment.TickCount64 >= checkAt)
            {
                checkAt = Environment.TickCount64 + 1000;
                if (AccountStamp() != _loadedAt) return "CHECK";
            }
            var remain = deadline - DateTime.UtcNow;
            if (remain <= TimeSpan.Zero) return null;
            if (!listener.Pending())
            {
                Thread.Sleep((int)Math.Min(100, remain.TotalMilliseconds));
                continue;
            }

            try
            {
                using var client = listener.AcceptTcpClient();
                var stream = client.GetStream();
                stream.ReadTimeout = 300;
                var (command, arg) = ReadCommand(stream);
                if (command == "STOP")
                {
                    Reply(stream, "OK");
                    return "STOP";
                }
                if (command == "CHECK")
                {
                    Reply(stream, "OK");
                    return "CHECK";
                }
                if (command == "VER")
                {
                    Reply(stream, $"OK {AppInfo.Version}\t{AppInfo.ExePath}\t" +
                                  $"mode={(AppInfo.IsServiceMode ? "service" : "user")}");
                    continue;
                }
                if (command == "NOTIFY")
                {
                    Notify.Custom(new NotifyRequest
                    {
                        Kind = NotifyKind.Success,
                        Topic = NotifyTopics.Test,
                        Title = "通知测试",
                        Message = "守护进程自绘横幅正常",
                        Context = Diagnostic(Config.Load()),
                        AutoCloseSeconds = 6,
                    });
                    Reply(stream, "OK");
                    continue;
                }
                if (command == "NOTIFYERR")
                {
                    // 隐藏测试指令：验证带按钮的错误卡（示例信息，不含真实账号）
                    Notify.Custom(new NotifyRequest
                    {
                        Kind = NotifyKind.Error,
                        Topic = NotifyTopics.Test,
                        Title = "认证失败（测试）",
                        Message = "门户登录页已启用验证码，无法自动认证",
                        Context = "门户 10.0.0.1:80 · 学号 1234567890 · 运营商 自动",
                        ShowOpenSettings = true,
                        AutoCloseSeconds = 20,
                    });
                    Reply(stream, "OK");
                    continue;
                }
                if (command == "SNAP")
                {
                    Reply(stream, SnapshotJson(_liveCfg ?? Config.Load()));
                    continue;
                }
                if (command == "CONFIG")
                {
                    var (cfgOk, cfgMsg) = ApplyConfig(Config.Load(), arg,
                        allowRemote: !AppInfo.IsServiceMode);
                    Reply(stream, cfgOk ? "OK" : "ERR " + cfgMsg);
                    if (cfgOk) return "CHECK";
                    continue;
                }
                // 空连接/未知指令：不打断
            }
            catch
            {
                // 连接异常忽略，继续等待
            }
        }
    }

    /// <summary>
    /// 读取一条控制指令：首个空格前是动词（转大写），其后保持原文——
    /// CONFIG 后面跟的是 JSON，整条大写会把键名/值全毁掉。缓冲区从 64 提到 8KB。
    /// </summary>
    private static (string Verb, string Arg) ReadCommand(NetworkStream stream)
    {
        var buffer = new byte[8192];
        var total = 0;
        try { total = stream.Read(buffer, 0, buffer.Length); } catch { }
        if (total <= 0) return ("", "");
        var raw = Encoding.UTF8.GetString(buffer, 0, total).Trim();
        var space = raw.IndexOf(' ');
        return space < 0
            ? (raw.ToUpperInvariant(), "")
            : (raw[..space].ToUpperInvariant(), raw[(space + 1)..]);
    }

    /// <summary>给界面用的状态快照（单行 JSON；事件只取最后 8 条，避免回执过大）。</summary>
    public static string SnapshotJson(JsonObject cfg)
    {
        var st = State.Load();
        var tail = new JsonArray();
        if (st["events"] is JsonArray events)
        {
            foreach (var e in events.Skip(Math.Max(0, events.Count - 8))) tail.Add(e?.DeepClone());
        }

        return new JsonObject
        {
            ["mode"] = AppInfo.IsServiceMode ? AuthGate.Service : AuthGate.User,
            ["version"] = AppInfo.Version,
            ["pid"] = Environment.ProcessId,
            ["portal"] = cfg.GetString("portal_host") + ":" + cfg.GetInt("portal_port", 80),
            // 控制通道同机任何进程都能连，账号必须脱敏
            ["username"] = Utils.MaskUser(cfg.GetString("username")),
            ["auth_owner"] = AuthGate.CurrentOwner(),
            ["auth_at"] = AuthGate.LastAuthAt(),
            ["auth_epoch"] = st.GetInt64("auth_epoch"),
            ["info"] = PortalClient.DisplayInfo(st["online_info"] as JsonObject),
            ["logout_pause"] = cfg.GetInt("logout_pause", 600),
            [AppInfo.LogoutPauseKey] = st.GetInt64(AppInfo.LogoutPauseKey),
            ["last_error"] = st["last_error"]?.DeepClone(),
            ["stats"] = StatsTotals.Load().DeepClone(),
            ["events"] = tail,
        }.ToJsonString();
    }

    /// <summary>
    /// 旧版用户守护 CONFIG 只接受检测参数，服务态拒绝该命令。
    /// </summary>
    public static (bool Ok, string Message) ApplyConfig(JsonObject cfg, string payload,
        bool allowRemote = true)
    {
        // 服务态不接受远程改配置：47667 是本机任意进程可连的，改 portal_host 等于
        // 让别人指定"把校园网密码发给谁"。服务态配置只走提权助手写文件。
        if (!allowRemote) return (false, "服务态不接受远程配置（请通过管理员安装/卸载流程写入）");
        try
        {
            if (JsonNode.Parse(payload) is not JsonObject incoming)
                return (false, "配置必须是 JSON 对象");

            if (incoming.Any(kv => kv.Key is not ("interval" or "offline_interval" or "retry_interval"
                or "max_interval" or "timeout" or "probe_timeout" or "keepalive_interval" or "verify_interval" or "recheck_interval")))
                return (false, "控制通道仅接受检测参数");
            var saved = Config.Edit(merged =>
            {
                foreach (var kv in incoming) merged[kv.Key] = kv.Value?.DeepClone();
            });
            if (!saved) return (false, "配置写入失败");
            var clean = Config.Load();
            foreach (var kv in incoming) cfg[kv.Key] = clean[kv.Key]?.DeepClone();
            Log.Info("收到界面下发的配置更新（{0} 项），已生效", incoming.Count);
            return (true, "");
        }
        catch (Exception e)
        {
            return (false, e.Message);
        }
    }

    private static void Reply(NetworkStream stream, string text)
    {
        try
        {
            stream.Write(Encoding.UTF8.GetBytes(text));            stream.Flush();
        }
        catch { }
    }
}
