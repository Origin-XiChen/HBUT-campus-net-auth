using System.Runtime.InteropServices;

namespace CampusNetAuth;

/// <summary>
/// 真正的 SCM 宿主：`service run` 必须先 <c>StartServiceCtrlDispatcher</c> 注册控制分派器，
/// 否则 SCM 会把进程当"30 秒未就绪"直接杀掉（sc start → 1053），
/// 认证也就只能在被杀前的窗口里碰运气完成。
///
/// 最小实现，不引 ServiceBase 包：
///   ServiceMain → RegisterServiceCtrlHandlerEx → 报 RUNNING → 后台跑 <see cref="Daemon.Run"/>
///   STOP/SHUTDOWN → 报 STOP_PENDING → 发 STOP 到守护端口 → 工作线程退出后报 STOPPED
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
    private static volatile bool _stopping;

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
        _handle = RegisterServiceCtrlHandlerEx(ServiceControl.Name, Handler, IntPtr.Zero);
        if (_handle == IntPtr.Zero)
        {
            Log.Error("注册服务控制处理器失败：{0}", Marshal.GetLastWin32Error());
            return;
        }

        Report(StateStartPending, 3000);

        var worker = new Thread(() =>
        {
            try
            {
                var code = Daemon.Run(Config.Load());
                Log.Info("守护退出，退出码 {0}", code);
            }
            catch (Exception e)
            {
                Log.Error("守护异常退出：{0}", e.Message);
            }
            Report(StateStopped);
        })
        {
            IsBackground = false,
            Name = "cna-daemon",
        };
        worker.Start();

        // 给守护一点时间绑端口/写 pid，再报 RUNNING；失败时守护自己会退出，SCM 会看到 STOPPED
        Thread.Sleep(300);
        Report(_stopping ? StateStopPending : StateRunning);
    }

    private static int Handler(int control, int eventType, IntPtr data, IntPtr context)
    {
        if (control is ControlStop or ControlShutdown)
        {
            _stopping = true;
            Report(StateStopPending, 10000);
            // 别在控制回调里阻塞：开线程去发 STOP，工作线程退出后再报 STOPPED
            Task.Run(() => { try { Daemon.Stop(10); } catch { } });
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
            AcceptedControls = ServiceAcceptStop | ServiceAcceptShutdown,
            Win32ExitCode = 0,
            ServiceSpecificExitCode = 0,
            CheckPoint = state is StateStartPending or StateStopPending ? 1 : 0,
            WaitHint = waitHint,
        };
        SetServiceStatus(_handle, ref status);
    }
}
