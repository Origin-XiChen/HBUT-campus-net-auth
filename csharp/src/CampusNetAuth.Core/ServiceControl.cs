using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace CampusNetAuth;

public sealed class ServiceSnapshot
{
    public bool Installed { get; init; }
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

    public static ServiceSnapshot Query()
    {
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

            return new ServiceSnapshot
            {
                Installed = true,
                Running = IsRunning(),
                Pid = Pid(),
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

    public static bool IsRunning() => Pid() > 0;

    private static int Pid()
    {
        var (state, pid) = QueryState();
        return state == ServiceStateRunning ? pid : 0;
    }

    private const int ServiceStateRunning = 4;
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

    /// <summary>用 SCM API 启动，不 spawn sc.exe；1056 = 已在运行，按成功处理。</summary>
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
                    if (err == 1056) return (true, "服务已在运行");
                    return (false, "启动服务失败（错误码 " + err + "）");
                }
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }

        for (var i = 0; i < 30 && QueryState().State != ServiceStateRunning; i++) Thread.Sleep(150);
        return QueryState().State == ServiceStateRunning
            ? (true, "服务已启动")
            : (false, "服务启动超时（30 秒内未进入运行状态）");
    }

    /// <summary>
    /// 安装服务：建目录 → 收紧 ACL → 写凭据 → 建服务 → 授权 → 启动 → 移除 Run 键。
    /// 任一步失败都按逆序回滚：不留"半个服务"、不留机器级凭据、用户配置回到 off。
    /// </summary>
    public static (bool Ok, string Message) Install(string exePath, string? password, string? ownerSid)
    {
        if (!IsElevated) return (false, "安装系统服务需要管理员权限");
        // 已存在时绝不继续：回滚逻辑会删服务与凭据，等于把正常安装拆掉
        if (IsInstalled())
            return (false, "服务已安装（" + Name + "）。要重装请先执行 service uninstall。");

        var steps = new List<string>();
        var dataDir = AppInfo.ServiceDataDir;
        var serviceCreated = false;
        var credWritten = false;

        void Rollback(string why)
        {
            try { Sc("stop", Name); } catch { }
            if (serviceCreated) Sc("delete", Name);
            if (credWritten) ServiceCredential.Delete();
            var c = Config.Sanitize(Config.Load());
            c["service_mode"] = "off";
            Config.Save(c);
            Autostart.InstallIfMissing();
            Log.Warn("服务安装回滚（{0}）：已撤销服务与凭据，自启恢复为注册表", why);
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

            if (!ServiceCredential.Save(password ?? ""))
            {
                Rollback("凭据写入失败");
                return (false, "写入服务凭据失败（LSA 与 DPAPI 都不可用）");
            }
            credWritten = true;
            steps.Add("凭据已写入（" + ServiceCredential.Kind + "）");

            // 用户态守护还占着 47667 的话，服务一起来就绑定失败、直接退出 1
            if (Daemon.Stop(4)) steps.Add("已停止用户态守护（释放控制端口）");

            // 服务读的是 ProgramData 下那份配置；只写用户的 %APPDATA% 会让它认成"没配账号"
            var userCfg = Config.Sanitize(Config.Load());
            Config.SaveAt(Path.Combine(dataDir, "config.json"), userCfg);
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

            var start = Sc("start", Name);
            if (start.Code != 0)
            {
                var detail = Tail(start.Output);
                var why = ServiceLogTail();
                Rollback("服务启动失败");
                return (false, "服务已创建但启动失败（" + detail + "）。"
                               + (why.Length > 0 ? "服务日志：" + why : "服务日志为空，可用 `service status` 复核"));
            }
            steps.Add("服务已启动");

            Autostart.UninstallIfOwned();
            var cfg = Config.Sanitize(Config.Load());
            cfg["service_mode"] = "on";
            cfg["service_owner_sid"] = ownerSid ?? "";
            Config.Save(cfg);
            steps.Add("已切换为服务托管（登录自启已移除）");
            return (true, string.Join("；", steps));
        }
        catch (Exception e)
        {
            Rollback(e.GetType().Name);
            return (false, "安装失败：" + e.Message);
        }
    }

    public static (bool Ok, string Message) Uninstall()
    {
        if (!IsElevated) return (false, "卸载系统服务需要管理员权限");
        try
        {
            Sc("stop", Name);
            for (var i = 0; i < 20 && IsRunning(); i++) Thread.Sleep(200);
            var del = Sc("delete", Name);
            if (del.Code != 0 && Query().Installed)
                return (false, "删除服务失败：" + Tail(del.Output));

            var credGone = ServiceCredential.Delete();
            var cfg = Config.Sanitize(Config.Load());
            cfg["service_mode"] = "off";
            cfg["service_owner_sid"] = "";
            Config.Save(cfg);
            Autostart.InstallIfMissing();
            return credGone
                ? (true, "服务已卸载，已恢复登录后自启")
                : (true, "服务已卸载、自启已恢复，但机器级凭据删除失败——请以 SYSTEM 复核，否则旧密码仍可解");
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
            if (!IsInstalled()) return;
            if (!IsElevated)
            {
                Log.Warn("应用卸载时检测到 {0} 仍存在，但当前没有管理员权限，未能删除。" +
                         "请以管理员执行：CampusNetAuth.exe service uninstall", Name);
                return;
            }
            Sc("stop", Name);
            Sc("delete", Name);
            ServiceCredential.Delete();
            Log.Info("应用卸载：系统服务与机器级凭据已清理");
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
        if (!IsInstalled()) return (false, "服务尚未安装");
        // 服务装着就等于托管：把标记校正回来，避免"已安装但 service_mode=off"这种不一致，
        // 它会让更新流程误判"没有服务"而不去停服务，最后又被文件锁挡住
        var cfg = Config.Sanitize(Config.Load());
        if (cfg.GetString("service_mode") != "on")
        {
            cfg["service_mode"] = "on";
            Config.Save(cfg);
        }
        // 用户态守护占着 47667 时，服务一起来就绑定失败退出 1：先让它让位
        if (!AppInfo.IsServiceMode && Daemon.IsRunning())
        {
            Log.Info("启动服务前先停止用户态守护，释放控制端口");
            Daemon.Stop(6);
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
        if (!IsInstalled()) return (true, "服务未安装");
        if (QueryState().State != ServiceStateRunning) return (true, "服务未在运行");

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
                    if (err == 1062) return (true, "服务未在运行");
                    return (false, "停止服务失败（错误码 " + err + "）");
                }
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }

        var deadline = Environment.TickCount64 + waitSeconds * 1000L;
        while (Environment.TickCount64 < deadline)
        {
            if (QueryState().State != ServiceStateRunning) return (true, "服务已停止");
            Thread.Sleep(200);
        }
        return (false, "服务停止超时（" + waitSeconds + " 秒）");
    }

    public static (bool Ok, string Message) Restart()
    {
        if (!IsElevated) return (false, "重启服务需要管理员权限");
        Sc("stop", Name);
        for (var i = 0; i < 30 && IsRunning(); i++) Thread.Sleep(200);
        var start = Sc("start", Name);
        return start.Code == 0 ? (true, "服务已重启") : (false, "重启失败：" + Tail(start.Output));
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
