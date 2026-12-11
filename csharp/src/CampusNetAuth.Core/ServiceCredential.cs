using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace CampusNetAuth;

public enum ServiceCredentialKind
{
    None,
    LsaSecret,
    MachineDpapi,
}

/// <summary>
/// 服务态凭据：优先存 LSA Secret（只有 SYSTEM 能解），LSA 不可用时回落机器级 DPAPI + 严格 ACL。
///
/// 为什么不用用户 DPAPI：SYSTEM 解不开用户 scope 的凭据。而机器 DPAPI 的密文"本机任何进程
/// 都能解"，安全性完全押在文件 ACL 上；LSA 的解密权由系统强制只给 SYSTEM，ACL 配错也不暴露。
/// </summary>
public static class ServiceCredential
{
    private const string SecretName = "CampusNetAuthSvc.Cred.v1";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("CampusNetAuth.Service.v1");

    /// <summary>服务凭据固定放 ProgramData：提权助手在用户态运行，不能落到用户的 %APPDATA% 里。</summary>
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

    /// <summary>离线自检用：强制走 DPAPI 分支，避免在开发机上写真实的 LSA Secret。</summary>
    private static bool ForceDpapi =>
        Environment.GetEnvironmentVariable("CNA_SVC_CRED") == "dpapi";

    public static ServiceCredentialKind Kind
    {
        get
        {
            if (File.Exists(FallbackPath))
            {
                // 空文件表示"已删除但删不掉"（见 Delete），不能算作有效存储
                try
                {
                    return new FileInfo(FallbackPath).Length > 0
                        ? ServiceCredentialKind.MachineDpapi
                        : ServiceCredentialKind.None;
                }
                catch { return ServiceCredentialKind.None; }
            }
            return !ForceDpapi && LsaRead() != null ? ServiceCredentialKind.LsaSecret
                : ServiceCredentialKind.None;
        }
    }

