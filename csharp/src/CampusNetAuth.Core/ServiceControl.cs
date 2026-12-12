using System.Diagnostics;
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
                    version = FileVersionInfo.GetVersionInfo(exe).FileVersion;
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
        try
        {
            var psi = new ProcessStartInfo("sc.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in new[] { "query", Name }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return 0;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            // 解析 STATE 行里的 PID：与语言无关的只有数字，1 表示未运行（SERVICE_STOPPED）
            var idx = output.IndexOf("STATE", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return 0;
            var line = output.Substring(idx).Split('\n')[0];
            var digits = new string(line.Where(char.IsDigit).ToArray());
            return digits.Length > 0 && int.TryParse(digits, out var pid) ? pid : 0;
        }
        catch
        {
            return 0;
        }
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
