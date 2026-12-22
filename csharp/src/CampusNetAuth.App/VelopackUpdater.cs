using System.Diagnostics;
using System.Text.Json.Nodes;
using Velopack;
using Velopack.Sources;

namespace CampusNetAuth.App;

/// <summary>
/// 安装版（Velopack 布局）的内置更新：从 GitHub Release 读取 Velopack 更新清单。
/// 发布 Release 时必须同时上传 `releases.win.json` 与 `*.nupkg`（vpk pack 产物）。
/// </summary>
internal static class VelopackUpdater
{
    private const string StateKey = "velo_update_last";
    private const long SuccessTtl = 6 * 3600;
    private const long FailTtl = 300;
    private static int _checking;
    private static int _applying;

    private sealed class ProgressState
    {
        public int Percent;
        public long Total;
        public long Downloaded;
        public double Speed;
        public string Phase = "";
    }

    private static readonly object ProgressLock = new();
    private static readonly ProgressState Current = new();

    public static JsonObject ProgressJson()
    {
        lock (ProgressLock)
        {
            return new JsonObject
            {
                ["percent"] = Current.Percent,
                ["total"] = Current.Total,
                ["downloaded"] = Current.Downloaded,
                ["speed"] = Current.Speed,
                ["phase"] = Current.Phase,
            };
        }
    }

    private static void SetProgress(int percent, long total, long downloaded, double speed, string phase)
    {
        lock (ProgressLock)
        {
            Current.Percent = percent;
            Current.Total = total;
            Current.Downloaded = downloaded;
            Current.Speed = speed;
            Current.Phase = phase;
        }
    }

    /// <summary>升级后缓存里的 available 是按旧版本算的：按当前程序集版本重算。</summary>
    private static JsonObject Normalize(JsonObject info)
    {
        var result = (JsonObject)info.DeepClone();
        var latest = result.GetString("latest");
        var changed = !string.Equals(result.GetString("current"), AppInfo.Version,
            StringComparison.OrdinalIgnoreCase);
        result["current"] = AppInfo.Version;
        if (latest.Length == 0 && result.GetBool("ok"))
        {
            result["latest"] = AppInfo.Version;
            result["name"] = AppInfo.AppName + " " + AppInfo.Version;
        }
        if (changed)
            result["available"] = latest.Length > 0 && VersionNewer(latest, AppInfo.Version);
        return result;
    }

    private static bool VersionNewer(string latest, string current)
    {
        try
        {
            return SemanticVersion.Parse(latest).CompareTo(SemanticVersion.Parse(current)) > 0;
        }
        catch
        {
            return AppInfo.IsNewer(latest, current);
        }
    }

    private static UpdateManager Manager(string? mirrorId = null)
    {
        var github = new GithubSource($"https://github.com/{AppInfo.GitHubRepo}", null,
            // 预发布构建、或用户选了"开发通道"时收预发布 Release
            AppInfo.Version.Contains('-')
            || Config.Load().GetString("update_channel") == "dev");
        // 清单永远走 GitHub；镜像只接管资产下载，未知线路回落直连
        var mirror = UpdateMirrors.Find(mirrorId);
        IUpdateSource source = mirror is { Prefix.Length: > 0 }
            ? new MirrorUpdateSource(github, mirror)
            : github;
        return new UpdateManager(source);
    }

    private static void SaveMirrorChoice(string mirrorId)
    {
        try
        {
            if (Config.Load().GetString("update_mirror") == mirrorId) return;
            if (!Config.Edit(cfg => cfg["update_mirror"] = mirrorId)) Log.Warn("未能保存更新线路偏好");
        }
        catch (Exception e)
        {
            Log.Debug("保存更新线路失败: {0}", e.Message);
        }
    }

    public static (bool Ok, string Message, UpdateInfo? Update) Check()
    {
        if (!AppInfo.IsInstalled) return (false, "开发态不使用 Velopack 更新", null);
        try
        {
            var update = Manager().CheckForUpdatesAsync().GetAwaiter().GetResult();
            if (update == null) return (true, "已是最新版本", null);
            return (true, $"发现 v{update.TargetFullRelease.Version}", update);
        }
        catch (Exception e)
        {
            Log.Warn("Velopack 检查更新失败: {0}", e.Message);
            return (false, e.Message, null);
        }
    }

