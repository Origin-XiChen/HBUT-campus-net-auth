namespace CampusNetAuth.Tests;

/// <summary>守护控制通道的回执解析（STOP/CHECK 之外唯一带数据的指令就是 VER）。</summary>
public static class DaemonProtocolTests
{
    /// <summary>正常回执：`OK &lt;版本&gt;\t&lt;exe 路径&gt;`。</summary>
    public static void VerReplyParsesVersionAndPath()
    {
        var ok = Daemon.ParseVerReply("OK 1.0.6\tC:\\Apps\\CampusNetAuth\\CampusNetAuth.exe");
        Assert.True(ok.Ok, "正常回执应解析成功");
        Assert.Equal("1.0.6", ok.Version, "版本");
        Assert.Equal("C:\\Apps\\CampusNetAuth\\CampusNetAuth.exe", ok.ExePath, "路径");
    }

    /// <summary>没有路径字段时不报错（老版本只回版本号）。</summary>
    public static void VerReplyWithoutPath()
    {
        var ok = Daemon.ParseVerReply("OK 1.0.6");
        Assert.True(ok.Ok, "只有版本号也应成功");
        Assert.Equal("1.0.6", ok.Version, "版本");
        Assert.IsNull(ok.ExePath, "无路径应为 null");

        var padded = Daemon.ParseVerReply("  ok  1.0.6  ");
        Assert.True(padded.Ok, "大小写与空白应容忍");
        Assert.Equal("1.0.6", padded.Version, "版本");
    }

    /// <summary>0.5.0 之前的守护不认识 VER，直接关连接 → 读回 0 字节。</summary>
    public static void VerReplyEmptyMeansLegacy()
    {
        foreach (var raw in new[] { "", "   ", "\r\n" })
        {
            var r = Daemon.ParseVerReply(raw);
            Assert.False(r.Ok, "空回执应判失败");
            Assert.Contains("无回执", r.Detail, "应提示旧版守护");
        }
        Assert.False(Daemon.ParseVerReply(null).Ok, "null 应判失败");
    }

    /// <summary>乱回执不能崩，必须给出可读原因。</summary>
    public static void VerReplyGarbage()
    {
        var r = Daemon.ParseVerReply("HTTP/1.1 400 Bad Request");
        Assert.False(r.Ok, "非 OK 前缀应失败");
        Assert.Contains("回执无法解析", r.Detail, "应说明无法解析");

        var emptyVer = Daemon.ParseVerReply("OK ");
        Assert.False(emptyVer.Ok, "版本为空应失败");
        Assert.Contains("回执无法解析", emptyVer.Detail, "应说明无法解析");
    }

    /// <summary>长回执只截断展示，不能越界。</summary>
    public static void VerReplyTruncatesDetail()
    {
        var r = Daemon.ParseVerReply("WAT" + new string('x', 5000));
        Assert.False(r.Ok, "应失败");
        Assert.True(r.Detail.Length < 200, "错误详情应截断，实际 " + r.Detail.Length);
    }
}
