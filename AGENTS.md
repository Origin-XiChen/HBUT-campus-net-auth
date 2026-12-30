# AGENTS.md — 接管本项目的 AI 必读（最高优先级）

> **地位**：本文件是本仓库的**最高优先级**工程指令。任何 AI（新会话、继任模型、协作者）
> 在修改本仓库前**必须完整读完本文件与 [README.md](README.md)**，并按下文流程执行。
> 与其它文档冲突时以本文件为准；**用户的当面指令高于本文件**。
>
> 本文件对外公开，**不要在这里写个人路径、账号、学号、MAC、凭据或本机内部笔记**。

---

## 0. 接手第一步（30 秒，必做）

不要相信任何文档或记忆里的"已推送 / 未发布 / 待合并"结论，**先核实真实状态**：

```bash
git status -sb                 # 工作区是否干净、与远端是否一致
git log --oneline -8           # 最近提交
gh release list                # 最新 Release（gh 可能不在 PATH，见 §4）
dotnet run --project csharp/tests/CampusNetAuth.Tests   # C# 自检（当前 109 项，应全绿）
node tools/check-ui.mjs && node tools/privacy-guard.mjs # 前端 + 隐私门禁
node --test tools/ui-behavior.test.mjs tools/privacy-guard.test.mjs
```

任何一项不符合预期（有未提交改动、单测红、版本对不上），先查清原因再动手。

---

## 1. 这是什么

锐捷 **ePortal / SAM+** 校园网（iHBUT）无感认证工具。用户装一个 exe，程序自动检测
"是否在校园网 + 是否已认证"，未认证时自动提交账号密码完成认证；开机自启、断线自愈。

> **自 V1.0.0 起**：产品主体为 `csharp/`（C# 自包含 + Velopack 安装器 + 自绘安装引导器）。
> **2026-12-06 起仓库只有一条实现主线**：Python 0.6.4 已归档到 `archive/python-0.6.4` 标签
> 并从 `main` 移除，仓库内不再有 Python 代码、构建脚本或测试。C# 的构建、验收、迁移与
> 发布说明见 `csharp/README.md`。

- **交付形态（V1.0.x）**：安装版为主（Velopack + 自绘安装引导器）；自 V1.0.3 起 Release
  只发布安装版，绿色单文件仅保留开发/应急构建。安装版数据在 `%APPDATA%\CampusNetAuth`。
- **历史形态（0.6.x，已归档）**：单文件 `CampusNetAuth.exe`（PyInstaller），绿色部署，
  配置/凭据/状态都在 exe 同目录。需要查旧行为时从归档标签取，不要试图在 `main` 上复活。
- **仅 Windows**（DPAPI、winreg、Win32 API / WinForms + WebView2）。

## 2. 架构与边界

| 位置 | 行数 | 职责 | 改它要注意 |
|---|---:|---|---|
| `Core/PortalClient.cs` | ~680 | 门户发现 / 登录 / 在线判定 / 登出 / 公钥 pinning | 核心。改判定或加密前先看 §3 红线与黄金向量 |
| `Core/Crypto.cs` | — | RSA 逐字节契约（反转 + 无填充 + 16-bit 小端分块） | 7 组黄金向量必须继续逐字节一致 |
| `Core/Daemon.cs` | ~790 | 守护循环、退避、`47667` 上的 `STOP/CHECK/VER` | 等待用事件/等待句柄，不要引入长 sleep |
| `Core/State.cs` / `StateHelpers.cs` | — | state 合并写、原子写、跨进程锁、fail-open | 禁止整体覆盖写（会冲掉守护记录的 events） |
| `Core/{Config,Credentials,Autostart,ProxyGuard,LegacyCleanup}.cs` | — | 配置归一、DPAPI 凭据、自启、代理守卫、旧版目录清理 | 兼容契约见下；改格式要先补 C# 测试 |
| `App/Program.cs` / `Cli.cs` | ~150 / ~530 | 入口与 CLI 子命令 | 新增命令要同步 README 命令表 |
| `App/MainForm.cs` / `ApiServer.cs` | ~476 / ~774 | WebView2 无边框窗口 / 本地 HTTP API（token + 回环 Host 鉴权） | **唯一界面路径**，没有兜底 UI |
| `ui/index.html` | ~2070 | 内嵌前端（编译进 App 资源） | 改完必跑 `node tools/check-ui.mjs` |
| `Setup/` | — | 自绘安装引导器 + Velopack 安装钩子 | 视觉规范见 `csharp/README.md` |
| `tests/CampusNetAuth.Tests/` | ~645 | 零依赖离线自检（自建 mini 框架，不走 vstest） | 见 §5 测试约定 |
| `tools/IconRenderer/` | — | 图标渲染 + 资产导出（ICO/PNG/splash），纯 .NET | 不再有 Pillow/Python 依赖 |

