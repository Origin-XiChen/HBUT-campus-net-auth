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
    public static string FallbackPath => Path.Combine(AppInfo.ServiceDataDir, "svc-cred.bin");
    internal static Func<string, bool>? RestrictOverride { get; set; }
    public static bool HasFiles => Paths().Any(File.Exists);
    private static string[] Paths() => [FallbackPath, FallbackPath + ".new", FallbackPath + ".bak"];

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

    internal static bool SaveAt(string path, string password)
    {
        if (string.IsNullOrEmpty(password)) return false;
        try
        {
            Directory.CreateDirectory(AppInfo.ServiceDataDir);
            // 先收紧空文件，再写机器密文。临时文件与最终文件在同一目录，改名保留 ACL。
            File.Delete(path);
            using (File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            if (!(RestrictOverride ?? TightenFileAcl)(path)) return false;
            var blob = ProtectedData.Protect(Encoding.UTF8.GetBytes(password), Entropy,
                DataProtectionScope.LocalMachine);
            File.WriteAllBytes(path, blob);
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
            foreach (var path in Paths()) File.Delete(path);
            return !HasFiles;
        }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception e)
        {
            Log.Warn("删除服务凭据失败：{0}", e.Message);
            return false;
        }
    }

    /// <summary>把单个文件收紧到 SYSTEM/Administrators，去掉继承。</summary>
    private static bool TightenFileAcl(string path)
    {
        // 只有提权进程才动 ACL：普通用户改 DACL 会把自己锁在外面，
        // 而这条路径本来就只应在安装时发生
        if (!ServiceControl.IsElevated) return false;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            foreach (var a in new[]
                     {
                         path, "/inheritance:r",
                         "/grant:r", "*S-1-5-18:F", "*S-1-5-32-544:F",
                     })
                psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi);
            return p != null && p.WaitForExit(5000) && p.ExitCode == 0;
        }
        catch (Exception e)
        {
            Log.Warn("收紧凭据文件权限失败：{0}", e.Message);
            return false;
        }
    }
}
