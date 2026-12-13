using System.Text.Json.Nodes;

namespace CampusNetAuth.Tests;

/// <summary>PR #9 引入 --autostart 后的自启命令迁移判定（纯函数，不碰真实注册表）。</summary>
internal static class AutostartTests
{
    public static void MigrationDetection()
    {
        var dir = Path.Combine(AppInfo.DataDir, "autostart-test");
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "CampusNetAuth.exe");
        var other = Path.Combine(dir, "Other.exe");
        File.WriteAllText(exe, "stub");
        File.WriteAllText(other, "stub");

        Assert.True(Autostart.NeedsAutostartFlag($"\"{exe}\" daemon", exe),
            "旧格式 <exe> daemon 应被识别为待迁移");
        Assert.False(Autostart.NeedsAutostartFlag($"\"{exe}\" daemon --autostart", exe),
            "已带 --autostart 不应重复迁移");
        Assert.False(Autostart.NeedsAutostartFlag($"\"{other}\" daemon", exe),
            "指向别的部署时不接管");
        Assert.False(Autostart.NeedsAutostartFlag("", exe), "空值不迁移");
        Assert.False(Autostart.NeedsAutostartFlag(null, exe), "null 不迁移");
    }
}
