using System.Runtime.InteropServices;

namespace CampusNetAuth;

/// <summary>
/// 真正的 SCM 宿主：`service run` 必须先 <c>StartServiceCtrlDispatcher</c> 注册控制分派器，
/// 否则 SCM 会把进程当"30 秒未就绪"直接杀掉（sc start → 1053），
/// 认证也就只能在被杀前的窗口里碰运气完成。
///
/// 最小实现，不引 ServiceBase 包：
///   ServiceMain → RegisterServiceCtrlHandlerEx → 守护就绪后报 RUNNING
///   STOP/SHUTDOWN → 报 STOP_PENDING → 通知守护退出 → 清理完成后报 STOPPED
/// </summary>
public static class ServiceHost
{
    private const int ServiceWin32OwnProcess = 0x00000010;
    private const int ServiceAcceptStop = 0x00000001;
    private const int ServiceAcceptShutdown = 0x00000004;

    private const int StateStartPending = 2;
    private const int StateRunning = 4;
    private const int StateStopPending = 3;
    private const int StateStopped = 1;

    private const int ControlStop = 1;
    private const int ControlShutdown = 5;

    private static IntPtr _handle = IntPtr.Zero;
    private static readonly ServiceControlHandlerEx ControlHandler = Handler;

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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceTableEntry
    {
        public string? Name;
        public ServiceMainFunction? Proc;
    }

    private delegate void ServiceMainFunction(int argc, IntPtr argv);
    private delegate int ServiceControlHandlerEx(int control, int eventType, IntPtr data, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool StartServiceCtrlDispatcher(ServiceTableEntry[] table);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterServiceCtrlHandlerEx(string name,
        ServiceControlHandlerEx handler, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr handle, ref ServiceStatus status);

    /// <summary>SCM 入口：由 <c>service run</c> 调用，不返回直到服务停止。</summary>
    public static int Run()
    {
        var table = new[]
        {
            new ServiceTableEntry { Name = ServiceControl.Name, Proc = ServiceMain },
            new ServiceTableEntry { Name = null, Proc = null },
        };

        if (!StartServiceCtrlDispatcher(table))
        {
            // 1063 = 不是由 SCM 启动（例如手工执行 service run）：退回前台跑，便于排障
            var err = Marshal.GetLastWin32Error();
            if (err == 1063)
            {
                Log.Warn("未通过 SCM 启动，按前台模式运行（仅排障用）");
                return Daemon.Run(Config.Load());
            }
            Log.Error("StartServiceCtrlDispatcher 失败：{0}", err);
            return err;
        }
        return 0;
    }

    private static void ServiceMain(int argc, IntPtr argv)
    {
        _handle = RegisterServiceCtrlHandlerEx(ServiceControl.Name, ControlHandler, IntPtr.Zero);
        if (_handle == IntPtr.Zero)
        {
            Log.Error("注册服务控制处理器失败：{0}", Marshal.GetLastWin32Error());
            return;
        }

        Report(StateStartPending, 3000);

        try
        {
            // 端口、配置与凭据就绪后才报告运行，不让固定延时覆盖启动失败的 STOPPED。
            var code = Daemon.Run(Config.Load(), ready: () => Report(StateRunning));
            Log.Info("守护退出，退出码 {0}", code);
        }
        catch (Exception e)
        {
            Log.Error("守护异常退出：{0}", e.Message);
        }
        finally { Report(StateStopped); }
    }

    private static int Handler(int control, int eventType, IntPtr data, IntPtr context)
    {
        if (control is ControlStop or ControlShutdown)
        {
            Report(StateStopPending, 25000);
            Daemon.RequestStop();
        }
        if (control is ServiceControl.PauseReconnect or ServiceControl.ResumeReconnect)
        {
            try
            {
                var seconds = control == ServiceControl.PauseReconnect ? Config.Load().GetInt("logout_pause", 600) : 0;
                return LogoutPause.WriteUntil(seconds > 0 ? Utils.Now() + seconds : 0) ? 0 : 1;
            }
            catch { return 1; }
        }
        return 0;
    }

    private static void Report(int state, int waitHint = 0)
    {
        if (_handle == IntPtr.Zero) return;
        var status = new ServiceStatus
        {
            Type = ServiceWin32OwnProcess,
            State = state,
            AcceptedControls = state == StateRunning ? ServiceAcceptStop | ServiceAcceptShutdown : 0,
            Win32ExitCode = 0,
            ServiceSpecificExitCode = 0,
            CheckPoint = state is StateStartPending or StateStopPending ? 1 : 0,
            WaitHint = waitHint,
        };
        SetServiceStatus(_handle, ref status);
    }
}
