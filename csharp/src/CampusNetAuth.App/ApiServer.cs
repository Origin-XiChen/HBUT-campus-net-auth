using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CampusNetAuth;

namespace CampusNetAuth.App;

/// <summary>本地管理 API（自建 TCP HTTP 服务）：token + Host 校验，端点与 Python 版对齐。</summary>
public sealed class ApiServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Dictionary<string, TaskEntry> _tasks = new();
    private readonly object _lock = new();
    private (long Time, string Host, int Port, string Index, bool? Online, JsonObject Info, bool? Portal)? _probe;
    private int _probeGeneration;
    private bool _probeRefreshing;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private readonly bool _firstDeploy;
    private readonly List<string> _foreignFiles;

    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    public int Port { get; private set; }

    public event Action<string>? WindowAction;
    internal Func<(bool? Online, JsonObject Info, bool? Portal)>? ProbeOverride { get; set; }

    private sealed class TaskEntry
    {
        public string Status = "running";
        public string Output = "";
        public string Kind = "";
    }

    public ApiServer(bool firstDeploy, List<string> foreignFiles)
    {
        _firstDeploy = firstDeploy;
        _foreignFiles = foreignFiles;
    }

    public string Start()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loop = Task.Run(() => MiniHttp.ServeAsync(_listener, Handle, token));
        Log.Info("本地管理接口已启动：{0}", Url);
        return Url;
    }

    public string Url => $"http://127.0.0.1:{Port}/?token={Token}";

    private MiniHttpResponse Handle(MiniHttpRequest request)
    {
        var host = request.Headers.GetValueOrDefault("Host", "");
        if (!host.Equals($"127.0.0.1:{Port}", StringComparison.OrdinalIgnoreCase)
            && !host.Equals($"localhost:{Port}", StringComparison.OrdinalIgnoreCase))
        {
            return MiniHttp.Text(403, "text/plain", "forbidden host");
        }

        if (request.Path == "/")
        {
            if (request.QueryValue("token") != Token)
                return MiniHttp.Text(403, "text/plain", "forbidden");
            return MiniHttp.Text(200, "text/html; charset=utf-8", UiResource.ReadIndexHtml());
        }

        if (!request.Path.StartsWith("/api/", StringComparison.Ordinal))
            return MiniHttp.Text(404, "text/plain", "not found");

        if (request.Headers.GetValueOrDefault("X-CNA-Token", "") != Token)
            return JsonResponse(new JsonObject { ["ok"] = false, ["error"] = "forbidden" }, 403);

        var data = ParseBody(request.Body);
        return Dispatch(request, data);
    }

    private static JsonObject ParseBody(byte[] body)
    {
        if (body.Length == 0) return new JsonObject();
        try
        {
            return JsonNode.Parse(Encoding.UTF8.GetString(body)) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    private static int _statusHits;

    private MiniHttpResponse Dispatch(MiniHttpRequest request, JsonObject data)
    {
        var path = request.Path;
        if (path == "/api/status" && Interlocked.Increment(ref _statusHits) == 1)
        {
            // 无截屏验证用：WebView2 页面加载后会立刻轮询一次状态
            Log.Info("界面已开始轮询状态（WebView2 页面已加载）");
        }
        switch (path)
        {
            case "/api/status":
                return JsonResponse(BuildStatus());
            case "/api/config":
                if (request.Method == "GET")
                    return JsonResponse(new JsonObject { ["ok"] = true, ["cfg"] = Config.Load() });
                if (data.ContainsKey("username"))
                    return JsonResponse(new JsonObject { ["ok"] = false, ["error"] = "请在连接页一并保存账号和密码" });
                var saved = Config.Edit(cfg =>
                {
                    foreach (var kv in data)
                    {
                        if (kv.Key == "notify" && kv.Value is JsonObject changes)
                        {
                            foreach (var item in changes) cfg["notify"]![item.Key] = item.Value?.DeepClone();
                        }
                        else if (kv.Key is "service" or "proxy_guard" or "dev_mode" or "update_channel"
                            or "experimental_service" or "interval" or "offline_interval" or "retry_interval"
                            or "max_interval" or "timeout") cfg[kv.Key] = kv.Value?.DeepClone();
                    }
                });
                return JsonResponse(new JsonObject
                {
                    ["ok"] = saved,
                    ["error"] = saved ? null : "配置写入失败，请检查目录权限或磁盘空间",
                    ["service_installed"] = ServiceControl.IsInstalled(),
                });
            case "/api/connect":
                return JsonResponse(Connect(data));
            case "/api/service/status":
            {
                var snap = ServiceControl.Query();
                var dev = ServiceAllowed();
                return JsonResponse(new JsonObject
                {
                    ["ok"] = true,
                    // 界面判定以这个字段为准（state 保留给旧前端）
                    ["installed"] = snap.Installed,
                    ["state"] = snap.Installed ? "installed" : "not_installed",
                    // 只对开发版开放：正式版用户不该因为点了按钮就把服务装上
                    ["supported"] = dev,
                    ["reason"] = dev ? ""
                        : "开机认证是实验性功能：请到「设置 → 开发人员设置」打开开关",
                    ["running"] = snap.Running,
                    ["scm_state"] = snap.State,
                    ["pid"] = snap.Pid,
                    ["start_type"] = snap.StartType,
                    ["version"] = snap.Version,
                    ["data_dir"] = AppInfo.ServiceDataDir,
                    ["credential"] = ServiceCredential.Kind.ToString(),
                    ["error"] = snap.Error,
                });
            }
            case "/api/service/install":
            case "/api/service/sync":
            case "/api/service/uninstall":
            case "/api/service/restart":
                if (!ServiceAllowed())
                    return JsonResponse(new JsonObject
                    {
                        ["ok"] = false,
                        ["message"] = "开机认证是实验性功能：请先到「设置 → 开发人员设置」打开开关",
                    });
                // 已装服务时别为了弹一句"已安装"去要一次管理员权限
                var opVerb = path[(path.LastIndexOf('/') + 1)..];
                if (opVerb == "install" && ServiceControl.IsInstalled())
                    return JsonResponse(new JsonObject
                    {
                        ["ok"] = false,
                        ["message"] = "服务已安装。要重装请先「卸载服务」。",
                    });
                return JsonResponse(StartServiceOp(opVerb));

            case "/api/service/start":
                if (!ServiceAllowed())
                    return JsonResponse(new JsonObject
                    {
                        ["ok"] = false,
                        ["message"] = "开机认证是实验性功能：请先到「设置 → 开发人员设置」打开开关",
                    });
                var (startOk, startMsg) = ServiceControl.StartService();
                return JsonResponse(new JsonObject { ["ok"] = startOk, ["message"] = startMsg });

            case "/api/service/op":
                return JsonResponse(_svcOp?.DeepClone() as JsonObject ?? new JsonObject
                {
                    ["running"] = false,
                    ["message"] = "",
                });
            case "/api/logout":
                var logout = UserConnection.Logout();
                InvalidateProbe();
                return JsonResponse(logout);
            case "/api/log":
            {
                var n = 200;
                if (int.TryParse(request.QueryValue("n"), out var parsed)) n = parsed;
                var scope = request.QueryValue("scope") ?? "user";
                if (scope is not ("user" or "service"))
                    return JsonResponse(new JsonObject { ["ok"] = false, ["error"] = "未知日志来源" }, 400);
                var logPath = scope == "service"
                    ? Path.Combine(AppInfo.ServiceDataDir, "campusnet.log")
                    : AppInfo.LogPath;
                return JsonResponse(new JsonObject
                {
                    ["ok"] = true,
                    ["scope"] = scope,
                    ["text"] = TailLog(logPath, n),
                });
            }
            case "/api/task":
                return JsonResponse(TaskStatus(request.QueryValue("id") ?? ""));
            case "/api/daemon/start":
                DaemonGuard.ClearManualStop();
                return JsonResponse(new JsonObject { ["ok"] = Daemon.Start() });
            case "/api/daemon/stop":
            {
                var ok = Daemon.Stop();
                if (ok) DaemonGuard.MarkManualStop();
                return JsonResponse(new JsonObject { ["ok"] = ok });
            }
            case "/api/daemon/restart":
                DaemonGuard.ClearManualStop();
                Daemon.Stop();
                Thread.Sleep(800);
                return JsonResponse(new JsonObject { ["ok"] = Daemon.Start() });
            case "/api/daemon/refresh":
                DaemonGuard.ClearManualStop();
                return JsonResponse(new JsonObject { ["id"] = StartTask(DaemonRefreshTask, "daemon_refresh") });
            case "/api/autostart/install":
            {
                var ok = Autostart.Install();
                if (ok)
                {
                    // 启用自启意味着希望后台常驻：顺手拉起守护并解除手动停止标记
                    DaemonGuard.ClearManualStop();
                    if (!Daemon.IsRunning()) Daemon.Start();
                }
                return JsonResponse(new JsonObject { ["ok"] = ok, ["message"] = "开机自启已启用" });
            }
            case "/api/autostart/uninstall":
                return JsonResponse(new JsonObject { ["ok"] = Autostart.Uninstall(), ["message"] = "开机自启已移除" });
            case "/api/proxy/off":
            {
                var (ok, changed, before) = ProxyGuard.Disable("界面手动关闭");
                return JsonResponse(new JsonObject
                {
                    ["ok"] = ok,
                    ["changed"] = changed,
                    ["before"] = ProxyJson(before),
                    ["proxy"] = ProxyJson(ProxyGuard.GetState()),
                });
            }
            case "/api/proxy/restore":
            {
                var (ok, msg) = ProxyGuard.Restore();
                return JsonResponse(new JsonObject
                {
                    ["ok"] = ok,
                    ["message"] = msg,
                    ["proxy"] = ProxyJson(ProxyGuard.GetState()),
                });
            }
            case "/api/update/check":
                return JsonResponse(new JsonObject
                {
                    ["ok"] = true,
                    ["update"] = AppInfo.IsInstalled
                        ? VelopackUpdater.CheckInfo(force: true)
                        : UpdateCheck.CheckLatest(force: true),
                });
            case "/api/update/open":
                return JsonResponse(new JsonObject { ["ok"] = UpdateCheck.OpenReleasePage() });
            case "/api/update/notes":
            {
                var ver = request.QueryValue("version") ?? "";
                var (ok, notes, error) = UpdateCheck.FetchNotes(ver);
                return JsonResponse(new JsonObject
                {
                    ["ok"] = ok,
                    ["notes"] = notes,
                    ["error"] = error,
                });
            }
            case "/api/update/mirrors":
                // 线路测速：安装版才支持；绿色版走 UpdateCheck 的资产直链
                return JsonResponse(UpdateMirrorDownloader.Test(
                    request.QueryValue("version"),
                    request.QueryValue("force") == "1"));
            case "/api/update/install":
            {
                var mirror = UpdateMirrors.Find(request.QueryValue("mirror"))?.Id
                             ?? UpdateMirrors.Direct.Id;
                return JsonResponse(new JsonObject
                {
                    // 下载任务只保留一个：弹窗重开/重复点击时复用同一次下载，避免 Velopack 锁冲突
                    ["id"] = StartUpdateTask(() => AppInfo.IsInstalled
                        ? VelopackUpdater.DownloadAndApply(mirror) : UpdateInstallTask()),
                });
            }
            case "/api/upgrade/apply":
                return JsonResponse(new JsonObject { ["id"] = StartTask(UpgradeTask, "upgrade") });
            case "/api/self-test":
                return JsonResponse(new JsonObject { ["id"] = StartTask(SelfTestTask, "self_test") });
            case "/api/health":
                return JsonResponse(new JsonObject { ["id"] = StartTask(HealthTask, "health") });
            case "/api/notify-test":
            {
                var uiOk = false;
                var daemonOk = false;
                var daemonMsg = "守护未运行";
                var via = "ui";
                if (Daemon.IsRunning())
                {
                    try
                    {
                        using var c = new TcpClient();
                        c.Connect("127.0.0.1", AppInfo.SingletonPort);
                        var s = c.GetStream();
                        s.ReadTimeout = 2000;
                        s.Write(Encoding.UTF8.GetBytes("NOTIFY"));
                        var buf = new byte[32];
                        var n = s.Read(buf, 0, buf.Length);
                        daemonOk = n > 0 && Encoding.UTF8.GetString(buf, 0, n).StartsWith("OK");
                        daemonMsg = daemonOk ? "" : "守护无回执";
                        if (daemonOk) via = "daemon";
                    }
                    catch (Exception e)
                    {
                        daemonMsg = e.Message;
                    }
                }
                if (!daemonOk)
                {
                    // 守护没跑：由界面进程发同款自绘横幅（同样走 NotificationUi）
                    uiOk = Notify.Custom(new NotifyRequest
                    {
                        Kind = NotifyKind.Success,
                        Topic = NotifyTopics.Test,
                        Title = "通知测试",
                        Message = "界面进程自绘横幅正常",
                        AutoCloseSeconds = 6,
                    });
                    via = "ui";
                }
                return JsonResponse(new JsonObject
                {
                    ["ok"] = daemonOk || uiOk,
                    ["ui_ok"] = uiOk,
                    ["daemon_ok"] = daemonOk,
                    ["daemon_msg"] = daemonMsg,
                    ["via"] = via,
                });
            }
            case "/api/open-dir":
                try
                {
                    Process.Start(new ProcessStartInfo(AppInfo.BaseDir) { UseShellExecute = true });
                    return JsonResponse(new JsonObject { ["ok"] = true });
                }
                catch (Exception e)
                {
                    return JsonResponse(new JsonObject { ["ok"] = false, ["error"] = e.Message });
                }
            case "/api/diagnose":
                return JsonResponse(Diagnose());
            case "/api/uninstall":
                return JsonResponse(LaunchUninstall());
            case "/api/window":
                WindowAction?.Invoke(data.GetString("action"));
                return JsonResponse(new JsonObject { ["ok"] = true });
            default:
                return JsonResponse(new JsonObject { ["ok"] = false, ["error"] = "unknown endpoint" });
        }
    }

    // ---------- 状态 ----------
    private void Probe(PortalClient client, string index,
        out bool? online, out JsonObject info, out bool? portal, out bool pending)
    {
        int generation;
        (long Time, string Host, int Port, string Index, bool? Online, JsonObject Info, bool? Portal)? cached;
        lock (_lock)
        {
            cached = _probe is { } value && value.Host == client.Host && value.Port == client.Port
                && value.Index == index ? value : null;
            if (cached is { } fresh && Utils.Now() - fresh.Time < 5)
            {
                online = fresh.Online;
                info = (JsonObject)fresh.Info.DeepClone();
                portal = fresh.Portal;
                pending = false;
                return;
            }

            pending = true;
            generation = _probeGeneration;
            if (_probeRefreshing)
            {
                online = cached?.Online;
                info = cached == null ? new JsonObject() : (JsonObject)cached.Value.Info.DeepClone();
                portal = cached?.Portal;
                return;
            }
            _probeRefreshing = true;
        }

        // Http.Request is synchronous; keep a slow portal probe off the request pool as well as off the API response.
        _ = Task.Factory.StartNew(() =>
        {
            bool? result = null;
            bool? reachable = null;
            JsonObject details = new();
            try
            {
                if (ProbeOverride is { } injected)
                {
                    (result, details, reachable) = injected();
                }
                else
                {
                    (result, _) = client.CheckOnline();
                    if (result == null) reachable = client.PortalReachable();
                    if ((result == true || reachable == true) && index.Length > 0)
                        details = PortalClient.DisplayInfo(client.OnlineInfo(index));
                }
            }
            catch (Exception e)
            {
                Log.Debug("界面状态探测失败：{0}", e.GetType().Name);
            }
            lock (_lock)
            {
                if (generation != _probeGeneration) return;
                _probe = (Utils.Now(), client.Host, client.Port, index, result, details, reachable);
                _probeRefreshing = false;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        online = cached?.Online;
        info = cached == null ? new JsonObject() : (JsonObject)cached.Value.Info.DeepClone();
        portal = cached?.Portal;
    }

    private JsonObject BuildStatus()
    {
        var cfg = Config.Load();
        var client = new PortalClient(cfg);
        var st = State.Load();
        var svc = ServiceControl.Query();
        Probe(client, svc.Running ? "" : st.GetString("userIndex"),
            out var online, out var info, out var portal, out var probePending);
        var running = Daemon.IsRunning();
        var (stale, daemonVer, _) = Daemon.Stale(running);
        var (candidate, candidateVer) = Upgrade.FindCandidate();

        var netText = online switch
        {
            true => "已连接",
            false => "未认证（被门户拦截）",
            null => portal == true ? "门户可达 · 探测无结论" : "不在校园网（门户不可达）",
        };

        var proxy = ProxyGuard.GetState();
        var foreign = new JsonArray();
        foreach (var f in _foreignFiles) foreign.Add(f);

        var status = new JsonObject
        {
            ["online"] = online,
            ["probe_pending"] = probePending,
            ["info"] = info,
            ["portal"] = portal,
            ["net_text"] = netText,
            ["host"] = $"{client.Host}:{client.Port}",
            ["interval"] = cfg.GetInt("interval", 30),
            ["cfg"] = cfg,
            ["service"] = cfg.GetString("service"),
            ["username"] = cfg.GetString("username"),
            ["app_version"] = AppInfo.Version,
            ["autostart"] = Autostart.Status(),
            ["autostart_health"] = new JsonArray(Autostart.Health().Ok, Autostart.Health().Reason),
            ["daemon"] = running,
            ["daemon_pid"] = ReadPid(),
            ["daemon_version"] = daemonVer,
            ["daemon_stale"] = stale,
            ["upgrade"] = candidate != null
                ? new JsonObject
                {
                    ["version"] = candidateVer,
                    ["name"] = Path.GetFileName(candidate),
                }
                : null,
            ["update"] = AppInfo.IsInstalled
                ? VelopackUpdater.GetInfoOrStartCheck()
                : UpdateCheck.Get(),
            // 安装版由 Velopack 的 Update.exe --uninstall 接管；绿色版没有独立卸载器
            ["install_mode"] = AppInfo.IsInstalled ? "installed" : "green",
            ["uninstaller"] = AppInfo.IsInstalled
                || File.Exists(Path.Combine(AppInfo.BaseDir, "CampusNetAuthUninstall.exe")),
            ["first_deploy"] = _firstDeploy,
            ["foreign_files"] = foreign,
            ["events"] = st["events"]?.DeepClone() ?? new JsonArray(),
            // 必须克隆：State 的节点仍挂在它的父对象上，直接塞进响应会抛
            // "The node already has a parent"
            ["stats"] = StatsTotals.Load().DeepClone(),
            ["last_error"] = st["last_error"]?.DeepClone(),
            ["auth_owner"] = st.GetString("auth_owner"),
            ["auth_at"] = st.GetInt64("auth_at"),
            ["source"] = "user",
            ["proxy"] = ProxyJson(proxy),
            ["proxy_guard"] = cfg.GetString("proxy_guard", "auto"),
            ["data_dir"] = AppInfo.DataDir,
            ["service_mode"] = svc.Installed ? "on" : "off",
            ["service_running"] = svc.Running,
            ["proxy_backup"] = st["proxy_backup"]?.DeepClone(),
        };

        // 服务托管时，事件/统计/最近认证都在服务进程里（数据目录也不同），
        // 界面不能读用户态那份，否则仪表盘永远是空的。
        if (svc.Running)
        {
            status["daemon_pid"] = svc.Pid;
            status["daemon_version"] = svc.Version;
            status["daemon"] = true;
            status["source"] = "service";
            status["auth_at"] = 0;
            status["auth_owner"] = "";
            status["stats"] = new JsonObject();
            status["events"] = new JsonArray();
            status["last_error"] = null;
            var snap = Daemon.ServiceSnapshot(svc.Pid);
            if (snap != null)
            {
                status["daemon_version"] = snap["version"]?.DeepClone();
                status["events"] = snap["events"]?.DeepClone() ?? new JsonArray();
                status["stats"] = snap["stats"]?.DeepClone();
                status["last_error"] = snap["last_error"]?.DeepClone();
                status["auth_owner"] = snap["auth_owner"]?.DeepClone();
                status["auth_at"] = snap["auth_at"]?.DeepClone();
                status["info"] = online == true ? PortalClient.DisplayInfo(snap["info"] as JsonObject) : new JsonObject();
                if (online == true) Notify.ServiceAuthOnce(snap);
            }
        }
        return status;
    }

    private static JsonObject ProxyJson(ProxyGuard.ProxyState s) => new()
    {
        ["enabled"] = s.Enabled,
        ["server"] = s.Server,
        ["pac"] = s.Pac,
        ["pac_wpad"] = s.PacWpad,
        ["active"] = s.Active,
        ["detail"] = s.Detail,
    };

    private static int ReadPid()
    {
        try
        {
            var text = File.ReadAllText(AppInfo.DaemonPidPath).Trim();
            return int.TryParse(text.Split('\n')[0].Trim(), out var pid) ? pid : 0;
        }
        catch
        {
            return 0;
        }
    }

    // ---------- 动作 ----------
    private JsonObject Connect(JsonObject data)
    {
        var fields = new JsonObject();
        if (data["host"] != null)
        {
            // 界面显示/提交的是 host:port；拆开存，否则会变成 host:80:80
            var (h, p) = Utils.ParseHostPort(data.GetString("host"));
            if (h == null) return new JsonObject { ["ok"] = false, ["error"] = "门户地址格式不正确" };
            fields["portal_host"] = h;
            if (p != null) fields["portal_port"] = p.Value;
        }
        if (data["username"] != null) fields["username"] = data["username"]!.DeepClone();
        if (data["service"] != null) fields["service"] = data["service"]!.DeepClone();
        if (data.Count > 0)
        {
            var saved = Config.SaveAccount(fields, data.GetString("password"));
            if (saved.Config == null) return new JsonObject { ["ok"] = false, ["error"] = saved.Error };
            InvalidateProbe();
        }
        var (cfg, cred) = Config.ReadAccount();
        if (string.IsNullOrEmpty(cfg.GetString("username")) || string.IsNullOrEmpty(cred))
            return new JsonObject { ["ok"] = false, ["error"] = "尚未配置账号密码" };

        var serviceInstalled = ServiceControl.IsInstalled();
        var resume = LogoutPause.Coordinate(false, 0);
        if (!resume.Ok) return new JsonObject
        {
            ["ok"] = false, ["error"] = resume.Error, ["saved"] = data.Count > 0, ["service_installed"] = serviceInstalled,
        };
        var client = new PortalClient(cfg);

        var (online, _) = client.CheckOnline();
        if (online == true)
        {
            InvalidateProbe();
            return new JsonObject { ["ok"] = true, ["result"] = "already_online", ["service_installed"] = serviceInstalled };
        }
        var res = client.Login(cfg.GetString("username"), cred);
        InvalidateProbe();
        if (res.GetString("result") == "success")
        {
            UserConnection.RecordLogin(res);
            return new JsonObject { ["ok"] = true, ["result"] = "success", ["service_installed"] = serviceInstalled };
        }
        return new JsonObject
        {
            ["ok"] = false,
            ["saved"] = data.Count > 0,
            ["service_installed"] = serviceInstalled,
            ["error"] = res.GetString("message", "登录失败"),
            ["hint"] = res.GetString("_hint"),
        };
    }

    private void InvalidateProbe()
    {
        lock (_lock)
        {
            _probeGeneration++;
            _probe = null;
            _probeRefreshing = false;
        }
    }

    // ---------- 任务 ----------
    private string StartTask(Func<string> work, string name) =>
        StartTask(() => ("done", work()), name, false);

    internal string StartUpdateTask(Func<(string Status, string Output)> work) =>
        StartTask(work, "update_install", true);

    private string StartTask(Func<(string Status, string Output)> work, string name, bool reuseRunning)
    {
        string id;
        TaskEntry entry;
        lock (_lock)
        {
            if (reuseRunning)
            {
                foreach (var (existingId, existing) in _tasks)
                {
                    if (existing.Status == "running" && existing.Kind == name)
                        return existingId;
                }
            }
            id = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
            entry = new TaskEntry { Kind = name };
            _tasks[id] = entry;
        }
        Task.Run(() =>
        {
            try
            {
                var (status, output) = work();
                lock (_lock)
                {
                    entry.Status = status;
                    entry.Output = output;
                }
                Log.Info("后台任务（{0}）{1}，输出:\n{2}", name, status, Utils.Truncate(output, 4000));
            }
            catch (Exception e)
            {
                lock (_lock)
                {
                    entry.Status = "error";
                    entry.Output = e.Message;
                }
                Log.Error("后台任务失败（{0}）: {1}", name, e.Message);
            }
        });
        return id;
    }

    private JsonObject TaskStatus(string id)
    {
        lock (_lock)
        {
            if (!_tasks.TryGetValue(id, out var entry))
                return new JsonObject { ["status"] = "error", ["output"] = "任务不存在" };
            if (entry.Status == "running")
            {
                var running = new JsonObject { ["status"] = "running", ["output"] = "" };
                if (entry.Kind == "update_install")
                {
                    running["progress"] = AppInfo.IsInstalled
                        ? VelopackUpdater.ProgressJson()
                        : new JsonObject { ["percent"] = 0, ["phase"] = "下载中" };
                }
                return running;
            }
            _tasks.Remove(id);
            return new JsonObject { ["status"] = entry.Status, ["output"] = entry.Output };
        }
    }

    private string DaemonRefreshTask()
    {
        DaemonGuard.ClearManualStop();
        var (stale, ver, reason) = Daemon.Stale();
        if (!stale) return $"后台守护已是当前版本 v{AppInfo.Version}，无需处理。";
        var before = ver;
        Daemon.Stop();
        if (!Daemon.Start())
            return $"守护仍是旧版本（{reason}），且无法自动重启：请先停止守护后重新启动程序。";
        return $"后台守护已重启为 v{AppInfo.Version}（原 v{before ?? "未知"}），新版本功能已生效。";
    }

    private (string Status, string Output) UpdateInstallTask()
    {
        var info = UpdateCheck.Get();
        if (!info.GetBool("ok")) return ("error", "请先检查更新");
        if (!info.GetBool("available")) return ("no_update", "当前没有可用的新版本");
        var (path, err) = UpdateCheck.DownloadAsset(info);
        if (path == null) return ("error", "下载失败：" + err);
        var (ok, msg) = Upgrade.Apply(path);
        if (!ok)
        {
            try { File.Delete(path); } catch { }
            return ("error", "升级失败：" + msg);
        }
        Notify.System("校园网无感认证", msg, 10, true, NotifyTopics.Update);
        return ("applied", msg);
    }

    private string UpgradeTask()
    {
        var (ok, msg) = Upgrade.Apply();
        if (ok) Notify.System("校园网无感认证", msg, 10, true, NotifyTopics.Update);
        return msg;
    }

    private string SelfTestTask()
    {
        var cfg = Config.Load();
        var sb = new StringBuilder();
        sb.AppendLine("CampusNetAuth 自检");
        sb.AppendLine($"版本: {AppInfo.Version}");
        sb.AppendLine($"门户: {cfg.GetString("portal_host")}:{cfg.GetInt("portal_port", 80)}{cfg.GetString("portal_base")}");
        sb.AppendLine($"账号: {Utils.MaskUser(cfg.GetString("username"))}");
        sb.AppendLine($"凭据: {(CredentialStore.Exists ? "已加密保存" : "缺失")}");
        sb.AppendLine($"开机自启: {(Autostart.Status() ? "已启用" : "未启用")}");
        sb.AppendLine($"守护: {(Daemon.IsRunning() ? "运行中 v" + (Daemon.Info().Version ?? "?") : "已停止")}");

        var client = new PortalClient(cfg);
        var reachable = client.PortalReachable();
        sb.AppendLine($"门户可达: {(reachable ? "是" : "否")}");
        if (reachable)
        {
            var (online, _) = client.CheckOnline();
            sb.AppendLine($"在线状态: {(online == true ? "已在线" : online == false ? "未认证" : "探测无结论")}");
            var (url, html) = client.DiscoverLoginPage();
            sb.AppendLine(html != null ? $"登录页: {url}" : "登录页: 未发现（网关不劫持且 hints 未命中）");
        }
        return sb.ToString();
    }

    internal static string? UninstallBlocker()
    {
        if (_svcOp?.GetBool("running") == true) return "请等待服务操作完成";
        var svc = ServiceControl.Query();
        if (svc.Error != null) return "无法确认服务已移除：" + svc.Error;
        if (svc.Installed) return "请先在「开机认证」中卸载系统服务，再卸载应用";
        if (ServiceCredential.HasFiles) return "机器级凭据尚未清理，请以管理员身份执行 service uninstall 后重试";
        return null;
    }

    private static JsonObject LaunchUninstall()
    {
        if (!AppInfo.IsInstalled)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["message"] = "绿色版没有独立卸载器：先退出界面并停止守护，再删除整个程序目录即可。",
            };
        }
        try
        {
            var blocker = UninstallBlocker();
            if (blocker != null) return new JsonObject { ["ok"] = false, ["error"] = blocker };
            // BaseDir 是 <root>\current（Velopack 布局），卸载器固定在 <root>\Update.exe
            var root = Path.GetDirectoryName(
                AppInfo.BaseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var updater = root == null ? null : Path.Combine(root, "Update.exe");
            if (updater == null || !File.Exists(updater))
            {
                return new JsonObject { ["ok"] = false, ["error"] = "找不到安装器组件 Update.exe" };
            }
            // Update.exe --uninstall 会先强制结束本进程再删文件，所以响应必须先写完；
            // 用后台线程等 HTTP 回包落地后再拉起，避免界面连"已启动"都收不到。
            // --silent：不弹原生卸载窗口/对话框
            new Thread(() =>
            {
                Thread.Sleep(400);
                try
                {
                    if (UninstallBlocker() is { } reason) { Log.Warn("已中止卸载：{0}", reason); return; }
                    Process.Start(new ProcessStartInfo(updater, "--silent --uninstall")
                    {
                        WorkingDirectory = root,
                        UseShellExecute = false,
                    });
                }
                catch (Exception e)
                {
                    Log.Error("启动卸载器失败: {0}", e.Message);
                }
            })
            { IsBackground = true }.Start();
            return new JsonObject { ["ok"] = true, ["message"] = "卸载程序已启动" };
        }
        catch (Exception e)
        {
            return new JsonObject { ["ok"] = false, ["error"] = e.Message };
        }
    }

    private string HealthTask()
    {
        if (!Daemon.IsRunning()) return "体检需要后台守护配合，请先启动守护。";
        var cfg = Config.Load();
        var client = new PortalClient(cfg);
        var ui = State.Load().GetString("userIndex");
        var (before, _) = client.CheckOnline();
        var sb = new StringBuilder();
        sb.AppendLine($"体检开始：在线={before}");
        var res = client.Logout(ui);
        sb.AppendLine("已请求下线：" + (res.GetString("result") == "success" ? "门户确认" : Utils.SafeMessage(res)));
        var started = Utils.Now();
        for (var i = 0; i < 15; i++)
        {
            Thread.Sleep(5000);
            var (online, _) = client.CheckOnline();
            if (online == true)
            {
                sb.AppendLine($"断线后 {Utils.Now() - started}s 恢复在线。");
                return sb.ToString();
            }
        }
        sb.AppendLine("75 秒内未恢复在线：请检查守护日志与门户提示。");
        return sb.ToString();
    }

    private JsonObject Diagnose()
    {
        try
        {
            var cfg = Config.Load();
            var client = new PortalClient(cfg);
            var reachable = client.PortalReachable();
            var (online, location) = reachable ? client.CheckOnline() : (null, null);
            var (url, html) = reachable ? client.DiscoverLoginPage() : (null, null);
            var dir = Path.Combine(AppInfo.BaseDir, "probe");
            Directory.CreateDirectory(dir);
            var result = new JsonObject
            {
                ["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ["portal"] = client.Url(""),
                ["reachable"] = reachable,
                ["online"] = online?.ToString() ?? "null",
                ["redirect"] = location ?? "",
                ["login_page"] = url ?? "",
                ["login_page_ok"] = html != null,
            };
            File.WriteAllText(Path.Combine(dir, "capture_result.json"),
                result.ToJsonString(Json.Options), Encoding.UTF8);
            return new JsonObject { ["ok"] = true };
        }
        catch (Exception e)
        {
            return new JsonObject { ["ok"] = false, ["error"] = e.Message };
        }
    }

    private static string TailLog(string path, int n)
    {
        try
        {
            if (!File.Exists(path)) return "（暂无日志）";
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = fs.Length;
            var start = Math.Max(0, length - 256 * 1024);
            fs.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            var lines = reader.ReadToEnd().Split('\n');
            return string.Join("\n", lines.TakeLast(Math.Clamp(n, 1, 500))).TrimEnd();
        }
        catch (Exception e)
        {
            Log.Debug("读取日志失败（{0}）：{1}", Path.GetFileName(path), e.GetType().Name);
            return "日志暂不可读";
        }
    }

    /// <summary>最近一次服务操作的状态：提权要等 UAC，不能同步阻塞界面请求。</summary>
    private static volatile JsonObject? _svcOp;
    private static readonly object SvcOpLock = new();

    private static JsonObject StartServiceOp(string verb)
    {
        lock (SvcOpLock)
        {
            if (_svcOp?["running"]?.GetValue<bool>() == true)
                return new JsonObject { ["ok"] = false, ["message"] = "上一个服务操作还在进行，请稍候" };
            _svcOp = new JsonObject
            {
                ["verb"] = verb,
                ["running"] = true,
                ["ok"] = false,
                ["message"] = "正在请求管理员权限…",
                ["started_at"] = Utils.Now(),
            };
        }

        var v = verb;
        Task.Run(() =>
        {
            var (ok, message) = Elevation.RunServiceVerb(v);
            _svcOp = new JsonObject
            {
                ["verb"] = v,
                ["running"] = false,
                ["ok"] = ok,
                ["message"] = message,
                ["done_at"] = Utils.Now(),
            };
            Log.Info("服务操作 {0} 结束：{1}", v, message);
        });

        return new JsonObject { ["ok"] = true, ["pending"] = true, ["message"] = "正在请求管理员权限…" };
    }

    /// <summary>
    /// 是否允许启用服务：开发版直接允许；正式版要求用户显式打开「实验性：开机认证」。
    /// 默认关，避免普通用户误点。
    /// </summary>
    private static bool ServiceAllowed() =>
        AppInfo.Version.Contains('-')
        || Config.Load().GetBool("experimental_service")
        // 已经装过服务的机器：升级到正式版后不能反被"实验性开关"锁在门外
        || ServiceControl.IsInstalled();

    private static MiniHttpResponse JsonResponse(JsonObject obj, int status = 200) =>
        MiniHttp.Text(status, "application/json; charset=utf-8", obj.ToJsonString(Json.Options));

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
    }
}

/// <summary>读取嵌入的 index.html（构建时通过 EmbeddedResource 打入）。</summary>
internal static class UiResource
{
    public static string ReadIndexHtml()
    {
        var asm = typeof(UiResource).Assembly;
        using var stream = asm.GetManifestResourceStream("CampusNetAuth.ui.index.html")
                           ?? throw new InvalidOperationException("内嵌 index.html 缺失");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
