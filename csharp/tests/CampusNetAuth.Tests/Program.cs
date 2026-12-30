using CampusNetAuth;

namespace CampusNetAuth.Tests;

/// <summary>最小测试框架：离线、零第三方依赖（与项目"自检"风格一致）。</summary>
public sealed class AssertionException : Exception
{
    public AssertionException(string message) : base(message) { }
}

public static class Assert
{
    public static void Equal<T>(T expected, T actual, string? what = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new AssertionException($"{what ?? "值"}不相等\n  期望: {expected}\n  实际: {actual}");
    }

    public static void True(bool cond, string? what = null)
    {
        if (!cond) throw new AssertionException(what ?? "期望为 true");
    }

    public static void False(bool cond, string? what = null)
    {
        if (cond) throw new AssertionException(what ?? "期望为 false");
    }

    public static void Contains(string needle, string haystack, string? what = null)
    {
        if (!haystack.Contains(needle, StringComparison.Ordinal))
            throw new AssertionException($"{what ?? "字符串"}不包含 {needle}");
    }

    public static void DoesNotContain(string needle, string haystack, string? what = null)
    {
        if (haystack.Contains(needle, StringComparison.Ordinal))
            throw new AssertionException($"{what ?? "字符串"}不应包含 {needle}");
    }

    public static void IsNull(object? value, string? what = null)
    {
        if (value != null) throw new AssertionException($"{what ?? "值"}应为 null，实际 {value}");
    }
}