运行时要点：

- **守护不是独立程序**：同一 exe 的 `daemon` 子进程；控制通道是 `127.0.0.1:47667` 上的
  `STOP` / `CHECK` / `VER` 指令（与 0.6.x/0.7.x 互通，两种守护不能同时跑）。
- **自启** = HKCU `...\CurrentVersion\Run` 值 `CampusNetAuth` = `"<exe>" daemon --autostart`。
  `--autostart` 是 PR #9 引入的：只有登录自启才做"残留本机代理"清理；
  旧值 `"<exe>" daemon` 由 `Autostart.EnsureCommand()` 在启动时迁移，别只改常量。
- **界面**：WebView2 + 本地 HTTP，`/api/*` 需 `X-CNA-Token` 且 Host 必须回环；
  WebView2 Runtime 缺失时只弹提示（`MainForm.cs:403`），没有第二套界面。
  五个页签：连接与账号 / 开机认证 / 自动化与维护 / 设置 / 状态与日志。
  「开机认证」按 `/api/service/status` 的 `installed`、`supported` 与 SCM 状态展示；已装服务必须始终可管理。
- **数据**：安装版 `%APPDATA%\CampusNetAuth`；开发/绿色版在 exe 同目录；`CNA_DATA_DIR` 可覆盖。
- **版本单一来源**：`App.csproj` 与 `Setup.csproj` 的 `<Version>`（两处必须一致）。
- **必须保留的兼容契约**：`DPAPI\x01` 与旧裸 DPAPI 凭据、state 合并写/原子写/fail-open、
  旧 Run 键与 VBS 自启迁移、旧绿色目录移入回收站、ePortal 协议与 RSA 逐字节契约。
- **服务态**：`CampusNetAuth.exe service run|status|install|sync|uninstall|restart|start|stop`；
  数据目录 `C:\ProgramData\CampusNetAuth`（`CNA_SERVICE=1` 决定），凭据只用机器 DPAPI + 独立文件 ACL（`svc-cred.bin`）。
  `service sync` 需安装账号明确提权，停止服务后同步、重新启动并核对配置修订；禁止通过回环 `CONFIG` 写服务配置。
  服务静默/恢复使用 SCM 的两个固定操作，通过匹配模式与 PID 的 `SNAP` 确认。不能将 `STOP_PENDING` 视为已停止。
  `VER` 回执新增 `mode=user|service`；用户态守护检测到服务在跑会直接退出。
  **开放条件**：开发版（版本含 `-`）直接允许；正式版需用户在「设置 → 开发人员设置」里
  打开「实验性：开机认证」（`experimental_service`）。安装走 `runas` 拉起**同一个 exe** 的
  `service install`，不再单独发提权助手 exe（未签名小 exe 提权会被杀软判后门）。
  实机验证用 `csharp/tests/e2e_service.ps1`（管理员，装→验→卸，`-KeepService` 可保留服务做锁屏测试）。

## 3. 安全红线（不可违反）

1. **凭据只发门户**：只发给 `config.json` 的 `portal_host`（校园内网 IP），请求必须同主机同端口。
2. **绝不明文存/打印密码**：DPAPI 加密存 `cred.bin`；日志、异常、UI 均不得出现明文密码。
3. **公钥 pinning（TOFU）语义不得削弱**：首次成功登录记录指纹；指纹变化、或已 pin 但门户
   突然不加密，都要**拒绝发送凭据**。要改必须先补单测。
4. **不执行来路不明的 exe**：读候选版本用 `pe_version()`（Win32 版本 API 静态读取）。
5. **提交前先看 `git status`**：`config.json`、`cred.bin`、`state.json`、`campusnet.log`、
   `HANDOVER.md`、`_build_local.bat`、构建产物均在 `.gitignore` 里，**绝不提交**。
6. **不把任意 URL 交给浏览器**：Release 链接只允许本仓库 releases 前缀。
7. **不擅自做破坏性验证**：冒烟会临时停掉用户真实守护（结束自动恢复）；「一键体检」会真实
   断网约 75 秒——**必须先征得用户同意**。
8. **公开内容零真实个人信息**：代码、测试、示例、文档、注释、commit message、PR/issue
   评论都不得出现真实学号/账号、姓名、MAC、个人设备/主机名、userIndex、抓包内容或
   token。统一使用合成占位值（如账号 `1234567890`、MAC `aa-bb-cc-dd-ee-01` /
   `AABBCCDDEE01`）；MAC 必须是合法 12 位十六进制，**不得**保留真实前/后缀或用 `xx`
   冒充。
   **例外（2026-12-06 明确）**：校园网**基础设施地址**允许公开——门户 `portal_host`
   （`172.16.54.18`）与登录页兜底的 `nasip`（`10.253.0.17`）。它们既是产品默认值
   （见 `Config.cs`），也是用户必须填对的参数，属于全校共知的设备地址，不是个人可识别
   信息。除此之外的内网 IP（本机、个人设备、其他主机、DHCP 分配地址）仍按上述禁止。
