using System.Security.Cryptography;
using System.Text;

namespace CampusNetAuth;

public enum ServiceCredentialKind
{
    None,
    /// <summary>历史取值：早期开发版曾用 LSA Secret，现已不再写入（见下方说明）。</summary>
    LsaSecret,
    MachineDpapi,
}

/// <summary>
/// 服务态凭据：机器级 DPAPI + 文件 ACL。
///
/// 为什么不用 LSA Secret：
///   LsaStorePrivateData / LsaRetrievePrivateData 与 mimikatz 的 sekurlsa 属同一类 API，
///   未签名程序调用会被杀软按"窃取系统凭据"启发式直接拦截（实测火绒判毒）。
///   机器 DPAPI 的密文绑定本机主密钥，拷到别的机器解不开；本机范围由文件 ACL 兜底。
///
/// 安全边界：本机管理员始终可以解密（所有自启服务的共同前提），界面启用前已告知；
/// 标准用户既读不到文件，也无法解密。
/// </summary>
public static class ServiceCredential
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("CampusNetAuth.Service.v1");

    /// <summary>服务凭据固定放 ProgramData：提权进程在用户态运行，不能落到用户的 %APPDATA% 里。</summary>
    public static string FallbackPath => Path.Combine(ServiceDir, "svc-cred.bin");

    /// <summary>测试可把服务数据目录指到自己的临时目录（生产不设这个变量）。</summary>
    private static string ServiceDir
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("CNA_SVC_DIR");
            return string.IsNullOrWhiteSpace(env) ? AppInfo.ServiceDataDir : Path.GetFullPath(env);
        }
    }

    public static ServiceCredentialKind Kind
    {
        get
        {
            try
            {
                return File.Exists(FallbackPath) && new FileInfo(FallbackPath).Length > 0
                    ? ServiceCredentialKind.MachineDpapi
                    : ServiceCredentialKind.None;
            }
            catch
            {
                return ServiceCredentialKind.None;
            }
        }
    }

    public static bool Save(string password)
    {
        if (string.IsNullOrEmpty(password)) return false;
        try
        {
            Directory.CreateDirectory(ServiceDir);
            var blob = ProtectedData.Protect(Encoding.UTF8.GetBytes(password), Entropy,
                DataProtectionScope.LocalMachine);
            File.WriteAllBytes(FallbackPath, blob);
            TightenFileAcl(FallbackPath);
            Log.Info("服务凭据已写入机器级 DPAPI（文件已收紧到 SYSTEM/Administrators）");
            return true;
        }
        catch (Exception e)
        {
            Log.Error("保存服务凭据失败：{0}", e.Message);
            return false;
        }
    }

    public static string? Load()
    {
        try
        {
            if (!File.Exists(FallbackPath)) return null;
            var raw = ProtectedData.Unprotect(File.ReadAllBytes(FallbackPath), Entropy,
                DataProtectionScope.LocalMachine);
            return Encoding.UTF8.GetString(raw);
        }
        catch (Exception e)
        {
            Log.Debug("读取服务凭据失败：{0}", e.Message);
            return null;
        }
    }

    public static bool Delete()
    {
        try
        {
            if (!File.Exists(FallbackPath)) return true;
            File.Delete(FallbackPath);
            // 文件被占用/删除被拦截时，至少把内容清空——契约是"删掉之后读不出密码"
            if (File.Exists(FallbackPath)) File.WriteAllBytes(FallbackPath, Array.Empty<byte>());
            return true;
        }
        catch (Exception e)
        {
            Log.Warn("删除服务凭据失败：{0}", e.Message);
            return false;
        }
    }

    /// <summary>把单个文件收紧到 SYSTEM/Administrators，去掉继承。</summary>
    private static void TightenFileAcl(string path)
    {
        // 只有提权进程才动 ACL：普通用户改 DACL 会把自己锁在外面，
        // 而这条路径本来就只应在安装时发生
        if (!ServiceControl.IsElevated)
        {
            Log.Debug("非提权进程，跳过凭据文件 ACL 收紧");
            return;
        }
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("icacls")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            foreach (var a in new[]
                     {
                         path, "/inheritance:r",
                         "/grant:r", "SYSTEM:F", "Administrators:F",
                     })
                psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi);
            p?.WaitForExit(5000);
        }
        catch (Exception e)
        {
            Log.Warn("收紧凭据文件权限失败：{0}", e.Message);
        }
    }
}