public static class Program
{
    private static int _passed;
    private static readonly List<string> Failures = new();

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception e)
        {
            Failures.Add(name + ": " + e.Message);
            Console.WriteLine($"[FAIL] {name}\n       {e.Message.Replace("\n", "\n       ")}");
        }
    }

    /// <summary>手动探针：确认真实系统气泡能弹（含守护进程那条临时图标通道），默认测试不触发。</summary>
    private static int ManualProbe(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--pe")
        {
            var path = args[1];
            var info = Upgrade.PeVersion(path);
            var dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? "";
            Console.WriteLine($"exists={File.Exists(path)} name={Path.GetFileName(path)}");
            Console.WriteLine($"version={info?.Version} product={info?.Product}");
            Console.WriteLine($"newerThanCurrent={AppInfo.IsNewer(AppInfo.Version, info?.Version)}");
            Console.WriteLine($"unsafeDir={LegacyCleanup.IsUnsafeDir(dir)} dir={dir}");
            foreach (var m in new[]
                     {
                         "CampusNetAuthUninstall.exe", "CampusNetAuthDaemon.vbs",
                         "CampusNetAuthUI.vbs", "state.json", "config.json",
                         "campusnet.log", "daemon.pid",
                     })
            {
                Console.WriteLine($"marker {m}={File.Exists(Path.Combine(dir, m))}");
            }
            return 0;
        }
        if (!args.Contains("--notify")) return -1;
        var ok = Notify.System("校园网无感认证", "通知通道自检（临时图标通道）", 5, dedup: false);
        Console.WriteLine(ok ? "notify dispatched" : "notify failed");
        Thread.Sleep(1500);
        return ok ? 0 : 1;
    }

    private static void Main(string[] args)
    {
        // 自检不碰真实配置/状态：**每次运行一个独立子目录**。
        // 不用 %TEMP%（沙箱禁止写）也不复用同一个目录——工作区内的 File.Delete 在沙箱里
        // 可能不生效（和 .git/refs 同一类问题），复用目录会把上一轮的 state 带进来。
        var dataDir = Path.Combine(AppContext.BaseDirectory, "selftest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        Environment.SetEnvironmentVariable("CNA_DATA_DIR", dataDir);
        Environment.SetEnvironmentVariable("CNA_SERVICE", null);
        AppInfo.ServiceDataDir = Path.Combine(dataDir, "svc");
        ServiceCredential.RestrictOverride = path => Path.GetDirectoryName(path) == AppInfo.ServiceDataDir;
        AppInfo.SingletonPort = FakePortal.FreePort();
        ServiceControl.QueryOverride = () => new ServiceSnapshot();
        Autostart.ReadOverride = () => null;
        ProxyGuard.StateOverride = () => new(false, "", "", false, false, "");
        Http.LoopbackOnly = true;
        try
        {
            RunAll(args);
        }
        finally
        {
            try
            {
                if (Directory.Exists(dataDir)) Directory.Delete(dataDir, true);
            }
            catch
            {
                // 临时目录清理失败不影响测试结论
            }
        }
    }

    private static void RunAll(string[] args)
    {
        var probe = ManualProbe(args);
        if (probe >= 0)
        {
            Environment.ExitCode = probe;
            return;
        }

        Run("RSA 黄金向量", RsaGoldenTests.GoldenVectors);
        Run("RSA 分块结构", RsaGoldenTests.BlockStructure);
        Run("反转按 UTF-16 code unit", RsaGoldenTests.ReverseUnitsMatchesJs);
        Run("双重 URL 编码", RsaGoldenTests.DoubleUrlEncode);
        Run("版本比较", VersionTests.ComparesNumerically);
        Run("版本比较（预发布后缀）", VersionTests.PrereleaseSuffix);
        Run("PE 版本/产品名读取", VersionTests.PeProductNameNotTruncated);
        Run("配置归一（坏值回落）", ConfigTests.SanitizeFallsBack);
        Run("配置归一（hints）", ConfigTests.SanitizeHints);
        Run("配置归一（边界钳制）", ConfigTests.SanitizeClamps);
        Run("更新镜像（列表/URL）", UpdateMirrorTests.ListAndUrl);
        Run("更新镜像（版本号白名单）", UpdateMirrorTests.VersionValidation);
        Run("配置归一（更新线路）", UpdateMirrorTests.ConfigSanitizesMirror);
        Run("密码明文中 mac 缺省", CryptoExtraTests.LoginPlainDefaultMac);
        Run("登录页判定（学生页/管理台）", HtmlTests.LooksLikeLoginPage);
        Run("input 解析（id 优先、name 回退）", HtmlTests.ParseInputs);
        Run("表单编码（空格/特殊字符）", HtmlTests.FormEncoding);
        Run("门户地址 host:port 解析", HostPortTests.ParsesHostPort);
        Run("配置归一（修复 host:port）", HostPortTests.SanitizeRepairsHostPort);
        Run("工具函数（掩码/时长）", UtilsTests.MaskAndUptime);
        Run("手动下线静默期（落盘/清除）", StateTests.LogoutPauseRoundTrip);
        Run("事件记录（合并/上限）", StateTests.EventLogMergeAndTrim);
        Run("旧版清理安全阀", LegacyCleanupTests.SafetyValve);
        Run("旧版清理路径归属", LegacyCleanupTests.PathUnder);
        Run("守护手动停止标记", DaemonGuardTests.ManualStopMarker);
        Run("自启命令迁移（--autostart）", AutostartTests.MigrationDetection);
        Run("凭据格式（Python 头/旧裸格式）", CredentialStoreTests.PythonHeaderAndLegacyRaw);

        // ---- 覆盖缺口补齐（2026-12-06）：更新 / API / 门户 / pinning / 代理 / 守护握手 ----
        Run("更新资产 URL 白名单", UpdateSecurityTests.AllowedUrls);
        Run("更新包校验（大小/SHA/PE/产品名/版本）", UpdateSecurityTests.DownloadValidation);
        Run("PE 版本读取（非 PE 文件）", UpdateSecurityTests.PeVersionRejectsGarbage);
        Run("发布说明版本号白名单", UpdateSecurityTests.ReleaseNotesVersionGuard);

        Run("API 鉴权（缺 token）", ApiAuthTests.RejectsMissingToken);
        Run("API 鉴权（错 token）", ApiAuthTests.RejectsWrongToken);
        Run("API 鉴权（伪造 Host）", ApiAuthTests.RejectsForeignHost);
        Run("API 鉴权（正确 token 放行）", ApiAuthTests.AllowsAuthorizedRequest);
        Run("API 鉴权（根页 token）", ApiAuthTests.RootPageNeedsToken);
        Run("API 未知路径 404", ApiAuthTests.UnknownPathIs404);

        Run("门户发现（跟随重定向）", PortalDiscoveryTests.FollowsRedirectFirst);
        Run("门户发现（拒绝跨主机重定向）", PortalDiscoveryTests.RejectsCrossHostRedirect);
        Run("门户发现（备用路径）", PortalDiscoveryTests.FallsBackToKnownPaths);
        Run("门户发现（无登录页返回 null）", PortalDiscoveryTests.ReturnsNullWhenNoLoginPage);
        Run("门户发现（已在线不打门户）", PortalDiscoveryTests.SkipsWhenAlreadyOnline);
        Run("凭据门槛（无 query 的登录页）", PortalDiscoveryTests.RejectsLoginPageWithoutQuery);
        Run("凭据门槛（加密页缺公钥）", PortalDiscoveryTests.RejectsEncryptedPageWithoutKeys);
        Run("凭据门槛（完整加密页放行）", PortalDiscoveryTests.AcceptsCompleteEncryptedPage);
        Run("pinning（指纹变化拒绝）", PortalDiscoveryTests.PinningRejectsChangedFingerprint);
        Run("pinning（突然明文拒绝）", PortalDiscoveryTests.PinningRejectsSuddenPlaintext);
        Run("pinning（可关闭）", PortalDiscoveryTests.PinningCanBeDisabled);
        Run("pinning（首次成功落指纹）", PortalDiscoveryTests.PinningAnchorsOnFirstSuccess);
        Run("pinning（不改写已有锚点）", PortalDiscoveryTests.PinningKeepsExistingAnchor);

        Run("代理守卫（决策矩阵）", ProxyGuardTests.DecisionMatrix);
        Run("代理守卫（PAC/ProxyServer 解析）", ProxyGuardTests.EndpointParsing);

        Run("守护 VER 回执（版本+路径）", DaemonProtocolTests.VerReplyParsesVersionAndPath);
        Run("守护 VER 回执（无路径）", DaemonProtocolTests.VerReplyWithoutPath);
        Run("守护 VER 回执（旧版无回执）", DaemonProtocolTests.VerReplyEmptyMeansLegacy);
        Run("守护 VER 回执（乱回执）", DaemonProtocolTests.VerReplyGarbage);
        Run("守护 VER 回执（截断详情）", DaemonProtocolTests.VerReplyTruncatesDetail);

        Run("守护强杀（本程序路径才杀）", DaemonKillTests.OwnPathIsKilled);
        Run("守护强杀（无关进程不杀）", DaemonKillTests.ForeignPathIsIgnored);
        Run("守护强杀（读不到路径不杀）", DaemonKillTests.UnknownPathIsIgnored);
        Run("守护强杀（非法 pid 不动）", DaemonKillTests.InvalidPidDoesNothing);
        Run("守护强杀（查询异常降级）", DaemonKillTests.PathLookupThrowsIsSafe);
        Run("守护强杀（失败如实回报）", DaemonKillTests.KillFailureIsReported);
        Run("守护强杀（真进程归属）", DaemonKillTests.RealProcessOwnership);
        Run("守护 pid 文件解析（旧两行）", DaemonKillTests.PidFileParsing);

        Run("退避（首轮不为 0）", BackoffTests.FirstProbeWaitIsPositive);
        Run("退避（线性放大）", BackoffTests.ProbeWaitGrows);
        Run("退避（10 轮封顶/不超过 max）", BackoffTests.ProbeWaitIsCapped);
        Run("退避（负数输入）", BackoffTests.ProbeWaitHandlesNegativeStreak);
        Run("退避（登录重试间隔）", BackoffTests.LoginWaitSemantics);
        Run("退避等待（睡满并按 recheck 切片）", BackoffTests.WaitCompletes);
        Run("退避等待（STOP 立即中断）", BackoffTests.WaitStops);
        Run("退避等待（CHECK 立即中断）", BackoffTests.WaitChecks);
        Run("退避等待（探测提前结束）", BackoffTests.WaitEndsEarlyOnProbe);
        Run("退避等待（recheck=0 不空转）", BackoffTests.WaitWithZeroRecheckDoesNotSpin);

        Run("守护循环（离线退避→恢复清零→探测无结论→STOP）", DaemonLoopTests.RecoversFromOfflineBackoff);
        Run("守护循环（残留会话主动下线重试）", DaemonLoopTests.StaleSessionRecovery);
        Run("守护循环（热加载配置与续约退出补写）", DaemonLoopTests.ReloadAndFlush);

        Run("通知开关（默认全开）", NotifySettingsTests.DefaultsAllowAll);
        Run("通知开关（认证成功拆两类）", NotifySettingsTests.AuthOkParentAndChildren);
        Run("通知开关（总开关静音，测试仍可用）", NotifySettingsTests.MasterSwitchSilencesAllButTest);
        Run("通知开关（单主题独立）", NotifySettingsTests.TopicSwitchIsIndependent);
        Run("通知开关（配置归一）", NotifySettingsTests.SanitizeNormalizesNotify);
        Run("通知开关（补全缺失段）", NotifySettingsTests.SanitizeAddsMissingSection);
        Run("通知开关（API 持久化）", NotifySettingsTests.ApiPersistsNotifySettings);

        Run("服务页接口（未安装态）", ServiceUiTests.ServiceStatusIsNotInstalled);
        Run("服务页接口（组件缺失如实失败）", ServiceUiTests.ServiceActionsFailHonestly);
        Run("服务页接口（status 暴露 stats）", ServiceUiTests.StatusExposesStats);
        Run("状态探测（慢门户不阻塞状态接口）", ServiceUiTests.SlowProbeDoesNotBlockStatus);
        Run("日志（用户与服务分别读取）", ServiceUiTests.LogScopesAreSeparated);

        Run("服务态（VER 回执带 mode）", ServiceModeTests.VerReplyCarriesMode);
        Run("服务态（老回执兼容）", ServiceModeTests.OldVerReplyStillWorks);
        Run("服务态（凭据降级存储）", ServiceModeTests.CredentialDpapiRoundtrip);
        Run("服务态（未安装时查询安全）", ServiceModeTests.ServiceQueryIsSafeWhenAbsent);
        Run("开发人员设置（配置归一）", ServiceModeTests.DevSettingsSanitized);

        Run("控制通道（认证归属窗口）", ControlChannelTests.SkipWindowLogic);
        Run("控制通道（归属落盘）", ControlChannelTests.AuthOwnerPersisted);
        Run("控制通道（SNAP 快照）", ControlChannelTests.SnapshotIsSingleLine);
        Run("控制通道（CONFIG 指令）", ControlChannelTests.ConfigCommandApplies);
        Run("服务配置（写到指定路径）", ControlChannelTests.SaveAtWritesGivenPath);
        Run("设置（写入失败拒绝继续，账号凭据成对更新）", RegressionTests.SaveFailures);
        Run("设置（并发通知修改按键合并）", RegressionTests.NotifyMerge);
        Run("设置（切换失败回滚，损坏配置不覆盖）", RegressionTests.PairRollback);
        Run("服务（明确停止与查询失败）", RegressionTests.ServiceTransitions);
        Run("服务（双目录配置和凭据同步）", RegressionTests.ServicePair);
        Run("服务（下线与恢复必须确认）", RegressionTests.PauseConfirmation);
        Run("服务（成功通知去重与静音）", RegressionTests.ServiceNotice);
        Run("服务（卸载前置条件）", RegressionTests.UninstallGate);
        Run("更新（任务结果保真）", RegressionTests.UpdateOutcomes);

        Console.WriteLine();
        Console.WriteLine(Failures.Count == 0
            ? $"===== 全部通过（{_passed} 项）====="
            : $"===== 失败 {Failures.Count} 项 / 通过 {_passed} 项 =====");
        Environment.ExitCode = Failures.Count == 0 ? 0 : 1;
    }
}