9. **脱敏不能弄坏测试**：修改 `RSA_GOLDEN` 或 README 对拍明文后，必须用同一自检密钥
   重算期望密文，保证黄金向量仍可验证；不得留下失效向量或只改一半。
10. **提交身份用 GitHub noreply**：不要把真实邮箱写进 `user.email`、提交说明或公开评论。
12. **服务态的安全边界（V1.3.0 起）**：
    - 47667 端口同机任意进程可连 → **服务态拒绝 `CONFIG`**（否则别人能改 `portal_host`，
      把校园网密码发到他指定的主机）；`SNAP` 里的账号必须脱敏。
    - 服务凭据用**机器级 DPAPI + 文件 ACL**；那个文件必须单独 `icacls` 收紧到
      SYSTEM/Administrators（目录对 Users 可读）。**禁止再用 LSA 私有数据 API**：
      `LsaStorePrivateData` 与 mimikatz 同类，会直接触发杀软判毒（实测火绒）。
    - 服务已存在时 `service install` 必须**直接拒绝**——回滚逻辑会删服务与凭据。
    - 卸载应用前必须先 `service uninstall`；Velopack 卸载回调只做尽力清理，
      没管理员权限时只记日志（服务残留会带着机器级密码）。
11. **本地证据不外发**：`probe/` 抓包、`config.json`、`state.json`、`.workbuddy/`、
    日志、截图均可能含真实信息，只限本机排障，绝不提交、上传或贴到公开评论。

## 4. 环境与工具链陷阱（都踩过）

- **仓库目录里的 exe 可能无法直接运行**：在受限沙箱（WorkBuddy 等）中，工作区内构建的
  自包含 exe 会被拦截 `%TEMP%` 解包，弹 `Could not create temporary directory!`。验证时把
  exe **复制到工作区外**运行，或把 `TEMP/TMP`、`DOTNET_BUNDLE_EXTRACT_BASE_DIR`、
  `CNA_DATA_DIR` 指向工作区内目录。
- **日志是 UTF-8**：不要用 `type` / `Get-Content` 读（会按 GBK 解成乱码），用
  `CampusNetAuth.exe log`。
- **dotnet 不在 PATH**：SDK 装在 `%USERPROFILE%\.dotnet`，先
  `export PATH="$HOME/.dotnet:$PATH"; export DOTNET_ROOT="$(cygpath -w "$HOME/.dotnet")"`。
- **门禁只依赖 Node（≥18，CI 用 22）**：`node tools/check-ui.mjs`、`node tools/privacy-guard.mjs`、
  `node --test tools/privacy-guard.test.mjs`。Node 缺失时门禁必须判失败，不能静默跳过。
- **`gh` 可能不在 PATH**：先 `command -v gh`；找不到时检查常见安装位置（如
  `~/.workbuddy/binaries/gh/bin/gh.exe`），**不要**因此改用裸 API + token。
- **沙箱会吞 `.git/refs` 写入**：`checkout -b` / `tag` / `commit` 在受限沙箱里可能不落盘，
  这类操作要用 `dangerouslyDisableSandbox`，做完立刻 `git rev-parse HEAD` 复核。

## 5. 改动与验收清单（每次提交前）

| 改了什么 | 必须执行 |
|---|---|
| 任意 C# 代码 | `dotnet build csharp/CampusNetAuth.slnx` + `dotnet run --project csharp/tests/CampusNetAuth.Tests`（全绿） |
| `csharp/ui/index.html` | `node tools/check-ui.mjs`（JS 语法 / 标签配对 / id 唯一性与引用）及 `node --test tools/ui-behavior.test.mjs`（页面行为） |
| 测试 / 示例 / 文档 / 注释 / 配置 | `node tools/privacy-guard.mjs`（无真实个人信息；MAC 用合法合成占位值） |
| 协议 / 登录 / 发现 / 判定 | 新增或更新 C# 自检；必要时真机**只读**探测（绝不发凭据）；RSA 黄金向量不得失效 |
| C# 打包 / 版本 / 升级 | `csharp/build_installer.ps1` + C# 自检 + 校验 `releases.win.json` 与 nupkg 的 size/SHA1/SHA256 |
| 图标 / 资产 | `csharp/build_icon.ps1`（纯 .NET，渲染 + ICO/PNG/splash 导出） |
| 任意提交前 | `git diff --cached` 逐行自查；跑隐私守卫；确认未暂存 `probe/`、`config.json`、`state.json`、`.workbuddy/` |