    public static bool Save(string password)
    {
        if (string.IsNullOrEmpty(password)) return false;
        if (!ForceDpapi && LsaWrite(password)) return true;
        // 降级：机器级 DPAPI。文件必须由调用方收紧 ACL（安装助手负责）
        try
        {
            Directory.CreateDirectory(ServiceDir);
            var blob = ProtectedData.Protect(Encoding.UTF8.GetBytes(password), Entropy,
                DataProtectionScope.LocalMachine);
            File.WriteAllBytes(FallbackPath, blob);
            // 机器 DPAPI 的密文本机任何进程都能解，安全全押在文件 ACL 上：
            // 目录对 Users 是可读的，所以必须单独把这个文件收紧到 SYSTEM/Administrators
            TightenFileAcl(FallbackPath);
            Log.Warn("LSA Secret 写入失败，已降级为机器级 DPAPI（文件已收紧到 SYSTEM/Administrators）");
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
        var lsa = ForceDpapi ? null : LsaRead();
        if (lsa != null) return lsa;
        try
        {
            if (!File.Exists(FallbackPath)) return null;
            var raw = ProtectedData.Unprotect(File.ReadAllBytes(FallbackPath), Entropy,
                DataProtectionScope.LocalMachine);
            return Encoding.UTF8.GetString(raw);
        }
        catch (Exception e)
        {
            Log.Debug("读取降级凭据失败：{0}", e.Message);
            return null;
        }
    }

    /// <summary>
    /// 服务以 SYSTEM 跑起来后，把安装时降级成 DPAPI 的凭据升级成 LSA Secret。
    /// 安装助手是管理员令牌，写 LSA 未必成功；系统服务一定有权限。
    /// </summary>
    public static bool TryMigrateToLsa()
    {
        try
        {
            if (ForceDpapi || Kind != ServiceCredentialKind.MachineDpapi) return false;
            var password = Load();
            if (string.IsNullOrEmpty(password)) return false;
            if (!LsaWrite(password)) return false;
            // 升级成功就抹掉落盘的那份（删不掉就清空）
            if (File.Exists(FallbackPath)) File.Delete(FallbackPath);
            if (File.Exists(FallbackPath)) File.WriteAllBytes(FallbackPath, Array.Empty<byte>());
            Log.Info("服务凭据已从机器 DPAPI 升级为 LSA Secret");
            return true;
        }
        catch (Exception e)
        {
            Log.Warn("凭据升级 LSA 失败（继续使用 DPAPI）: {0}", e.Message);
            return false;
        }
    }

    /// <summary>把单个文件收紧到 SYSTEM/Administrators，去掉继承。</summary>
    private static void TightenFileAcl(string path)
    {
        // 只有提权进程（安装助手）才动 ACL：普通用户改 DACL 会把自己锁在外面，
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

    public static bool Delete()
    {
        var ok = ForceDpapi || LsaDelete();
        try
        {
            if (File.Exists(FallbackPath)) File.Delete(FallbackPath);
            // 文件被占用/删除被拦截时，至少把内容清空——契约是"删掉之后读不出密码"
            if (File.Exists(FallbackPath)) File.WriteAllBytes(FallbackPath, Array.Empty<byte>());
        }
        catch (Exception e)
        {
            Log.Warn("删除降级凭据失败：{0}", e.Message);
            ok = false;
        }
        return ok;
    }

    // ---------- LSA Secret ----------

    private const uint PolicyCreateSecret = 0x00000020;
    private const uint PolicyAllAccess = 0x00F0FFFu;

    [StructLayout(LayoutKind.Sequential)]
    private struct LsaUnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LsaObjectAttributes
    {
        public uint Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint LsaOpenPolicy(IntPtr systemName, ref LsaObjectAttributes attrs,
        uint access, out IntPtr policy);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint LsaStorePrivateData(IntPtr policy, ref LsaUnicodeString key, IntPtr data);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint LsaRetrievePrivateData(IntPtr policy, ref LsaUnicodeString key,
        out IntPtr data);

    [DllImport("advapi32.dll")]
    private static extern uint LsaClose(IntPtr policy);

    [DllImport("advapi32.dll")]
    private static extern uint LsaFreeMemory(IntPtr buffer);

    [DllImport("advapi32.dll")]
    private static extern int LsaNtStatusToWinError(uint status);

    private static LsaUnicodeString ToLsaString(string value)
    {
        var bytes = Encoding.Unicode.GetBytes(value);
        var buffer = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, buffer, bytes.Length);
        return new LsaUnicodeString
        {
            Length = (ushort)bytes.Length,
            MaximumLength = (ushort)bytes.Length,
            Buffer = buffer,
        };
    }

    private static bool LsaWrite(string password)
    {
        IntPtr policy = IntPtr.Zero;
        IntPtr payload = IntPtr.Zero;
        var key = ToLsaString(SecretName);
        try
        {
            var attrs = new LsaObjectAttributes { Length = (uint)Marshal.SizeOf<LsaObjectAttributes>() };
            // 写 secret 需要 POLICY_CREATE_SECRET；管理员令牌在提权助手里已具备
            if (LsaNtStatusToWinError(LsaOpenPolicy(IntPtr.Zero, ref attrs,
                    PolicyCreateSecret | PolicyAllAccess, out policy)) != 0)
                return false;

            var value = ToLsaString(password);
            payload = Marshal.AllocHGlobal(Marshal.SizeOf<LsaUnicodeString>());
            Marshal.StructureToPtr(value, payload, false);
            var status = LsaStorePrivateData(policy, ref key, payload);
            Marshal.DestroyStructure<LsaUnicodeString>(payload);
            Marshal.FreeHGlobal(value.Buffer);
            return LsaNtStatusToWinError(status) == 0;
        }
        catch (Exception e)
        {
            Log.Debug("LSA 写入异常：{0}", e.Message);
            return false;
        }
        finally
        {
            if (payload != IntPtr.Zero) Marshal.FreeHGlobal(payload);
            if (key.Buffer != IntPtr.Zero) Marshal.FreeHGlobal(key.Buffer);
            if (policy != IntPtr.Zero) LsaClose(policy);
        }
    }

    private static string? LsaRead()
    {
        IntPtr policy = IntPtr.Zero;
        IntPtr data = IntPtr.Zero;
        var key = ToLsaString(SecretName);
        try
        {
            var attrs = new LsaObjectAttributes { Length = (uint)Marshal.SizeOf<LsaObjectAttributes>() };
            if (LsaNtStatusToWinError(LsaOpenPolicy(IntPtr.Zero, ref attrs,
                    PolicyAllAccess, out policy)) != 0)
                return null;

            if (LsaNtStatusToWinError(LsaRetrievePrivateData(policy, ref key, out data)) != 0)
                return null;
            var str = Marshal.PtrToStructure<LsaUnicodeString>(data);
            if (str.Buffer == IntPtr.Zero || str.Length == 0) return null;
            return Marshal.PtrToStringUni(str.Buffer, str.Length / 2);
        }
        catch (Exception e)
        {
            Log.Debug("LSA 读取异常：{0}", e.Message);
            return null;
        }
        finally
        {
            if (data != IntPtr.Zero) LsaFreeMemory(data);
            if (key.Buffer != IntPtr.Zero) Marshal.FreeHGlobal(key.Buffer);
            if (policy != IntPtr.Zero) LsaClose(policy);
        }
    }

    private static bool LsaDelete()
    {
        IntPtr policy = IntPtr.Zero;
        var key = ToLsaString(SecretName);
        try
        {
            var attrs = new LsaObjectAttributes { Length = (uint)Marshal.SizeOf<LsaObjectAttributes>() };
            if (LsaNtStatusToWinError(LsaOpenPolicy(IntPtr.Zero, ref attrs,
                    PolicyCreateSecret | PolicyAllAccess, out policy)) != 0)
                return false;
            // data = NULL 表示删除
            var status = LsaStorePrivateData(policy, ref key, IntPtr.Zero);
            return LsaNtStatusToWinError(status) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (key.Buffer != IntPtr.Zero) Marshal.FreeHGlobal(key.Buffer);
            if (policy != IntPtr.Zero) LsaClose(policy);
        }
    }
}
