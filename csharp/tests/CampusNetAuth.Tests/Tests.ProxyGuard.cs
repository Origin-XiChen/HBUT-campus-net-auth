namespace CampusNetAuth.Tests;

/// <summary>系统代理守卫的决策矩阵与 PAC/代理串解析（不碰真实注册表）。</summary>
public static class ProxyGuardTests
{
    /// <summary>四种输入组合下的"是否关代理"必须与设计文档一致。</summary>
    public static void DecisionMatrix()
    {
        var off = ProxyGuard.Decide("off", true, true, false);
        Assert.False(off.Disable, "关闭功能时一律不碰");

        var explicitAction = ProxyGuard.Decide("auto", null, true, true);
        Assert.True(explicitAction.Disable, "界面/CLI 显式动作应关闭");

        var onCampus = ProxyGuard.Decide("auto", true, true, true);
        Assert.True(onCampus.Disable, "校园网内应关闭");
        Assert.False(onCampus.OffCampusDeadProxy, "校园网内不算死代理");

        var offCampusNoProxy = ProxyGuard.Decide("auto", false, false, null);
        Assert.False(offCampusNoProxy.Disable, "校外没开代理不该动");

        var offCampusAlive = ProxyGuard.Decide("auto", false, true, true);
        Assert.False(offCampusAlive.Disable, "校外代理还活着不该动");

        var offCampusUnknown = ProxyGuard.Decide("auto", false, true, null);
        Assert.False(offCampusUnknown.Disable, "无法判断端口时保守不动");

        var offCampusDead = ProxyGuard.Decide("auto", false, true, false);
        Assert.True(offCampusDead.Disable, "校外死代理应关闭");
        Assert.True(offCampusDead.OffCampusDeadProxy, "应标记为死代理，日志要区分");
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