测试约定：

- **离线**：不联网、不碰真实注册表、不写真实 `state.json`；需要环境的地方注入依赖。
- 用例写在 `tests/CampusNetAuth.Tests/Tests.cs`（自建 mini 框架，`Run("名称", ...)` 注册），
  按主题分区而不是全堆在一起。
- 涉及时间/网络/进程的用例，注入依赖或缩短超时，不要长 sleep。
- **隐私守卫**：`tools/privacy-guard.mjs` 扫描全部 tracked 文本，拒绝真实账号/MAC、本机用户
  路径、邮箱、token/私钥；新增示例数据必须用合成值并同步脚本里的 allowlist。失败信息只报
  文件与类别、不回显原值，避免 CI 日志二次泄露。守卫自身有测试：`node --test tools/privacy-guard.test.mjs`。
- **覆盖现状（C# 自检 109 项）**：门禁类已补齐——更新资产 URL 白名单与大小/SHA256/PE
  版本/产品名校验、本地 API 的 token + 回环 Host 鉴权、门户发现（重定向优先 / 跨主机拒绝 /
  备用路径 / 无登录页返回 null）、凭据提交门槛、公钥 pinning 四个分支、代理守卫决策矩阵、
  守护 `VER` 回执解析、**按 pid 强杀的归属校验**（含真子进程验证）、退避公式与可打断等待，
  以及**守护主循环端到端**两条：离线退避→恢复清零→探测无结论→STOP；残留会话主动下线重试。
- **仍存在的缺口**：登录失败重试的完整序列（`retry×streak` 的节奏）——该分支会触发真实系统
  通知，测试里跑会弹气球，需要先有"通知抑制"钩子才适合进自检。
- **守护级用例怎么隔离**：`AppInfo.SingletonPort` 不是常量，测试可用
  `AppInfo.SingletonPort = <随机端口>`（生产侧对应环境变量 `CNA_SINGLETON_PORT`）；
  配置里必须 `proxy_guard=off`（否则会动真实系统代理）；`detect_targets` 支持可选 `port`
  字段（默认 80），用它把探测目标指到假门户，就能分别复现"在线/未认证/探测无结论"。
- **安装/卸载 E2E 已覆盖**：`csharp/tests/e2e_install.ps1`（发版前手动跑）。它用独立
  `packId=CampusNetAuthE2E` 打一个一次性安装包，装到 `%TEMP%` → 断言注册项/快捷方式/
  无自启 → 静默卸载 → 断言清理干净，**真实安装全程不被触碰**。不要图省事直接对正式包跑
  install/uninstall：同一 AppId 会改写真实安装的注册项与快捷方式。
- **离线夹具**：`tests/CampusNetAuth.Tests/FakePortal.cs`（127.0.0.1 假门户，按路径返回预设
  响应）。加门户/登录相关用例时优先用它，不要打真实网络。

代码风格：注释写"为什么"（中文），不写复述代码的废话；不引入新依赖；不加没要求的抽象。

隐私自查（提交前）：

```bash
git diff --cached                      # 逐行看新增内容，人工确认无真实身份/设备信息
git grep -nE "([0-9A-Fa-f]{2}[-:]){5}[0-9A-Fa-f]{2}" -- .   # MAC 必须全是合成值
git grep -nE "[A-Za-z]:[\\/]Users[\\/]|/home/[^/ ]+" -- .    # 本机用户路径
git grep -nE "\b[0-9]{10}\b" -- .      # 人工确认全是占位值/时间戳/测试固定值
```

## 6. 发布 Release 流程

> **分发策略**：自 V1.0.3 起 Release **只发布安装版**；`CampusNetAuth.exe` 绿色单文件仅保留
> 开发/应急构建，不再上传。绿色/便携用户检查更新时只提示前往发布页改用安装包；
> V1.0.2 是最后一个附带绿色包的版本。

1. 写发布说明 `docs/releases/V<版本>.md`；改版本唯一来源：
   `csharp/src/CampusNetAuth.App/CampusNetAuth.App.csproj` 与
   `csharp/src/CampusNetAuth.Setup/CampusNetAuth.Setup.csproj` 的 `<Version>`（两处保持一致）。
