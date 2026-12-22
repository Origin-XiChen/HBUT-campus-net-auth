using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json.Nodes;

namespace CampusNetAuth;

public sealed class ServiceSnapshot
{
    public bool Installed { get; init; }
    public int State { get; init; }
    public bool Running { get; init; }
    public int Pid { get; init; }
    public string StartType { get; init; } = "";
    public string? Version { get; init; }
    public string? ImagePath { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// Windows 服务的安装、查询与控制。查询走注册表 + SCM（不受系统语言影响），
/// 变更动作走 sc.exe（参数用 ArgumentList 传，避免拼引号出错）。
/// 安装/卸载必须在提权进程里调用（<see cref="IsElevated"/> 先判一次，失败原因写清楚）。
/// </summary>
public static class ServiceControl
{
    public const string Name = "CampusNetAuthSvc";
    public const string DisplayName = "CampusNetAuth 开机认证";

    private const string ServiceKey = @"SYSTEM\CurrentControlSet\Services\" + Name;

    // 授交互用户 START/STOP/查询，但不给改配置（WD）与删除（DC）
    private const string Sddl =
        "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWRPWPDTLOCRRC;;;IU)";

    public static bool IsElevated
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    internal static Func<ServiceSnapshot>? QueryOverride { get; set; }

    public static ServiceSnapshot Query()
    {
        if (QueryOverride != null) return QueryOverride();
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(ServiceKey);
            if (key == null) return new ServiceSnapshot { Installed = false };

            var start = key.GetValue("Start") is int s ? s : -1;
            var image = (key.GetValue("ImagePath") as string ?? "").Trim().Trim('"');
            var exe = image.Split('"')[0];
            if (!File.Exists(exe)) exe = image.Split(' ')[0];

            string? version = null;
            try
            {
                if (File.Exists(exe))
                {
                    // 显示产品版本（含 -dev 后缀），FileVersion 只有 1.3.0.0 看不出是哪个构建
                    var vi = FileVersionInfo.GetVersionInfo(exe);
                    var v = vi.ProductVersion ?? vi.FileVersion ?? "";
                    var plus = v.IndexOf('+');
                    version = plus > 0 ? v[..plus] : v;
                }
            }
            catch { }

            var (state, pid) = QueryState();
            return new ServiceSnapshot
            {
                Installed = true,
                State = state,
                Running = state == ServiceStateRunning,
                Pid = pid,
                Error = state == 0 ? "无法查询服务运行状态" : null,
                StartType = start switch { 2 => "auto", 3 => "manual", 4 => "disabled", _ => "unknown" },
                Version = version,
                ImagePath = exe,
            };
        }
        catch (Exception e)
        {
            return new ServiceSnapshot { Installed = false, Error = e.Message };
        }
    }

    /// <summary>只查注册表判断"装没装"，不 spawn 进程——守护启动路径会频繁调用它。</summary>
    public static bool IsInstalled()
    {
        if (QueryOverride != null) return QueryOverride().Installed;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(ServiceKey);
            return key != null;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsRunning() => QueryOverride?.Invoke().Running ?? Pid() > 0;

    private static int Pid()
    {
        var (state, pid) = QueryState();
        return state == ServiceStateRunning ? pid : 0;
    }

    public const int ServiceStateStopped = 1;
    public const int ServiceStateStarting = 2;
    public const int ServiceStateStopping = 3;
    public const int ServiceStateRunning = 4;
    internal const int PauseReconnect = 128;
    internal const int ResumeReconnect = 129;
    private const uint ServiceUserDefinedControl = 0x0100;
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStart = 0x0010;
    private const uint ServiceStop = 0x0020;
    private const int ControlStop = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public int Type;
        public int State;
        public int AcceptedControls;
        public int Win32ExitCode;
        public int ServiceSpecificExitCode;
        public int CheckPoint;
        public int WaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr service, int control, ref ServiceStatus status);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true,
        CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true,
        CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr OpenService(IntPtr scm, string name, uint access);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int level, IntPtr buffer,
        int size, out int needed);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool StartService(IntPtr service, int argc, string[]? argv);

    [System.Runtime.InteropServices.DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr handle);

