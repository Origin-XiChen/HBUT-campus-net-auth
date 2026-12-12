namespace CampusNetAuth.Tests;

/// <summary>系统代理守卫的决策矩阵与 PAC/代理串解析（不碰真实注册表）。</summary>
public static class ProxyGuardTests
{
    public static void DecisionMatrix()
    {
        var local = new ProxyGuard.ProxyState(true, "127.0.0.1:7890", "", false, true, "");
        Assert.False(ProxyGuard.ShouldClear(local, local, "off", []), "等待期间关闭守卫");
        Assert.False(ProxyGuard.ShouldClear(local, local with { Server = "localhost:8080" },
            "auto", []), "等待期间切换代理");
        Assert.False(ProxyGuard.ShouldClear(local, local, "auto", [7890]), "等待期间客户端启动");
        Assert.True(ProxyGuard.ShouldClear(local, local, "auto", []), "登录时本机端口无人监听");
        Assert.False(ProxyGuard.IsStale(local, [7890]), "客户端已启动或在宽限期内启动");
        Assert.False(ProxyGuard.IsStale(local with { Enabled = false }, []), "代理已关闭");
        Assert.False(ProxyGuard.IsStale(local with { Pac = "example.pac" }, []), "保留 PAC");
        Assert.False(ProxyGuard.IsStale(local with { PacWpad = true }, []), "保留自动检测");
        var multi = local with { Server = "http=localhost:7890;https=[::1]:8080" };
        Assert.False(ProxyGuard.IsStale(multi, [8080]), "任一端口有监听就保留");
        Assert.True(ProxyGuard.IsStale(multi, []), "所有本机端口均无监听");
        foreach (var server in new[] { "", "proxy.example:8080", "localhost:0", "localhost:65536",
                     "localhost:7890;invalid", "localhost:7890;proxy.example:8080" })
            Assert.False(ProxyGuard.IsStale(local with { Server = server }, []), "保留非本机或未知配置");
    }

    /// <summary>PAC / ProxyServer 串解析：支持 host:port、scheme://host:port、分号分隔。</summary>
    public static void EndpointParsing()
    {
        var one = ProxyGuard.Endpoints("127.0.0.1:7890");
        Assert.Equal(1, one.Count, "单个地址");
        Assert.Equal("127.0.0.1", one[0].Host, "host");
        Assert.Equal(7890, one[0].Port, "port");

        var many = ProxyGuard.Endpoints("http://127.0.0.1:7890; 10.0.0.2:8080");
        Assert.Equal(2, many.Count, "分号分隔两个地址");
        Assert.Equal(8080, many[1].Port, "第二个端口");

        var pac = ProxyGuard.Endpoints("http=127.0.0.1:8080;https=127.0.0.1:8081");
        Assert.Equal(2, pac.Count, "按协议分配时应解析出两个");
        Assert.Equal(8081, pac[1].Port, "https 端口");

        Assert.Equal(0, ProxyGuard.Endpoints("").Count, "空串");
        Assert.Equal(0, ProxyGuard.Endpoints("127.0.0.1").Count, "缺端口应跳过");
        Assert.Equal(0, ProxyGuard.Endpoints("127.0.0.1:abc").Count, "端口非数字应跳过");
    }
}