2. 构建安装版（默认自动生成增量包）：
   ```powershell
   powershell -ExecutionPolicy Bypass -File csharp/build_installer.ps1 -Version <版本>
   ```
   脚本先用 `vpk download github` 把上一版完整包拉到输出目录，`vpk pack` 据此生成
   `CampusNetAuth-<版本>-delta.nupkg`；同版本重建或离线构建加 `-NoDelta`（只出完整包）。
   网络很慢时可加 `-Baseline <上一版 full.nupkg 路径>` 跳过下载（可用已安装应用目录
   `packages` 里的缓存包，先用 `releases.win.json` 里的哈希确认内容一致）。
   同版本资产修订用 `-NoDelta` 重建时没有 delta，上传命令要去掉 delta 文件并加 `--clobber` 替换旧资产。
   公开仓库匿名即可拉取，频繁构建可设 `GH_TOKEN` / `GITHUB_TOKEN` 避免 API 限流。
   产物在 `csharp/dist/releases/`：`CampusNetAuth-Installer.exe`（自绘引导器）、
   `CampusNetAuth-win-Setup.exe`、`CampusNetAuth-<版本>-full.nupkg`、
   `CampusNetAuth-<版本>-delta.nupkg`、`releases.win.json`、`assets.win.json`、`RELEASES`。
   脚本会把 `releases.win.json` / `RELEASES` 裁剪为本版本条目（与 `vpk upload github` 一致）。
   **不要**把绿色 exe / Portable zip 放进 Release。每个 Release 只允许 **1 个 full + 1 个 delta**，
   否则 Velopack 的 GitHub delta 回溯会混乱。
3. 校验：PE 版本与 `--version` 为新版本；C# 自检、前端静态校验与隐私守卫通过；
   核对 `releases.win.json` 里 Full/Delta 资产的 size/SHA1/SHA256 与文件一致；用已安装旧版
   执行一次「检查更新」确认能看到新版本（不替用户点安装；有 delta 时下载量应明显小于完整包）。
4. 提交（中文 Conventional Commits，标题带版本号，正文写清"为什么 + 做了什么 + 怎么验证"）
   → `git push origin main`。
5. 打标签：`git tag -a V<版本> -m "..."` → `git push origin V<版本>`。
6. 发布（草稿 → 上传 → 发布，避免大资产中断留下半成品）：
   ```bash
   gh release create V<版本> --repo Origin-XiChen/HBUT-campus-net-auth \
     --title "CampusNetAuth V<版本>" --notes-file docs/releases/V<版本>.md --draft --verify-tag
   gh release upload V<版本> --repo Origin-XiChen/HBUT-campus-net-auth \
     CampusNetAuth-Installer.exe CampusNetAuth-win-Setup.exe \
     CampusNetAuth-<版本>-full.nupkg CampusNetAuth-<版本>-delta.nupkg \
     releases.win.json assets.win.json RELEASES
   gh release edit V<版本> --repo Origin-XiChen/HBUT-campus-net-auth --draft=false
   ```
   说明文档写：背景 / 修复或新增 / 分发与升级方式 / 验证 / 变更对比链接。
7. 发布后：更新 §9 版本进度表；绿色/旧版用户只提示使用安装包；把 Release 链接补到
   相关 PR / issue 评论（见 §7），不要跨 issue 刷屏。
8. tag 命名沿用 `V1.0.3`（大写 V，三段版本号）；Release 标题 `CampusNetAuth V1.0.3`。

## 7. 对外沟通规范（GitHub）

- **合并 PR / 回复 issue**：正文第一行必须是
  `【DeepSeek经过审核后发布以下内容】`，以 DeepSeek 的口径写（本项目 README 已公开
  "代码由 AI 编写、参与 AI 含 DeepSeek"）。
- 合并 PR 的提交标题：`Merge PR #N: <PR 标题>`；正文写清冲突解决与验证结果。
  PR 与 main 冲突（常见于版本号/测试数据）时：**本地解冲突后推送**，GitHub 会自动标记 MERGED。
- **审查 PR 的标准动作**：读完整 diff → 在 PR 分支跑 C# 自检 / `node tools/check-ui.mjs` /
  `node tools/privacy-guard.mjs` → 关键路径真机只读验证 → 写结论（区分"必须修"与"小瑕疵"）→
  合并后补一个跟进提交修掉发现的问题。
- 发布 Release 后把链接补进相关 PR/issue；不要跨 issue 刷屏。
- 评论里不贴日志中的凭据、账号、MAC、个人路径。

## 8. 常见任务速查

```bash
# 配置 / 登录 / 状态 / 日志
CampusNetAuth.exe setup | login | logout | status | log
CampusNetAuth.exe once          # 单次检测（尊重"手动下线"静默期）
CampusNetAuth.exe daemon        # 前台跑守护（通常由自启/界面拉起）

# 维护
CampusNetAuth.exe upgrade --check     # 守护版本 + 本地升级候选 + 上次远端检查结论
CampusNetAuth.exe upgrade             # 就地升级（停守护→换文件→重启守护）
CampusNetAuth.exe update [--force] [--open]   # 查 GitHub 最新 Release（只检查）
CampusNetAuth.exe test                # 自检（离线协议自测）
```