    /// <summary>
    /// 带缓存的检查结果（状态卡片与手动检查共用）。成功缓存 6 小时、失败 5 分钟。
    /// 返回字段与绿色版 UpdateCheck 对齐，UI 无需区分两种模式。
    /// </summary>
    public static JsonObject CheckInfo(bool force=false)
    {
        var cached = LoadCached();
        if (!force && cached != null && Fresh(cached)) return Normalize(cached);

        var (ok, message, update) = Check();
        var latest = update?.TargetFullRelease.Version.ToString()
                     ?? (ok ? AppInfo.Version : "");
        var info = new JsonObject
        {
            ["ok"] = ok,
            ["current"] = AppInfo.Version,
            ["latest"] = latest,
            ["available"] = update != null,
            ["url"] = AppInfo.GitHubReleasesUrl,
            ["name"] = latest.Length > 0 ? AppInfo.AppName + " " + latest : "",
            ["published_at"] = "",
            ["checked_at"] = Utils.Now(),
            ["error"] = ok ? "" : message,
            ["asset_url"] = "",
            ["asset_size"] = update?.TargetFullRelease.Size ?? 0,
            ["asset_sha256"] = "",
        };
        SaveCached(info);
        return Normalize(info);
    }

    /// <summary>状态轮询用：返回缓存；缓存过期时在后台补查一次，绝不阻塞接口。</summary>
    public static JsonObject GetInfoOrStartCheck()
    {
        var cached = LoadCached();
        if (cached != null && Fresh(cached)) return Normalize(cached);
        if (Interlocked.CompareExchange(ref _checking, 1, 0) == 0)
        {
            Task.Run(() =>
            {
                try { CheckInfo(force: true); }
                finally { Interlocked.Exchange(ref _checking, 0); }
            });
        }
        return cached != null
            ? Normalize(cached)
            : new JsonObject
            {
                ["ok"] = false,
                ["current"] = AppInfo.Version,
                ["latest"] = "",
                ["available"] = false,
                ["url"] = AppInfo.GitHubReleasesUrl,
                ["name"] = "",
                ["published_at"] = "",
                ["checked_at"] = 0,
                ["error"] = "",
                ["asset_url"] = "",
                ["asset_size"] = 0,
                ["asset_sha256"] = "",
            };
    }

