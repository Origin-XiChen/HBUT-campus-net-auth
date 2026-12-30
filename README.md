# 校园网无感认证 · CampusNetAuth

![License](https://img.shields.io/github/license/Origin-XiChen/HBUT-campus-net-auth?maxAge=300)
![Release](https://img.shields.io/github/release/Origin-XiChen/HBUT-campus-net-auth?maxAge=300)
![Stars](https://img.shields.io/github/stars/Origin-XiChen/HBUT-campus-net-auth?maxAge=300)

> **校园网自动认证征召**
>
> 校园网，我们的家园。
> 通畅，联网。
> “你好啊！”
> 网络，我们的生存正道。
> “噢，你好！”
>
> 但网络，也有代价。
>
> *（弹窗跳认证页面）*
> “不，我的便捷认证啊 —— 不 ——！！！”
>
> **【认证入侵】**
>
> 哈哈，觉得眼熟？
> 这样的场景，此时此刻，全校园各处都在上演！
> 下一个，可能就是你。
>
> 除非，你做出生命中最重要的决定。
> 向自己证明，你拥有摆脱手动认证的力量与勇气！
> 加入…… 自动认证程序！
> 成为精英自动认证者！
> 消灭各式各样的网页弹窗！
> 将免手动认证的便利，传遍整个校园！
>
> 成为英雄！
> 成为传奇！
> 成为自动认证使用者！

开机自动登录校园网，断线静默重连，全程无窗口、无弹窗、无感知。
针对本机门户 `http://172.16.54.18/`（**锐捷 ePortal / SAM+**）逆向适配，运行时零第三方依赖。

---

> **V1.3.0 正式版（开机认证转正：真正的 SCM 服务、免提权启停、更新前自动停服务；代理守卫改为只在登录自启时清理残留代理）**
>
> - **新用户**：下载 Release 中的 `CampusNetAuth-Installer.exe`（自绘安装界面，可选安装位置，无需管理员；界面依赖系统 WebView2，Win10/11 通常自带）。
> - **已安装 1.0.x**：打开主界面 →「检查更新」→「下载并升级」；更新弹窗内可先测速并选择下载线路（GitHub 直连或加速镜像），优先使用增量包。
> - **旧绿色/便携版**：V1.0.3 起不再提供绿色包；请用 Installer 转为安装版——首次启动会自动导入配置、凭据与开机自启，并把旧目录移入回收站（可恢复）。
>
> 安装版数据在 `%APPDATA%\CampusNetAuth`，卸载默认保留。
> 1.0.0 起为 C# 实现（`csharp/`），构建、自检与打包说明见 [csharp/README.md](csharp/README.md)。

> **声明**：本仓库代码全部由 AI 编写，阅读源码时请谨慎（你可能会感到红温）。
> 参与 AI：**DeepSeek V4.1 Flash**（主要代码）

---

> **维护者 / 接管的 AI 请注意**：动手之前先读 **[AGENTS.md](AGENTS.md)**——最高优先级的项目规则、
> 安全红线、验收清单、发布流程与**按版本汇报的进度表**。本 README 面向使用者；两者冲突时以
> `AGENTS.md` 为准。

---

## 安装版快速指南（V1.0.x）

### 下载与安装

1. 打开 [Releases](https://github.com/Origin-XiChen/HBUT-campus-net-auth/releases/latest)，下载 `CampusNetAuth-Installer.exe`；
2. 双击运行：可自选安装位置，安装完成后可直接启动；安装与运行均**不需要管理员权限**（单用户安装）；
3. 自动化部署可加无界面参数：`--silent --dir <路径> --no-launch`。

默认安装位置为 `%LOCALAPPDATA%\CampusNetAuth`（Velopack 布局，升级时整体替换 `current` 目录）。
主界面依赖系统 WebView2（Windows 11 与多数 Windows 10 已内置）；自绘安装引导器本身不依赖 WebView2。

### 首次使用

1. 打开 `CampusNetAuth`（桌面 / 开始菜单快捷方式）；
2. 在「连接与账号」填账号密码 →「保存并连接」；
3. 到「自动化」打开「开机自启」。

程序只在门户 `172.16.54.18` 可达（iHBUT 校园网内）时动作，校外静默待命。
想验证完整链路，可在工具箱跑一次「一键体检」（会真实断网约 1 分钟，结果写入日志）。

### 数据目录

安装版的数据在 `%APPDATA%\CampusNetAuth`：`config.json` / `cred.bin` / `state.json` /
`campusnet.log`（`daemon.pid` 运行时生成）。密码仍由 Windows DPAPI 加密后存 `cred.bin`，
只有当前 Windows 用户能解密。

首次启动安装版时，若检测到旧绿色版目录，会自动导入配置、凭据与开机自启，并把旧目录移入
回收站（可恢复）；想保留旧目录做备份，请先在安装前把它移走或改名。

### 更新

- 界面「自动化 → 程序维护 → 版本更新」→「检查更新」；发现新版本后点「下载并升级」，
  程序会下载 Release 中的 Velopack 更新资产并完成替换，按提示重启即可；
- 更新弹窗内可先测速并选择下载线路（GitHub 直连或第三方加速镜像，优先增量包）；
  镜像只加速下载，完整性仍按 GitHub 清单的 SHA256 校验，失败自动回退直连；
- 命令行 `CampusNetAuth.exe update` 只检查、不安装（`--force` 跳过缓存，`--open` 打开发布页）；
- `upgrade` 是旧绿色版「把新 exe 放进程序目录后就地升级」的入口，安装版不使用（会提示改用安装器 / 界面更新）。

### 开机认证与配置

以下同步与静默确认行为自 V1.3.3 起提供。普通保存只更新当前 Windows 用户，用户守护会在下一轮自动重读；更换账号或门户需要重新输入密码。
已安装开机认证服务时，在「开机认证 → 同步配置」确认并通过管理员授权，才会替换服务独立保存的配置和机器级加密凭据并重启服务。单独重启不复制用户配置。

服务运行时，手动下线以服务确认的 `logout_pause` 为准，立即连接会请求同一服务解除静默。服务认证成功提醒由用户界面在联网时补发本次开机最近一条，受通知设置控制；仅解锁桌面不会自动打开界面。

「状态与日志」页分别查看「用户守护」和「开机服务」的日志。状态探测在后台进行，等待网络响应时界面继续显示上一状态并标注检测中。

### 卸载

**已启用开机认证时，先在「开机认证」中卸载系统服务并确认机器级凭据已清理。**
再使用界面「自动化 → 程序维护 → 彻底卸载」，或 Windows「设置 → 应用 → 已安装的应用 → CampusNetAuth → 卸载」。
卸载会停止守护、移除开机自启并删除程序文件，但**保留 `%APPDATA%\CampusNetAuth` 数据目录**
（重装免配置）；需要一并清理时手动删除该目录。

### 命令行

安装版 `CampusNetAuth.exe` 同时是 CLI（从 cmd 运行时可见输出）：

| 命令 | 作用 |
|---|---|
| （无参） | 打开图形管理界面 |
| `setup` | 交互式配置（门户地址、账号、服务、密码） |
| `login` / `logout` | 立即登录（`--force` 已在线也重登）/ 下线 |
| `status` | 查看在线状态、服务、自启与守护进程 |
| `once` | 检测一次，未认证就登录一次（尊重手动下线静默期） |
| `start` / `stop` / `daemon` | 启动 / 停止守护；`daemon` 为前台调试 |
| `install` / `uninstall` | 开启 / 关闭开机自启（当前用户 Run 键） |
| `service status` / `service start` / `service stop` | 查询 / 启动 / 停止系统服务 |
| `service install` / `service uninstall` / `service restart` | 安装 / 卸载 / 重启系统服务（管理员） |
| `service sync` | 将已保存的用户配置与凭据同步至服务，并重启确认生效（管理员） |
| `proxy [--off\|--restore]` | 查看 / 关闭（先备份）/ 恢复系统代理 |
| `update [--force] [--open]` | 检查 GitHub 最新 Release（只检查） |
| `log [-n N]` / `test` / `--version` | 查看日志 / 离线自检 / 版本号 |

> 安装版的卸载由 Velopack（`Update.exe --uninstall`）接管；旧版的 `CampusNetAuthUninstall.exe`
> 与 `uninstaller` 命令已随 0.6.x 绿色版一起退役。

### 仓库结构

```
HBUT-campus-net-auth/
├─ csharp/                  C# 主线：App（界面/守护/CLI 同一 exe）、Core、Setup（自绘安装引导器）、ui、tests
├─ tools/                   Node 门禁：check-ui.mjs（前端静态校验）、privacy-guard.mjs（隐私守卫）
├─ docs/releases/           各版本发布说明
└─ .github/workflows/       CI：C# 构建/自检 + Node 门禁
```

构建、自检与安装器打包说明见 [csharp/README.md](csharp/README.md)。

---

## 面向校园

**湖北工业大学 iHBUT**（Hubei University of Technology）校园网。

## 配置文件 `config.json`

| 字段 | 默认 | 说明 |
|---|---|---|
| `portal_host` | `172.16.54.18` | 门户地址 |
| `portal_port` | `80` | 端口 |
| `portal_base` | `/eportal` | 门户接口路径前缀 |
| `username` | （空） | 学号（`config.example.json` 里为示例 `1234567890`） |
| `service` | `default` | 服务：`default`校园网 / `DX`电信 / `YD`移动 / `LT`联通 / `auto`自动 |
| `interval` | `30` | 在线时的检测周期（秒），即掉线后最长多久自动重连 |
| `retry_interval` | `30` | 登录失败后的重试间隔，指数退避 |
| `max_interval` | `600` | 退避上限（秒） |
| `offline_interval` | `60` | 网络完全不可达时的检测周期 |
| `timeout` | `8` | 单次 HTTP 超时（秒） |
| `probe_timeout` | `3` | 连通性/门户探测超时（秒），网络差时快速判定 |
| `keepalive_interval` | `300` | 在线续约会话间隔（秒），防认证过期被踢 |
| `verify_interval` | `5` | 登录成功后即时确认等待（秒）：防网关"假成功" |
| `recheck_interval` | `30` | 校外/断网退避期间的环境快探间隔（秒），网络恢复即时响应 |
| `logout_pause` | `600` | 手动「下线」后的静默期（秒）：用户显式下线后守护不自动登回；`0` = 关闭。界面「立即连接」或 `login` 会立刻解除静默期 |
| `detect_targets` | 3 个 | 连通性检测目标（HTTP，避免 HTTPS 证书干扰）。每项可选 `port`（默认 80），一般不用写 |
| `login_page_hints` | `wlanacname/logic` + `nasip/10.253.0.17` | 登录页兜底参数：未认证时若网关不做 302 劫持（未认证阶段 DNS 直接被黑洞），程序会按 `wlanacname` + `nasip` + 本机 IP/MAC 自行拼出带 queryString 的登录页 URL。取值方法：浏览器登录一次，把地址栏 `index.jsp?` 后面的参数抄过来（`wlanacname`/`nasip` 必须与 SAM+ 里登记的 portal 设备一致，否则门户只会回「WEB认证设备未注册」）。`wlanuserip`/`wlanparameter` 留空则用本机地址自动填充；置为 `{}` 或 `false` 关闭兜底 |
| `pin_pubkey` | `true` | 门户公钥 pinning（TOFU）：首次登录成功后记住门户 RSA 公钥指纹，之后指纹变化或门户突然不要求加密都会**拒绝发送凭据**；学校换密钥时删 `state.json` 的 `portal_pubkey_fp` 重新锚定 |
| `proxy_guard` | `auto` | 系统代理守卫：`auto` 仅在登录自启时检查残留的本机代理；`off` 禁用自动清理 |
| `log_level` | `INFO` | 日志级别 |
| `notify` | 全开 | 通知开关：`enabled` 总开关，另有 `auth_ok` / `auth_error` / `update` / `maintenance` 四类；关闭后不再弹右下角横幅与系统气泡，日志照常记录（「通知测试」不受限制） |

密码**不写进** `config.json`，单独用 **Windows DPAPI** 加密存 `cred.bin`，
只有当前 Windows 用户能解密，换用户/换机器自动失效。
仓库提供 `config.example.json` 模板，复制为 `config.json` 后填写自己的账号即可。

## 系统代理守卫

### 解决什么问题

上次关机时系统代理仍开启，下次登录时代理客户端却没有运行，浏览器就可能无法访问网页。
校园网认证请求始终直连，无需为认证关闭代理。

### 程序怎么处理

- 仅 Windows 登录自启（`daemon --autostart`）检查代理。更新重启、普通守护启动、
  服务模式、`once`、`login` 和界面「立即连接」均不自动修改系统代理。
- 如果所有代理地址都指向本机回环端口且均无 TCP 监听，后台等待 30 秒后复查，期间正常认证。
  仅在设置未变、守卫仍开启且端口仍全部无监听时，备份并关闭手动代理开关。
- 保留 PAC、自动检测、非本机地址和无法判断的配置。代理客户端若启动超过 30 秒，
  可关闭守卫或手动恢复代理。

界面里的「立即关闭代理」「恢复关闭前的设置」是显式动作，任何时候都可用。

设计边界（有意为之）：

- **只关 Windows 系统代理与 PAC**，不改代理软件的任何配置、**不结束其进程**；
- **不处理 TUN 模式**：TUN 是虚拟网卡接管路由，关注册表开关无效，需要你手动退出代理客户端；
- **认证成功后不自动恢复**——代理保持关闭，需要时你自己开（也可用 `--restore` 恢复原值）；
- 任何失败都静默降级：代理清理只是辅助步骤，绝不允许反过来把认证搞挂。

### 界面与命令行

- 界面「自动化 → **系统代理守卫**」：开关是否自动关闭、当前系统代理状态、`立即关闭代理`、`恢复关闭前的设置`。
- 命令行：

```bat
CampusNetAuth.exe proxy             查看当前系统代理状态与备份情况
CampusNetAuth.exe proxy --off       关闭系统代理与 PAC（先备份原值）
CampusNetAuth.exe proxy --restore   恢复上次关闭前的设置
```

关闭前的原值（`ProxyEnable` / `ProxyServer` / `AutoConfigURL`）会记在 `state.json`
的 `proxy_backup`，所以随时可还原；恢复成功后该备份会被清掉，避免覆盖你后来手改的设置。

### 关掉这个功能

只想自己管代理、不要程序插手？把 `config.json` 的 `proxy_guard` 设为 `"off"`
（界面里把开关关掉即可），删除该字段会恢复默认的 `auto` 模式。

## 工作原理（逆向结论）

| 环节 | 结论 |
|---|---|
| 门户类型 | 锐捷 ePortal（SAM+），接口前缀 `/eportal/InterFace.do?method=` |
| 登录接口 | `POST /eportal/InterFace.do?method=login` |
| 在线检测 | 访问外网 HTTP 目标，被 302 到门户即为未认证 |
| 登录页获取 | 跟随该 302，页面隐藏字段含 RSA 公钥；网关不劫持时按 `login_page_hints` 自拼 |
| 密码明文 | `<密码> + ">" + <queryString 里的 mac>`（无 mac 时按门户口径用 `111111111`） |
| 加密开关 | 先看登录页隐藏域；新版页面把 `passwordEncrypt`/公钥留空时，按页面 JS 同样的方式向 `pageInfo` 取 |
| 加密流程 | 明文整体**反转** → **教科书 RSA**（无 PKCS#1 填充，16-bit 小端分块打包） |
| RSA 公钥 | 登录页 `publicKeyExponent` / `publicKeyModulus`，**每次登录动态读取** |
| 参数编码 | 每个字段 `encodeURIComponent` **两次** |
| 状态接口 | `getOnlineUserInfo` / `pageInfo` / `getServices` / `keepalive` |

### 为什么可信

RSA 加密是这套协议里唯一容易写错的地方（无标准填充，字节打包方式特殊）。
已用 **Node 执行门户官方 `security.js`** 与本地实现逐字节对拍：

```
[1] 'Test@123456>AABBCCDDEE01'            一致
[2] 'abc123>'                             一致
[3] 'a'                                   一致
[4] '1234567890>AABBCCDDEE01'             一致
[5] 'P@ssw0rd!#$%^&*()>00-11-22-33-44-55' 一致
[6] 'x'*126  (刚好一块，不补零)             一致
[7] 'y'*127  (跨块)                        一致
```

这 7 组向量已固化为 C# 自检的黄金测试（`Crypto.GoldenVectors`），任何改动都必须保持逐字节一致。
随时可用内置自检复核：`CampusNetAuth.exe test`。

## 安全说明

完整的安全政策（支持范围、漏洞上报渠道、数据保护）见 **[SECURITY.md](SECURITY.md)**。核心要点：

- 密码用 Windows DPAPI（`CryptProtectData`）加密，绑定当前用户账户，文件被拷走也无法解密。
- 所有请求走校园网内网 HTTP，凭据只发给门户服务器 `172.16.54.18`。
- 不会在任何地方打印明文密码；日志里的账号默认做脱敏。
- 程序只做"自己的账号自动登录"，不做任何绕过计费或共享账号的行为。

## 常见问题

| 现象 | 原因 / 处理 |
|---|---|
| 提示"尚未配置账号密码" | 先跑 `CampusNetAuth.exe setup` 或界面里填账号密码 |
| 登录失败：账号或密码错误 | 密码错了，重跑 `setup`；注意门户可能限制错误次数 |
| 登录失败：在线设备数超限 | 网页端先踢掉其它在线设备 |
| 登录失败：密码含中文 | 门户 JS 库对此处理有缺陷，建议改成纯 ASCII 密码 |
| 任务管理器里守护显示为 CampusNetAuth.exe | 正常：守护是「同一 exe + daemon 参数」后台运行，一界面一守护共两个同名进程 |
| 开机后什么网页都打不开，但代理软件显示"已连接" | 典型"代理还开着但节点连不上"。守护启动时会按规则自动关掉（见[系统代理守卫](#系统代理守卫)）；功能关掉或 TUN 模式下需手动退代理 |
| 状态显示"系统代理已开启"但我不想让它关 | 把界面「系统代理守卫」开关关掉，或 `config.json` 的 `proxy_guard` 设为 `"off"` |
| 想恢复被程序关掉的代理 | 界面「恢复关闭前的设置」，或 `CampusNetAuth.exe proxy --restore`（原值存在 `state.json` 的 `proxy_backup`） |
| 一直"网络不可达" | 分两种：**真的不在校园网**（如家里 WiFi，门户不可达）属正常，程序只等待；若状态写的是"**公网探测无结论（门户可达）**"，说明探测外网的目标不可达（常见于未认证时 DNS 被挡），而校园门户是好的 —— 此时守护会直接按门户判定并认证，不再空等 |
| 日志反复"页面不满足认证条件"、累计登录成功一直为 0 | 未认证阶段网关不做 302 劫持且 DNS 被黑洞时，程序拿不到带 queryString 的登录页；程序会按 `config.json` 的 `login_page_hints` 自己拼。先跑 `status` 看"登录页兜底"是否"已配置"；若仍无效，用浏览器登录一次，把地址栏 `index.jsp?` 后面的参数（尤其 `wlanacname` 与 `nasip`）抄进 `login_page_hints` |
| 点了「下线」很快又自己连上 | v0.6.1 起下线会进入 `logout_pause` 静默期（默认 600s，`status` 会显示剩余时间）；想立刻联网就点「立即连接」或执行 `login` |
| 日志写「无法自动认证：门户登录页已启用验证码 / 要求短信二次验证 / 已改为 CAS」 | 学校把认证方式改了，账号密码自动认证不再可能成功。程序会明确报结论并改为 30 分钟一次的长退避，此时只能人工认证 |
| 右下角提示"校园网认证异常" | **正常自愈**：门户偶发「登录返回成功但会话未建立」（残留会话），程序已自动下线清残留并重新认证，通常几秒后恢复；同一段异常期只提醒一次 |
| 反复提示认证异常、始终上不了网 | 可能已不是残留会话问题（如在线设备数超限、账号被限制）。程序会转为按次数退避；请手动打开认证网页看门户的具体提示 |
| 想确认通知能不能弹 | 工具箱 →「**通知测试**」：一次点击验证三条通道（界面气泡 / 界面进程通知 / **守护进程通知**） |
| 完全收不到右下角通知 | Windows 11「设置 → 系统 → 通知」确认通知总开关与"专注助手/免打扰"未拦截；程序的通知应用 ID 为 `CampusNetAuth.Tray` |
| 开机没自动登录 | 跑 `status` 看自启状态；或看 `campusnet.log` 末尾 |
| 界面红色"开机自启将失败"警示条 | 自启指向的 exe 已丢失（目录被搬走/改名），打开界面会自动修正；若仍报错，关闭再重新打开「开机后自动认证」开关 |
| 装开机自启报"拒绝访问" | 新版用注册表 Run 键（当前用户级，无需管理员），直接运行 exe 的 `daemon` 子命令 |
| 换新版本后提示"文件正在使用，无法替换" | 守护/界面在运行时 Windows 会锁住 exe（`WinError 32`）。新版通过 Velopack 更新流程处理；手动替换时先「停止守护」并关闭界面 |
| 升级后新功能没生效 | 换完文件时仍在跑的守护还是旧版本代码。打开界面会自动重启陈旧守护（也有「重启守护以生效」按钮） |
| 后台守护显示"← 旧版" | 版本握手发现守护进程与程序文件版本不一致，点「重启守护以生效」即可 |
| 想换地方存放 | 安装版请重新运行 Installer 选择新位置；卸载会保留 `%APPDATA%` 数据，重装免配置 |
| 「检查更新」显示失败 | 只影响提示，不影响认证。常见原因是校园网未认证时无法访问 GitHub、或匿名 API 被限流；认证成功后会自动补查，卡片副标题会写出失败原因与检查时间 |
| 双击 exe 闪黑色 cmd 窗口 / 启动后闪过终端 | 不应发生。如仍闪，提交 `campusnet.log` |

## 开发与构建

- 构建、自检、安装器打包、增量更新与图标链：见 **[csharp/README.md](csharp/README.md)**；
- 仓库门禁（只需要 Node）：`node tools/check-ui.mjs`、`node tools/privacy-guard.mjs`、
  `node --test tools/privacy-guard.test.mjs`；
- 0.6.4 的 Python 实现已归档到 `archive/python-0.6.4` 标签（`git show archive/python-0.6.4:campusnet.py`），
  仅作协议/兼容性参考，不再是发布主线。

---

*项目定位为个人校园网便利工具，仅供学习与自用。采用 [GPL-3.0](LICENSE) 许可：允许学习、修改与再分发（衍生作品须同样以 GPL-3.0 开源）。详见仓库 `LICENSE` 文件。*
