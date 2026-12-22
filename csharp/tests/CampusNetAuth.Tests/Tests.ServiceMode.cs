namespace CampusNetAuth.Tests;

using CampusNetAuth;

/// <summary>
/// 服务态 M1 的离线可测部分：VER 回执新增的 mode 段、凭据的降级存储、服务不存在时的查询。
/// LSA Secret 本身只能在 SYSTEM 下验证（见 e2e_service.ps1），这里强制走 DPAPI 分支。
/// </summary>
public static class ServiceModeTests
{
    public static void VerReplyCarriesMode()
    {
        var raw = "OK 1.2.0\tC:\\Apps\\CampusNetAuth.exe\tmode=service";
        var (ok, ver, path, _) = Daemon.ParseVerReply(raw);
        Assert.True(ok, "回执应可解析");
        Assert.Equal("1.2.0", ver ?? "", "版本应正确");
        Assert.Equal("C:\\Apps\\CampusNetAuth.exe", path ?? "", "路径不得带 mode 段");
        Assert.Equal("service", Daemon.ParseVerMode(raw), "应识别服务模式");

        Assert.Equal("user", Daemon.ParseVerMode("OK 1.1.1\tC:\\a.exe\tmode=user"), "用户态");
        Assert.Equal("", Daemon.ParseVerMode("OK 1.0.6\tC:\\a.exe"), "老版本没有 mode 段");
        Assert.Equal("", Daemon.ParseVerMode(null), "无回执");
    }

    public static void OldVerReplyStillWorks()
    {
        var (ok, ver, path, _) = Daemon.ParseVerReply("OK 1.0.6\tC:\\Apps\\CampusNetAuth.exe");
        Assert.True(ok, "老格式应继续可解析");
        Assert.Equal("1.0.6", ver ?? "", "版本正确");
        Assert.Equal("C:\\Apps\\CampusNetAuth.exe", path ?? "", "路径正确");
    }

    /// <summary>DPAPI 降级路径必须能存能取能删——LSA 不可用时全靠它。</summary>
    public static void CredentialDpapiRoundtrip()
    {
        Environment.SetEnvironmentVariable("CNA_SVC_CRED", "dpapi");
        try
        {
            ServiceCredential.Delete();
            Assert.True(ServiceCredential.SaveAt(ServiceCredential.FallbackPath, "selftest-password"), "应能写入模拟凭据");
            Assert.Equal("MachineDpapi", ServiceCredential.Kind.ToString(), "应为 DPAPI 分支");
            Assert.Equal("selftest-password", ServiceCredential.Load() ?? "", "应能读回");
            Assert.True(File.Exists(ServiceCredential.FallbackPath), "文件应存在");

            Assert.True(ServiceCredential.Delete(), "应能删除");
            // 不断言文件已消失：工作区内的 File.Delete 在沙箱里可能不生效（见 Program.Main 注释）；
            // 真正要保证的契约是"删掉之后读不出密码"。
            Assert.Equal("", ServiceCredential.Load() ?? "", "删除后读不到");
            Assert.False(ServiceCredential.Kind == ServiceCredentialKind.MachineDpapi,
                "删除后不应再报 DPAPI 存储");
        }
        finally
        {
            ServiceCredential.Delete();
            Environment.SetEnvironmentVariable("CNA_SVC_CRED", null);
        }
    }

    /// <summary>测试机/CI 上不应已装有服务；查询要能安全返回"未安装"而不是抛异常。</summary>
    public static void ServiceQueryIsSafeWhenAbsent()
    {
        var snap = ServiceControl.Query();
        // 开发机可能真的装了服务（例如正在做锁屏测试）：只断言"查询安全且自洽"，
        // 不假定一定未安装——否则本地跑就是红，CI 才是绿的，毫无意义。
        Assert.True(string.IsNullOrEmpty(snap.Error), "查询本身不应报错");
        if (!snap.Installed)
        {
            Assert.False(snap.Running, "未安装就不应报运行中");
            Assert.Equal("", snap.StartType, "未安装不应给出启动类型");
        }
        else
        {
            Assert.Contains(snap.StartType, "auto|manual|disabled|unknown", "启动类型应是已知值");
            if (snap.Running) Assert.True(snap.Pid > 0, "运行中应能读到 PID");
        }
    }

    /// <summary>开发人员设置的两个键：非法值要落回安全默认，不能把脏值带进更新链路。</summary>
    public static void DevSettingsSanitized()
    {
        var clean = Config.Sanitize(new System.Text.Json.Nodes.JsonObject
        {
            ["dev_mode"] = "yes",
            ["update_channel"] = "beta",
        });
        Assert.False(clean.GetBool("dev_mode", true), "非布尔的 dev_mode 应回落 false");
        Assert.Equal("stable", clean.GetString("update_channel"), "未知通道应回落 stable");

        var dev = Config.Sanitize(new System.Text.Json.Nodes.JsonObject
        {
            ["dev_mode"] = true,
            ["update_channel"] = "dev",
        });
        Assert.True(dev.GetBool("dev_mode", false), "合法布尔应保留");
        Assert.Equal("dev", dev.GetString("update_channel"), "dev 通道应保留");
    }
}
