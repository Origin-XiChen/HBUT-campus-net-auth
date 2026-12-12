using System.Diagnostics;

namespace CampusNetAuth.App;

/// <summary>
/// 提权入口。主程序本身从不以管理员运行：点“安装”时才用 runas 拉起同一个 exe 的
/// service install，由它完成建服务/写凭据；UAC 被拒即中止。
///
/// 为什么不另发一个“提权助手”exe：未签名的独立小程序 + 提权 + 装自启服务 + 读 DPAPI，
/// 行为特征与后门完全重合，实测被火绒直接判毒。留在主程序里有两点好处：
///   · 用户自己启动的就是这份 exe，不存在“凭空出现一个 exe 要管理员”；
///   · 提权实例走的是同一份已安装代码，可审计表面没有变大。
/// </summary>
internal static class Elevation
{
    public static (bool Ok, string Message) RunServiceVerb(string verb)
    {
        try
        {
            var psi = new ProcessStartInfo(AppInfo.ExePath)
            {
                UseShellExecute = true,
                Verb = "runas",
                // 不隐藏窗口：让用户看到“是 CampusNetAuth 在申请管理员”，而不是黑箱
            };
            psi.ArgumentList.Add("service");
            psi.ArgumentList.Add(verb);
            // 提权进程有自己的控制台，界面拿不到它的输出：让它把结果写成文件
            var result = Path.Combine(Path.GetTempPath(),
                $"cna-svc-{Environment.ProcessId}-{DateTime.UtcNow.Ticks}.json");
            psi.ArgumentList.Add("--result");
            psi.ArgumentList.Add(result);
            Log.Info("请求管理员权限：service {0}（{1}）", verb, AppInfo.ExePath);
            var p = Process.Start(psi);
            if (p == null) return (false, "无法启动提权进程");
            if (!p.WaitForExit(180_000))
                return (false, "提权进程超时（180s），请看服务日志");
            var message = TryReadMessage(result);
            try { if (File.Exists(result)) File.Delete(result); } catch { }
            if (!string.IsNullOrWhiteSpace(message))
            {
                Log.Info("提权进程返回：exit={0} | {1}", p.ExitCode, message);
                return (p.ExitCode == 0, message);
            }
            Log.Warn("提权进程没有任何结果输出：exit={0}", p.ExitCode);
            return p.ExitCode == 0
                ? (true, "已执行")
                : (false, "执行失败（退出码 " + p.ExitCode + "），详情见 service status 或日志");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (false, "已取消管理员授权");
        }
        catch (Exception e)
        {
            return (false, "提权失败：" + e.Message);
        }
    }

    private static string? TryReadMessage(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))
                as System.Text.Json.Nodes.JsonObject;
            var msg = json?["message"]?.GetValue<string>();
            return string.IsNullOrWhiteSpace(msg) ? null : msg;
        }
        catch
        {
            return null;
        }
    }
}