卸载走界面「程序维护 → 彻底卸载」或 Windows「设置 → 应用」；安装版的卸载由 Velopack
（`Update.exe --uninstall`）接管，旧版的 `uninstaller` 命令与独立卸载 exe 已退役。

关键配置项（`config.json`，全部有默认值）：`portal_host/portal_port`、`username`、
`service`（default/DX/LT/YD/auto）、`detect_targets`、`login_page_hints`（网关不劫持时的
登录页兜底参数）、`pin_pubkey`、`logout_pause`（手动下线静默期，默认 600s，0=关闭）。

## 9. 版本进度（按版本汇报最新进度）

> **规则**：每发一次 Release 必须在表里补一行；未发布的 main 改动写在"当前开发线"。
> 版本号以 C# `csharp/src/CampusNetAuth.App/CampusNetAuth.App.csproj` 的 `<Version>` 为准
> （`Setup.csproj` 必须同步），本表只做摘要。

**当前开发线**：`main`（C# 主线），`AppInfo.Version = 1.3.4`；已发布 **V1.3.4**（最新）。
历史版本 V0.6.x（Python，已归档到 `archive/python-0.6.4`）、V0.7.0 绿色过渡版、V1.0.0 正式版、V1.0.1 补丁版、
V1.0.2 界面版（最后一个绿色包）、V1.0.3 交互版（首个仅安装版）、
V1.0.4 增量更新版（应用内更新优先下载 delta）、V1.0.5 更新体验版（线路测速选择）。
**V1.0.3 起 Release 只发布安装版**（绿色包不再上传）。
具体提交以 `git log` / `git status -sb` 为准——本节不钉死提交号，避免文档一提交就过期。

