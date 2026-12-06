namespace CampusNetAuth.Tests;

/// <summary>更新链路的安全校验：URL 白名单 + 大小/SHA256/PE 版本/ProductName。</summary>
public static class UpdateSecurityTests
{
    private static string Repo => AppInfo.GitHubRepo;

    /// <summary>只允许本仓库 Release 下的资产；http:// 、其他仓库、发布页都不能当资产下载。</summary>
    public static void AllowedUrls()
    {
        var asset = $"https://github.com/{Repo}/releases/download/V1.0.7/CampusNetAuth.exe";
        Assert.True(UpdateCheck.AllowedAsset(asset), "本仓库 Release 资产应允许");

        Assert.False(UpdateCheck.AllowedAsset(
            $"http://github.com/{Repo}/releases/download/V1.0.7/CampusNetAuth.exe"), "http 应拒绝");
        Assert.False(UpdateCheck.AllowedAsset(
            $"https://github.com/someone-else/{Repo}/releases/download/V1.0.7/a.exe"), "其他仓库应拒绝");
        Assert.False(UpdateCheck.AllowedAsset(
            $"https://github.com/{Repo}/releases/tag/V1.0.7"), "发布页不是资产");
        Assert.False(UpdateCheck.AllowedAsset(
            $"https://github.com/{Repo}/releases/download@evil.example.com/a.exe"), "伪造前缀应拒绝");
        Assert.False(UpdateCheck.AllowedAsset(
            $"https://github.com.evil.example.com/{Repo}/releases/download/V1.0.7/a.exe"), "伪造域名应拒绝");
        Assert.False(UpdateCheck.AllowedAsset(""), "空地址应拒绝");
        Assert.False(UpdateCheck.AllowedAsset("file:///C:/Windows/System32/calc.exe"), "本地文件应拒绝");

        Assert.True(UpdateCheck.AllowedPage($"https://github.com/{Repo}/releases/tag/V1.0.7"), "发布页应允许");
        Assert.False(UpdateCheck.AllowedPage("https://evil.example.com/releases/tag/V1.0.7"), "外部发布页应拒绝");
    }

    /// <summary>大小不符、SHA 不符、无版本信息、产品名错、版本不递增都必须拦下。</summary>
    public static void DownloadValidation()
    {
        var pe = ((string?)"1.0.7", (string?)AppInfo.AppName);
        const string sha = "aa";

        Assert.Equal("", UpdateCheck.ValidateDownloaded(100, 100, sha, sha, pe, "1.0.6"), "全部合规应通过");

        var size = UpdateCheck.ValidateDownloaded(99, 100, sha, sha, pe, "1.0.6");
        Assert.Contains("大小不符", size, "大小不足");

        var sizeExtra = UpdateCheck.ValidateDownloaded(101, 100, sha, sha, pe, "1.0.6");
        Assert.Contains("大小不符", sizeExtra, "大小超出");

        var badSha = UpdateCheck.ValidateDownloaded(100, 100, "bb", sha, pe, "1.0.6");
        Assert.Contains("SHA256", badSha, "摘要不符");

        var noSha = UpdateCheck.ValidateDownloaded(100, 100, "bb", "", pe, "1.0.6");
        Assert.Equal("", noSha, "没有声明摘要时跳过校验");

        var noVersion = UpdateCheck.ValidateDownloaded(100, 100, sha, sha, null, "1.0.6");
        Assert.Contains("没有版本信息", noVersion, "非 PE 文件");

        var badProduct = UpdateCheck.ValidateDownloaded(100, 100, sha, sha,
            ("1.0.7", (string?)"NotOurProduct"), "1.0.6");
        Assert.Contains("ProductName", badProduct, "产品名不符");

        var sameVersion = UpdateCheck.ValidateDownloaded(100, 100, sha, sha, ("1.0.6", AppInfo.AppName), "1.0.6");
        Assert.Contains("不高于当前", sameVersion, "同版本不应升级");

        var older = UpdateCheck.ValidateDownloaded(100, 100, sha, sha, ("1.0.5", AppInfo.AppName), "1.0.6");
        Assert.Contains("不高于当前", older, "旧版本不应升级");
    }

    /// <summary>不是 PE 的文件读不出产品名/版本，必须返回 null 而不是崩溃。</summary>
    public static void PeVersionRejectsGarbage()
    {
        var dir = Path.Combine(AppInfo.DataDir, "selftest_pe");
        Directory.CreateDirectory(dir);
        var txt = Path.Combine(dir, "fake.exe.txt");
        File.WriteAllText(txt, "this is not a PE file");
        Assert.IsNull(Upgrade.PeVersion(txt), "文本文件不应有 PE 版本");

        var junk = Path.Combine(dir, "fake.exe");
        var bytes = new byte[512];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i % 251);
        File.WriteAllBytes(junk, bytes);
        Assert.IsNull(Upgrade.PeVersion(junk), "随机字节不应有 PE 版本");

        Assert.IsNull(Upgrade.PeVersion(Path.Combine(dir, "missing.exe")), "不存在的文件应返回 null");

        // 沙箱里工作区内的目录可能删不掉；残留文件在 selftest 数据目录里，不影响结论
        try { Directory.Delete(dir, true); } catch { }
    }

    /// <summary>发布说明的版本号必须过白名单，避免拼进 URL 时被注入。</summary>
    public static void ReleaseNotesVersionGuard()
    {
        var (ok1, _, err1) = UpdateCheck.FetchNotes("../evil");
        Assert.False(ok1, "带路径的版本号应拒绝");
        Assert.Contains("版本号无效", err1, "应给出明确原因");

        var (ok2, _, err2) = UpdateCheck.FetchNotes("1.0.7/-/");
        Assert.False(ok2, "含斜杠的版本号应拒绝");
        Assert.Contains("版本号无效", err2, "应给出明确原因");
    }
}