    private static JsonObject? LoadCached()
    {
        try
        {
            return State.Load()[StateKey]?.DeepClone() as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    private static bool Fresh(JsonObject info)
    {
        var checkedAt = info.GetInt64("checked_at");
        if (checkedAt <= 0) return false;
        var ttl = info.GetBool("ok") ? SuccessTtl : FailTtl;
        return Utils.Now() - checkedAt < ttl;
    }

    private static void SaveCached(JsonObject info)
    {
        try
        {
            State.Update(new JsonObject { [StateKey] = info.DeepClone() });
        }
        catch (Exception e)
        {
            Log.Debug("保存更新检查结果失败: {0}", e.Message);
        }
    }

    /// <summary>
    /// 预计下载量与进度文案：有可用 delta 时只下载差分包。Velopack 在 delta 无法应用时
    /// 会自动回退完整包，此时回调百分比仍准确，但字节数按增量估算会偏小（不影响升级）。
    /// </summary>
    private static (long Total, string Phase, bool Delta) ExpectedDownload(UpdateInfo update)
    {
        var deltas = update.DeltasToTarget;
        if (deltas is { Length: > 0 })
        {
            // Velopack 只有在"基线就是本机这版 + 本地有基线完整包"时才真能用增量；
            // 否则它会静默回退完整包，进度条按增量算就会显示成 100% 却还在下。
            var baseVer = update.BaseRelease?.Version?.ToString();
            var baseOk = baseVer == null
                         || string.Equals(baseVer, AppInfo.Version, StringComparison.OrdinalIgnoreCase);
            var basePkgOk = baseVer == null
                            || File.Exists(Path.Combine(PackagesDir,
                                $"CampusNetAuth-{baseVer}-full.nupkg"));
            if (baseOk && basePkgOk)
            {
                long sum = 0;
                foreach (var d in deltas) sum += d.Size;
                if (sum > 0) return (sum, "下载中（增量）", true);
            }
            Log.Info("增量不可用（基线 {0} 与本机 {1} 不匹配或缺少本地完整包），按完整包下载",
                baseVer ?? "?", AppInfo.Version);
        }
        return (update.TargetFullRelease.Size, "下载中（完整包）", false);
    }

    /// <summary>Velopack 的下载缓存目录（安装根目录下的 packages）。</summary>
    private static string PackagesDir
    {
        get
        {
            var root = Path.GetDirectoryName(AppInfo.BaseDir) ?? AppInfo.BaseDir;
            return Path.Combine(root, "packages");
        }
    }

    /// <summary>当前版本目标包在磁盘上的最大分片（Velopack 下载时会写 *partial*）。</summary>
    private static long LargestPartial(string version)
    {
        try
        {
            var dir = new DirectoryInfo(PackagesDir);
            if (!dir.Exists) return 0;
            long max = 0;
            foreach (var f in dir.GetFiles($"*{version}*.partial*"))
                max = Math.Max(max, f.Length);
            return max;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>下载并应用更新（会重启应用；调用方应在后台任务里跑）。</summary>
    public static (string Status, string Output) DownloadAndApply(string? mirrorId = null)
    {
        if (!AppInfo.IsInstalled) return ("error", "开发态不支持内置更新");
        // UI 弹窗被误关后可能重复点「下载」，同一进程只允许一个 Velopack 操作
        if (Interlocked.CompareExchange(ref _applying, 1, 0) != 0)
            return ("error", "更新已在进行中，请稍候…");
        try
        {
            var mirror = UpdateMirrors.Find(mirrorId);
            if (mirror != null) SaveMirrorChoice(mirror.Id);
            var restoreService = false;
            SetProgress(0, 0, 0, 0, "检查更新");
            try
            {
                var mgr = Manager(mirror?.Id);
                var update = mgr.CheckForUpdatesAsync().GetAwaiter().GetResult();
                if (update == null) return ("no_update", "已是最新版本");
                var (total, phase, delta) = ExpectedDownload(update);
                var fullSize = update.TargetFullRelease.Size;
                var switched = false;
                Log.Info("更新下载线路：{0}", mirror?.Name ?? "GitHub 直连");
                var clock = Stopwatch.StartNew();
                long lastBytes = 0;
                var lastMs = 0.0;
                var speed = 0.0;
                SetProgress(0, total, 0, 0, phase);
                mgr.DownloadUpdates(update, pct =>
                {
                    var ms = clock.Elapsed.TotalMilliseconds;
                    // 真回退了完整包：增量口径立刻作废，否则进度会"提前 100% 但还在下"
                    var onDisk = LargestPartial(update.TargetFullRelease.Version.ToString());
                    if (delta && onDisk > total + 512 * 1024)
                    {
                        delta = false;
                        switched = true;
                        total = fullSize;
                        phase = "下载中（已回退完整包）";
                        Log.Warn("增量不可用，Velopack 已回退完整包：{0:N1} MB / {1:N1} MB",
                            onDisk / 1048576.0, fullSize / 1048576.0);
                    }
                    var bytes = onDisk > 0
                        ? onDisk
                        : (total > 0 ? total * Math.Clamp(pct, 0, 100) / 100 : 0);
                    var shown = total > 0
                        ? (int)Math.Clamp(bytes * 100 / total, 0, 99)
                        : (int)Math.Clamp(pct, 0, 100);
                    if (ms - lastMs >= 250)
                    {
                        var inst = (bytes - lastBytes) * 1000.0 / Math.Max(1, ms - lastMs);
                        if (!switched || inst >= 0) speed = speed <= 0 ? inst : speed * 0.7 + inst * 0.3;
                        lastBytes = bytes;
                        lastMs = ms;
                        SetProgress(shown, total, bytes, speed, phase);
                    }
                });
                if (delta)
                    Log.Info("本次更新使用增量包，预计下载 {0:N1} MB（完整包 {1:N1} MB）",
                        total / 1048576.0, update.TargetFullRelease.Size / 1048576.0);
                SetProgress(100, total, total, speed, "校验安装");
                // 服务正锁着 current\ 下的 exe/dll：不停掉它，Velopack 替换文件会失败，
                // 表现就是更新器弹窗报错、版本没变、下次又提示更新。
                var service = ServiceControl.Query();
                if (service.Error != null) throw new InvalidOperationException(service.Error);
                var (stopped, stopMsg) = ServiceControl.StopService(25);
                Log.Info("更新前停止服务：{0}", stopMsg);
                if (!stopped) throw new InvalidOperationException(stopMsg);
                restoreService = service.Running;
                Log.Info("更新包已下载，准备重启应用：v{0}", update.TargetFullRelease.Version);
                SetProgress(100, total, total, speed, "正在交给更新器");
                // ApplyUpdatesAndRestart 默认不带 --silent，Update.exe 会弹原生进度窗口；
                // 这里显式静默，应用仍需自行退出，更新器会在进程退出后接管。
                mgr.WaitExitThenApplyUpdates(update.TargetFullRelease, silent: true, restart: true,
                    restartArgs: Array.Empty<string>());
                restoreService = false;
                // WebView2 的消息泵可能让 Environment.Exit 挂住；更新器只等 60 秒，
                // 挂住就会弹"正在安装更新/确定"。直接自杀，进程一定退出。
                try { Process.GetCurrentProcess().Kill(); }
                catch { Environment.Exit(0); }
                return ("restarting", "更新已交给更新器，正在重启应用");
            }
            catch (Exception e)
            {
                Log.Error("Velopack 更新失败: {0}", e.Message);
                SetProgress(0, 0, 0, 0, "失败");
                var message = e.Message;
                if (restoreService && !ServiceControl.StartService().Ok) message += "；未能恢复开机认证服务";
                return ("error", message);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _applying, 0);
        }
    }

    public static string? LatestVersion()
    {
        var (ok, _, update) = Check();
        return ok && update != null ? update.TargetFullRelease.Version.ToString() : null;
    }
}