| 版本 | 日期 | 状态 | 要点 |
|---|---|---|---|
| V0.1 | 2026-09-01 | 已发布 | 首个公开版本：ePortal 认证、守护自动重连、单 exe 交付；MIT → GPL-3.0、SECURITY.md |
| V0.2 | 2026-09-05 | 已发布 | P0/P1 安全健壮性（本地 API 鉴权、单响应、pinning、原子写）+ 单测与 CI；P2 清理与版本体系；state 并发锁 |
| V0.3 | 2026-09-06 | 已发布 | 根治退出时 "Failed to remove temporary directory"（`_MEIPASS2` 继承） |
| V0.4 | 2026-09-11 | 已发布 | 门户残留会话自愈；系统通知与通知自检（三条通道） |
| V0.5 | 2026-09-11 | 已发布 | 守护版本握手 + 陈旧守护自动重启 + 一键就地升级 |
| V0.5.1 | 2026-09-25 | 已发布 | 自启 Run 键 `//B` 静默化 + 目录搬走后自启自愈（当时的 VBS 方案） |
| V0.5.2 | 2026-10-15 | 已发布 | 内置彻底卸载器（开主程序自动释放）+ 守护停机/进程归属硬化；CI 中文输出 UTF-8；`.bat` 纯 ASCII |
| V0.5.3 | 2026-10-19 | 已发布 | 公网探测无结论时的认证阻塞与退避修复（PR #3）+ 登录页发现优先重定向（PR #2）+ 状态文案不再误报 |
| V0.5.4 | 2026-10-22 | 已发布 | 网关不劫持时的登录页兜底发现（PR #5）+ 排除管理台页面 + 加密参数对齐 + `upgrade` GBK 修复 |
| V0.6.0 | 2026-10-24 | 已发布 | 自启/守护/界面合并为同一 exe（不再释放 VBS 组件）+ GitHub Release 只检查更新 |
| V0.6.1 | 2026-10-27 | 已发布 | 检查更新补强（结果落盘 / 在线自动补查 / 界面与 CLI 透出）+ PR #6 八项运行时修复（下线静默期、验证码拦截、累计计数落盘、按网卡取 MAC 等）+ 审查跟进 |
| V0.6.2 | 2026-10-28 | 已发布 | 检查更新支持一键「下载并升级」：下载 Release 资产并校验大小 + SHA256（GitHub digest）+ PE 版本/ProductName 后就地升级；仅限本仓库 release 资产，仍不静默替换 |
| V0.6.3 | 2026-11-01 | 已发布 | 系统代理守卫（PR #7）：开机/认证前处理"梯子残留"；校园网内一律关，校外只关死代理（本地端口无人监听）；备份可恢复、失败静默降级；新增 `proxy` CLI 与界面卡片 |
| V0.6.4 | 2026-11-03 | 已发布 | 隐私与测试数据加固（无运行时行为变更）：公开内容去标识化、新增 tracked 文件隐私守卫（13 项）、`.gitignore` 补强；测试与文档统一合成占位值 |
| V0.7.0 | 2026-11-27 | 已发布（过渡版） | 全量 C# 重写绿色过渡版：自包含单文件（同一 exe 界面/守护/CLI）；数据/DPAPI 凭据/自启/47667 协议兼容 0.6.x，0.6.4 可检查更新并原地升级；原生无边框窗口与系统动画、托盘通知、代码绘制图标 |
| V1.0.0 | 2026-11-27 | 已发布 | C# 正式版：自绘安装引导器 + 安装器（Velopack）/绿色单文件双形态；自动迁移旧数据并清理旧目录；守护自愈、通知、原生窗口；CI 增加 C# 构建与自检 |
| V1.0.0-preview.1 | 2026-11-27 | 预发布 | 首个 Velopack 安装器预览：单用户安装/卸载、`%APPDATA%` 数据目录、旧目录自动导入并移入回收站、预发布更新通道 |
| V1.0.0-preview.2 | 2026-11-27 | 预发布 | 版本号更新，验证应用内更新（preview.1 → preview.2 检查/下载/重启） |
| V1.0.0-preview.3 | 2026-11-27 | 预发布 | 首个自绘安装引导器（安装位置/选项/内嵌安装器）+ 守护自愈、cred.bin 兼容 0.6.4、更新卡片缓存、卸载自启归属 |
| V1.0.1 | 2026-11-28 | 已发布 | 1.0.0 补丁：安装器 UI/提示窗修复、门户地址 host:port、自绘右下角横幅/错误卡、通知统一；验证应用内更新 |
| V1.0.2 | 2026-11-28 | 已发布 | 界面分区重排：连接与账号两栏（账号 / 网络与运营商）、自动化与维护网格化（守护与自启通栏、更新通栏、代理/工具箱并排、卸载通栏、检测参数折叠）；并入 1.0.1 资产后续修订（更新缓存/进度、错误清理、更新公告弹窗、在线后版本检测）；**最后一个附带绿色包的版本** |
| V1.0.3 | 2026-11-28 | 已发布 | **首个仅安装版 Release**：开关等待中间态（黄色轨道/居中滑块）与异步按钮转圈禁用，轮询不覆盖进行中状态；更新公告安全 Markdown 渲染（标题/列表/代码/引用）与独立状态提示；不再上传绿色包 |
| V1.0.4 | 2026-12-04 | 已发布 | **增量更新（delta）**：构建自动以上一版完整包为基线生成差分包，客户端优先下载增量（1.0.3→1.0.4 约 0.16 MB）、失败自动回退完整包；Release 仍含 1 Full + 1 Delta 与安装器，首次安装不受影响；feed 自动裁剪为本版本 |
| V1.0.5 | 2026-12-04 | 已发布 | **更新体验版**：下载线路测速选择（直连/镜像，feed 只读 GitHub、镜像仅下载资产，SHA256/SHA1 校验 + 失败自动回退直连）、抽屉式更新弹窗（固定高度、上滑选择线路）、修复重启更新时的原生安装窗口（silent 应用）；构建支持 `-Baseline` 本地基线跳过慢速下载 |
| V1.0.6 | 2026-12-05 | 已发布 | **体验修缮版**：测速未通过的下载线路也可选（探测可能误判，下载失败自动回退直连）；系统气泡统一 NIIF_NOSOUND、移除发声托盘通道、卸载 `--silent`、更新重启静默——安装/更新/通知全程无提示音；重复启动直接激活已有窗口；安装引导器补图标；横幅回退递归隐患修复；线路选择改为「下载线路」行下方的悬浮下拉面板（阴影浮层、展开不改变弹窗布局，同版本资产修订）；「发现新版本」横幅停留 30 秒、点击直达主界面，横幅与 toast 悬停暂停消失计时（同版本资产修订） |
| V1.0.7 | 2026-12-06 | 已发布 | **稳定性补丁**：停止守护时的强杀改为严格路径归属（读不到路径不再杀，防 pid 复用误杀无关进程）；修掉 `recheck_interval=0` 的空转；探测目标支持可选 `port`；仓库移除 Python 主线并归档到 tag，C# 自检 26 → 76 项（新增更新校验/API 鉴权/门户与 pinning/代理/守护 VER 与 pid/主循环/残留会话） |
| V1.1.0 | 2026-12-07 | 已发布 | **功能版**：新增通知管理（`notify` 段：总开关 + `auth_ok`/`auth_error`/`update`/`maintenance`），可按类别静音横幅与气泡，日志照记，「通知测试」不受限；自检 76 → 82 项 |
| V1.1.1 | 2026-12-07 | 已发布 | **界面修正**：通知卡片改通栏 + 两列（原竖排四行会撑高栅格行、把邻居挤到半空）；修最小窗口 980×660 下说明折行；功能同 1.1.0 |
| V1.2.0 | 2026-12-10 | 已发布 | **界面版**：设置页拆分（通知/代理/开发者/检测参数）、调试侧栏、稳定/开发更新通道；开机认证界面占位（红黑遮罩，未开放）；服务态基础 M1/M2 已落但未开放 |
| V1.3.0 | 2026-12-13 | 已发布 | **开机认证转正**：真正的 SCM 服务宿主；免提权 `service start/stop`（SDDL 授权交互用户）；应用启动自愈、更新前停服务；合并 PR #9 并补 `Autostart.EnsureCommand()` 迁移；通知/日志区分「开机认证（登录前）」与「登录后」 |
| V1.3.1 | 2026-12-14 | 已发布 | 日志/通知区分登录前与登录后 |
| V1.3.2 | 2026-12-14 | 已发布 | 认证成功提示拆 `auth_ok`（父）+ `auth_ok_service` + `auth_ok_user` |
| V1.3.3 | 2026-12-22 | 已发布 | **配置与服务同步版**：轮询保留未知字段并加表单草稿保护；配置写改读改写串行化（跨进程锁 + 失败拒绝覆盖）、账号与凭据成对更新可回滚、保存失败不覆盖旧配置；`service sync` 由安装账号提权同步服务配置/机器凭据并核对修订；手动下线静默由服务确认（自定义 SCM 控制码）；服务认证成功提醒改为打开界面补发本次开机最近一条；更新失败可恢复、任务结果区分 error/no_update/restarting/applied；服务生命周期等待状态与 STOP_PENDING 处理、状态与统计修复；新增离线回归测试（107 项）、UI 行为测试 |
| V1.3.4 | 2026-12-30 | 已发布 | **状态与日志体验版**：状态探测后台化并合并并发请求（`probe_pending`，等待时保留上一状态并标「正在检测…/检测中」，慢门户不再拖慢 `/api/status`）；「状态与日志」页按来源切换查看「用户守护」/「开机服务」日志（`/api/log?scope=user\|service`，其他页面不再轮询日志）；`Daemon.Stale` 复用运行态查询；新增离线回归测试（109 项）与页面行为测试（8 项） |