    /// <summary>查服务状态（与语言无关：不解析本地化输出，只在内存里取结构体）。</summary>
    private static (int State, int Pid) QueryState()
    {
        var scm = OpenSCManager(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return (0, 0);
        try
        {
            var svc = OpenService(scm, Name, ServiceQueryStatus);
            if (svc == IntPtr.Zero) return (0, 0);
            try
            {
                var buf = System.Runtime.InteropServices.Marshal.AllocHGlobal(64);
                try
                {
                    if (!QueryServiceStatusEx(svc, 0, buf, 64, out _)) return (0, 0);
                    var state = System.Runtime.InteropServices.Marshal.ReadInt32(buf, 4);
                    var pid = System.Runtime.InteropServices.Marshal.ReadInt32(buf, 28);
                    return (state, pid);
                }
                finally
                {
                    System.Runtime.InteropServices.Marshal.FreeHGlobal(buf);
                }
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    internal static (bool Ok, string Message) WaitForState(int target, int seconds,
        Func<int>? read = null, Action<int>? delay = null)
    {
        read ??= () => QueryState().State;
        delay ??= Thread.Sleep;
        var deadline = Environment.TickCount64 + seconds * 1000L;
        var action = target == ServiceStateStopped ? "停止" : "启动";
        while (true)
        {
            var state = read();
            if (state == target) return (true, "服务已" + action);
            if (state == 0) return (false, "无法确认服务状态");
            if (target == ServiceStateRunning && state == ServiceStateStopped)
                return (false, "服务启动后已退出，请检查服务日志");
            if (Environment.TickCount64 >= deadline) return (false, $"服务{action}超时（{seconds} 秒）");
            delay(150);
        }
    }

    // 仅允许 SCM 已授权的交互用户请求两种固定动作，时长由服务自己的配置决定。
    internal static bool SetReconnectPause(bool pause)
    {
        var scm = OpenSCManager(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return false;
        try
        {
            var svc = OpenService(scm, Name, ServiceUserDefinedControl);
            if (svc == IntPtr.Zero) return false;
            try
            {
                var status = new ServiceStatus();
                return ControlService(svc, pause ? PauseReconnect : ResumeReconnect, ref status);
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    /// <summary>用 SCM API 启动，1056 也要等到明确运行。</summary>
    private static (bool Ok, string Message) StartViaApi()
    {
        var scm = OpenSCManager(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return (false, "无法打开服务管理器（错误码 " + Marshal.GetLastWin32Error() + "）");
        try
        {
            var svc = OpenService(scm, Name, ServiceStart | ServiceQueryStatus);
            if (svc == IntPtr.Zero) return (false, "无法打开服务（错误码 " + Marshal.GetLastWin32Error() + "）");
            try
            {
                if (QueryState().State == ServiceStateRunning) return (true, "服务已在运行");
                if (!StartService(svc, 0, null))
                {
                    var err = Marshal.GetLastWin32Error();
                    if (err != 1056) return (false, "启动服务失败（错误码 " + err + "）");
                }
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }

        return WaitForState(ServiceStateRunning, 30);
    }

    /// <summary>
    /// 安装服务：建目录 → 收紧 ACL → 写凭据 → 建服务 → 授权 → 启动 → 移除 Run 键。
    /// 任一步失败都按逆序回滚：不留"半个服务"、不留机器级凭据、用户配置回到 off。
    /// </summary>
    public static (bool Ok, string Message) Install(string exePath, string ownerSid)
    {
        if (!IsElevated) return (false, "安装系统服务需要管理员权限");
        // 已存在时绝不继续：回滚逻辑会删服务与凭据，等于把正常安装拆掉
        var existing = Query();
        if (existing.Error != null) return (false, existing.Error);
        if (existing.Installed)
            return (false, "服务已安装（" + Name + "）。要重装请先执行 service uninstall。");
        var (userCfg, password) = Config.ReadAccount();
        if (string.IsNullOrEmpty(password) || userCfg.GetString("username").Length == 0 || ownerSid.Length == 0)
            return (false, "当前 Windows 账号尚未配置校园网账号和密码");

        var steps = new List<string>();
        var dataDir = AppInfo.ServiceDataDir;
        var serviceCreated = false;
        var credWritten = false;

        void Rollback(string why)
        {
            if (serviceCreated && !RemoveService().Ok) Log.Warn("服务回滚未完成，请执行 service uninstall");
            else if (!serviceCreated && credWritten && !ServiceCredential.Delete()) Log.Warn("服务凭据回滚失败");
            Log.Warn("服务安装中止：{0}", why);
        }

        try
        {
            Directory.CreateDirectory(dataDir);
            if (!TightenAcl(dataDir, out var aclMsg))
            {
                Rollback("ACL 收紧失败");
                return (false, "数据目录权限收紧失败：" + aclMsg);
            }
            steps.Add("目录权限已收紧（仅 SYSTEM/Administrators 可写）");

            var saveError = SaveServiceAccount(userCfg, password, ownerSid);
            if (saveError != null) return (false, saveError);
            credWritten = true;
            steps.Add("凭据已写入（" + ServiceCredential.Kind + "）");

            // 用户态守护还占着 47667 的话，服务一起来就绑定失败、直接退出 1
            if (!Daemon.Stop(4))
            {
                Rollback("守护未退出");
                return (false, "无法停止用户守护");
            }
            steps.Add("服务配置已写入 ProgramData");

            var binPath = $"\"{exePath}\" service run";
            var create = Sc("create", Name, "binPath=", binPath, "start=", "auto",
                "obj=", "LocalSystem", "DisplayName=", DisplayName);
            if (create.Code != 0)
            {
                Rollback("创建服务失败");
                return (false, "创建服务失败：" + Tail(create.Output));
            }
            serviceCreated = true;
            steps.Add("服务已创建（自动启动）");

            var sd = Sc("sdset", Name, Sddl);
            steps.Add(sd.Code == 0 ? "已授权交互用户启停" : "授权失败（仍可用，但每次启停需管理员）");

            var start = StartViaApi();
            if (!start.Ok)
            {
                var detail = start.Message;
                var why = ServiceLogTail();
                Rollback("服务启动失败");
                return (false, "服务已创建但启动失败（" + detail + "）。"
                               + (why.Length > 0 ? "服务日志：" + why : "服务日志为空，可用 `service status` 复核"));
            }
            steps.Add("服务已启动");

            if (!Config.Edit(cfg => { cfg["service_mode"] = "on"; cfg["service_owner_sid"] = ownerSid; }))
            {
                Rollback("用户配置写入失败");
                return (false, "无法保存用户托管配置，已中止安装");
            }
            Autostart.UninstallIfOwned();
            steps.Add("已切换为服务托管（登录自启已移除）");
            return (true, string.Join("；", steps));
        }
        catch (Exception e)
        {
            Rollback(e.GetType().Name);
            return (false, "安装失败：" + e.Message);
        }
    }

    internal static string? SaveServiceAccount(JsonObject cfg, string password, string ownerSid)
    {
        var path = Path.Combine(AppInfo.ServiceDataDir, "config.json");
        var copy = (JsonObject)cfg.DeepClone();
        copy["service_mode"] = "on";
        copy["service_owner_sid"] = ownerSid;
        copy["service_revision"] = Guid.NewGuid().ToString("N");
        return Config.SavePair(path, copy, ServiceCredential.FallbackPath,
            file => ServiceCredential.SaveAt(file, password),
            () => JsonNode.DeepEquals(Json.TryLoadObject(path), copy) && ServiceCredential.Load() == password);
    }

    public static (bool Ok, string Message) Sync(string ownerSid)
    {
        if (!IsElevated) return (false, "同步服务配置需要管理员权限");
        var svc = Query();
        if (!svc.Installed || svc.Error != null || !string.Equals(svc.ImagePath, AppInfo.ExePath, StringComparison.OrdinalIgnoreCase))
            return (false, "未找到由本程序管理的服务");
        var (cfg, password) = Config.ReadAccount();
        var previous = Json.TryLoadObject(Path.Combine(AppInfo.ServiceDataDir, "config.json"));
        var owner = previous.GetString("service_owner_sid");
        if (owner.Length == 0) owner = cfg.GetString("service_owner_sid");
        if (owner.Length == 0 || owner != ownerSid) return (false, "请使用安装服务的 Windows 账号授权同步");
        if (string.IsNullOrEmpty(password) || cfg.GetString("username").Length == 0)
            return (false, "请先保存当前用户的账号和密码");
        if (previous.GetBool("pin_pubkey", true) && !cfg.GetBool("pin_pubkey", true))
            return (false, "同步不能关闭服务的公钥校验");
        var stop = StopService();
        if (!stop.Ok) return stop;
        var error = SaveServiceAccount(cfg, password, ownerSid);
        if (error != null)
        {
            var restored = svc.Running && StartViaApi().Ok;
            return (false, error + (restored ? "，已恢复原服务" : "，服务已停止"));
        }
        var start = StartService();
        if (!start.Ok) return (false, "配置已保存，" + start.Message);
        var revision = Json.TryLoadObject(Path.Combine(AppInfo.ServiceDataDir, "config.json")).GetString("service_revision");
        var loaded = Json.TryLoadObject(Path.Combine(AppInfo.ServiceDataDir, "state.json")).GetString("service_revision");
        return revision.Length > 0 && loaded == revision
            ? (true, "已同步账号和配置，服务已重新启动") : (false, "服务已启动，但无法确认新配置已生效");
    }

    private static (bool Ok, string Message) RemoveService()
    {
        var stop = StopService();
        if (!stop.Ok) return stop;
        if (IsInstalled())
        {
            var del = Sc("delete", Name);
            if (del.Code != 0) return (false, "删除服务失败：" + Tail(del.Output));
            for (var i = 0; i < 30 && IsInstalled(); i++) Thread.Sleep(100);
        }
        var check = Query();
        if (check.Installed || check.Error != null) return (false, "无法确认服务已移除，请稍后重试");
        return ServiceCredential.Delete() ? (true, "服务与机器级凭据已移除")
            : (false, "服务已移除，但机器级凭据删除失败，请重试 service uninstall");
    }

    public static (bool Ok, string Message) Uninstall()
    {
        if (!IsElevated) return (false, "卸载系统服务需要管理员权限");
        try
        {
            var removed = RemoveService();
            if (!removed.Ok) return removed;
            if (!Config.Edit(cfg => { cfg["service_mode"] = "off"; cfg["service_owner_sid"] = ""; }))
                return (false, "服务已移除，但用户配置写入失败");
            return Autostart.InstallIfMissing() ? (true, "服务已卸载，已恢复登录后自启")
                : (false, "服务已卸载，但恢复登录后自启失败");
        }
        catch (Exception e)
        {
            return (false, "卸载失败：" + e.Message);
        }
    }

    /// <summary>
    /// 应用被卸载时的尽力清理：服务与机器级凭据都不能留在系统里。
    /// Velopack 的卸载回调通常没有管理员权限，删不掉就记日志提醒用户手动执行。
    /// </summary>
    public static void UninstallOnAppRemoval()
    {
        try
        {
            if (!IsInstalled() && !ServiceCredential.HasFiles) return;
            if (!IsElevated)
            {
                Log.Warn("应用卸载时检测到 {0} 仍存在，但当前没有管理员权限，未能删除。" +
                         "请以管理员执行：CampusNetAuth.exe service uninstall", Name);
                return;
            }
            var result = RemoveService();
            if (result.Ok) Log.Info("应用卸载：{0}", result.Message);
            else Log.Warn("应用卸载清理失败：{0}", result.Message);
        }
        catch (Exception e)
        {
            Log.Warn("应用卸载时清理服务失败: {0}", e.Message);
        }
    }

    /// <summary>
    /// 启动已安装的服务。安装时 sdset 已授权交互用户启停，所以**不需要再提权**；
    /// 用途：应用自更新会把服务进程一起结束，重启后要能自己把服务拉起来。
    /// </summary>
    public static (bool Ok, string Message) StartService()
    {
        var snapshot = Query();
        if (snapshot.Error != null) return (false, snapshot.Error);
        if (!snapshot.Installed) return (false, "服务尚未安装");
        if (snapshot.Running) return (true, "服务已在运行");
        if (snapshot.State == ServiceStateStarting) return WaitForState(ServiceStateRunning, 30);
        if (snapshot.State != ServiceStateStopped) return (false, "服务尚未停止，暂时无法启动");
        // 服务装着就等于托管：把标记校正回来，避免"已安装但 service_mode=off"这种不一致，
        // 它会让更新流程误判"没有服务"而不去停服务，最后又被文件锁挡住
        if (Config.Load().GetString("service_mode") != "on" && !Config.Edit(c => c["service_mode"] = "on"))
            return (false, "无法保存服务托管配置");
        // 用户态守护占着 47667 时，服务一起来就绑定失败退出 1：先让它让位
        if (!AppInfo.IsServiceMode && Daemon.IsRunning())
        {
            Log.Info("启动服务前先停止用户态守护，释放控制端口");
            if (!Daemon.Stop(6)) return (false, "用户态守护未退出，未启动服务");
        }
        return StartViaApi();
    }

    /// <summary>
    /// 停止服务。安装时 sdset 已授权交互用户 STOP，所以**不需要提权**。
    /// 更新前必须停：服务正锁着 current\ 下的 exe 与 dll，Velopack 无法替换文件
    /// （表现就是更新器弹窗报错、版本不变、下次又提示更新）。
    /// </summary>
    public static (bool Ok, string Message) StopService(int waitSeconds = 25)
    {
        var snapshot = Query();
        if (snapshot.Error != null) return (false, snapshot.Error);
        if (!snapshot.Installed) return (true, "服务未安装");
        if (snapshot.State == ServiceStateStopped) return (true, "服务已停止");
        if (snapshot.State == ServiceStateStopping) return WaitForState(ServiceStateStopped, waitSeconds);
        if (snapshot.State != ServiceStateRunning) return (false, "服务状态不允许停止，请稍后重试");

        var scm = OpenSCManager(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return (false, "无法打开服务管理器（错误码 " + Marshal.GetLastWin32Error() + "）");
        try
        {
            var svc = OpenService(scm, Name, ServiceStop | ServiceQueryStatus);
            if (svc == IntPtr.Zero) return (false, "无法打开服务（错误码 " + Marshal.GetLastWin32Error() + "）");
            try
            {
                var status = new ServiceStatus { Type = 0x10 };
                if (!ControlService(svc, ControlStop, ref status))
                {
                    var err = Marshal.GetLastWin32Error();
                    if (err is not (1062 or 1061)) return (false, "停止服务失败（错误码 " + err + "）");
                }
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }

        return WaitForState(ServiceStateStopped, waitSeconds);
    }

    public static (bool Ok, string Message) Restart()
    {
        if (!IsElevated) return (false, "重启服务需要管理员权限");
        var stop = StopService();
        return stop.Ok ? StartService() : stop;
    }

    /// <summary>服务启动失败时最有用的就是它的日志尾部（SYSTEM 写在 ProgramData）。</summary>
    private static string ServiceLogTail()
    {
        try
        {
            var log = Path.Combine(AppInfo.ServiceDataDir, "campusnet.log");
            if (!File.Exists(log)) return "";
            var lines = File.ReadAllLines(log);
            return string.Join(" / ", lines.Reverse().Take(3).Reverse().Select(l => l.Trim()));
        }
        catch
        {
            return "";
        }
    }

    private static bool TightenAcl(string dir, out string message)
    {
        var r = Run("icacls", dir, "/inheritance:r",
            "/grant:r", "SYSTEM:(OI)(CI)F", "Administrators:(OI)(CI)F",
            "Users:(OI)(CI)RX");
        message = r.Code == 0 ? "" : Tail(r.Output);
        return r.Code == 0;
    }

    private static (int Code, string Output) Sc(params string[] args) => Run("sc.exe", args);

    private static (int Code, string Output) Run(string exe, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return (-1, "无法启动 " + exe);
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(15000);
            return (p.ExitCode, output.Trim());
        }
        catch (Exception e)
        {
            return (-1, e.Message);
        }
    }

    private static string Tail(string text)
    {
        var line = text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";
        return line.Length > 160 ? line[..160] : line;
    }
}