## 10. 已知残留与下一版候选

- **历史标识不追溯（2026-11-03 决定）**：2026-11-03 之前的公开提交/PR 引用中可能留有
  旧版测试数据里的真实账号与 MAC。已评估改写历史成本高、且无法保证清理第三方副本与
  GitHub 引用缓存，决定不 force-push 追溯；现有 tracked 文件已清理干净，后续按 §3
  红线不再新增。
- **脱 Py 收尾（2026-12-06）**：Python 0.6.4 已归档到 `archive/python-0.6.4` 并从 `main` 删除
  （23 个 `.py`、15,145 行、245 项单测随之退出 CI）。C# 自检已从 26 项补到 76 项，覆盖
  更新校验、API 鉴权、门户发现/pinning、代理决策、守护 VER 与 pid 归属、退避公式，
  另有 `e2e_install.ps1` 覆盖安装/卸载；剩余缺口见 §5。查旧行为：
  `git show archive/python-0.6.4:tests/test_core.py`（标签同时保存了 build/smoke 脚本）。
- **P2 大件未做**：`IconRenderer` 的资产导出尚无视觉回归测试（改 icon.html 后靠肉眼比对
  `splash.png` / `app-256.png`）；`build_green.ps1` 保留为开发应急构建，不随 Release 发布。
- **更新包没有代码签名**：一键下载已校验大小 + GitHub API 的 sha256 + PE 版本/ProductName，
  但没有 Authenticode 签名，也没有独立于 GitHub 的哈希渠道；若在意供应链，可再加签名或
  Release 附 `SHA256SUMS`。
- **自启悬空行为待复核**：0.6.0 起 Run 键直接指向 exe（不再经 `wscript //B`），
  "用户绿色删除整个目录后开机是否弹错"需要一次真机复核。
- **`once` 是任务计划场景**：已改为尊重手动下线静默期；若未来加定时任务要沿用该语义。
- **坑 5.8（`SINGLETON_PORT` 按用户派生）**：已评估**不做**（防不了同用户抢占、迁移成本高），
  保留为已知残余风险。
- **校外手动登录**会多发一次带超时的兜底请求（守护路径不受影响），属可接受行为。
- 检查更新在"当前版本高于线上"时显示"已是最新"，语义可接受。

## 11. 维护本文件

- 改动**规则、流程、红线、陷阱**时，**同一次提交**更新本文件。
- 每次发布 Release：更新 §9 表格与"当前开发线"。
- 本文件与 README 的分工：README 面向用户（功能、配置、FAQ、升级），本文件面向 AI 与维护者
  （流程、验收、红线、版本进度）。两边冲突时以本文件为准，并顺手修掉 README 的过期口径。
