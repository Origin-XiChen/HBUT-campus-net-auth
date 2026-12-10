# 开机即认证（Windows 服务）设计稿

> 状态：草案，待评审 ｜ 目标版本：1.2.0（实验性组件）｜ 作者：AI 协作者 ｜ 2026-12-10
>
> 结论先行：**必须引入一个以 LocalSystem 运行的服务进程**，因为 `HKCU\...\Run` 只在用户登录
> 时触发，未登录就没有会话。服务是唯一能在登录前完成认证的形态；代价是安装需要一次提权、
> 凭据要按机器级另存一份。本稿把这两件事的边界定清楚，避免后续返工。

---

## 1. 目标与非目标

**目标**

1. 开机进入锁屏、长时间不登录时，校园网仍能自动认证并保持在线。
2. 安装/卸载可逆：卸载后回到"登录后由 Run 键启动"的现状，不留残留。
3. 默认关闭：不装这个组件，产品行为与 1.1.x 完全一致。

**非目标（本版不做）**

- 多用户环境下的按用户授权（一个服务只认证一份账号）。
- 服务模式接管系统代理（SYSTEM 的 HKCU ≠ 用户的 HKCU，见 §4）。
- 登录前的桌面通知（Session 0 隔离，见 §4）。

---

## 2. 为什么必须是服务

Windows 的启动顺序决定了用户态程序够不着"登录前"：

```
内核启动 → 服务控制管理器拉起 auto 服务（此时无用户会话）
        → 登录界面/锁屏
        → 用户登录 → 创建会话 → HKCU Run / 启动文件夹 / 登录计划任务
```

所以：Run 键、登录计划任务、快捷方式都在第三阶段，永远晚于登录。计划任务若勾选
"不管用户是否登录都运行"，需要保存 Windows 账户密码（或 S4U，而 S4U 无网络凭据），
对本产品都不可接受。

---

## 3. 组件与进程模型

```
                    ┌──────────────────────────────┐
   开机 ──────────► │ CampusNetAuthSvc (LocalSystem) │
                    │  CampusNetAuth.exe service     │
                    │  · 认证循环（复用 Daemon.Run）  │
                    │  · 控制端口 47667               │
                    │  · 数据：C:\ProgramData\...     │
                    └───────────┬──────────────────┘
                                │ 本机 127.0.0.1:47667
                    ┌───────────▼──────────────────┐
   用户登录 ───────► │ CampusNetAuth.exe (用户态)     │
                    │  · WebView2 界面 + /api/*      │
                    │  · SNAP 拉状态 / CONFIG 下发    │
                    │  · 不启动第二个守护进程          │
                    └──────────────────────────────┘
```

- **同一个 exe**，新增 `service` 子命令：由 SCM 调用，直接跑 `Daemon.Run` 的服务分支。
- 界面进程不再起守护；它通过控制端口与服务工作。
- 服务未安装时，一切照旧（Run 键 + 用户态守护）。

---

## 4. 两种模式的差异矩阵

| 关注点 | 用户态（现状） | 服务态 |
|---|---|---|
| 启动时机 | 用户登录后（Run 键） | 开机，SCM 拉起 |
| 认证执行者 | 用户进程 | SYSTEM 进程 |
| 凭据 | `%APPDATA%\CampusNetAuth\cred.bin`（用户 DPAPI） | `C:\ProgramData\CampusNetAuth\svc-cred.bin`（机器 DPAPI，见 §5） |
| 数据目录 | `%APPDATA%\CampusNetAuth` | `C:\ProgramData\CampusNetAuth` |
| 系统代理 | 可改 `HKCU\...\Internet Settings` | **不接管**：SYSTEM 的 HKCU 与用户无关，改了也白改 |
| 桌面通知 | 自绘横幅 | 无法弹（Session 0）；MVP 只写事件，登录后由界面补弹（§9 待办） |
| 状态读取 | 直接读 state.json | 界面走 `SNAP` 指令取快照，不直接读文件 |
| 更新 | 界面调用 Velopack | 界面先停服务 → 更新 → 重启服务 |
| 单实例 | 47667 端口 | 服务先占；用户守护发现 `mode=service` 即退出 |

**代理守卫的处置**：服务模式在配置里强制 `proxy_guard=off`，并在界面「系统代理守卫」卡片
顶部显示一条说明——"当前由系统服务托管，代理守卫不可用"。不静默禁用，否则用户会以为它
还在工作。

---

## 5. 凭据存储

SYSTEM 解不开用户 DPAPI 的 `cred.bin`，必须另存一份。三个候选：

| 方案 | 谁能解 | 跨机拷贝 | 实现成本 | 评价 |
|---|---|---|---|---|
| 明文文件 | 任何能读文件的人 | 直接泄露 | 最低 | 禁止 |
| **机器 DPAPI + 严格 ACL** | 能读文件者（ACL 限制为 SYSTEM/Administrators） | **不可解**（绑定本机主密钥） | 低 | **MVP 采用** |
| LSA Secret（`LsaStorePrivateData`） | 仅 SYSTEM | 不可解 | 中高 | 正式版目标 |

MVP 选机器 DPAPI，关键不在 DPAPI 本身而在 **ACL**：

```powershell
# 目录：只有 SYSTEM 与管理员可写；普通用户不可读
icacls "C:\ProgramData\CampusNetAuth" /inheritance:r `
  /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F"
# 凭据文件额外去掉继承，仅 SYSTEM/Administrators
icacls "C:\ProgramData\CampusNetAuth\svc-cred.bin" /inheritance:r `
  /grant:r "SYSTEM:F" "Administrators:F"
```

加密方式：

```csharp
// 附加熵，避免同机其它程序"顺手"解密
var entropy = Encoding.UTF8.GetBytes("CampusNetAuth.Service.v1");
var blob = ProtectedData.Protect(utf8(password), entropy, DataProtectionScope.LocalMachine);
```

**界面上的告知义务**：启用前必须让用户勾选「我了解：密码会以机器级方式另存，本机管理员
权限的程序可解密」。这一点不能藏在折叠项里。

---

## 6. 数据与权限

### 目录布局

```
C:\ProgramData\CampusNetAuth\
  config.json       服务自己的配置副本（界面通过 CONFIG 指令更新）
  state.json        事件、统计、最近错误（界面用 SNAP 读取）
  svc-cred.bin      机器 DPAPI 凭据（ACL 见上）
  campusnet.log     服务日志
  svc.pid
```

### 服务控制权限（免 UAC 日常启停）

默认只有管理员能启停服务。用 SDDL 把 START/STOP 授予交互用户，界面里的开关就不会每次弹 UAC：

```powershell
sc.exe sdset CampusNetAuthSvc `
  "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWRPWPDTLOCRRC;;;IU)"
```

- `SY` = SYSTEM，`BA` = Administrators，`IU` = 交互登录用户。
- 只授 `RP/WPDT/LC/RC`（启停/查询/读配置），**不授 `WD`（改配置）与 `DC`（删除）**，
  所以普通用户能开关服务，但不能改它的启动参数或删掉它。
- 卸载/重装仍需管理员（`Delete` 权限不给）。

---

## 7. 单例与控制协议

现有指令：`STOP` / `CHECK` / `VER`（`127.0.0.1:47667`，超时即视为非本程序）。
服务化后新增两条，并扩展一条：

| 指令 | 方向 | 语义 |
|---|---|---|
| `VER` | 界面 → 守护 | 回 `OK <version> <exePath> mode=user\|service`（**新增 mode 段**，老客户端忽略即可） |
| `SNAP` | 界面 → 服务 | 回单行 JSON：state 快照（events/stats/last_error/online） |
| `CONFIG <json>` | 界面 → 服务 | 覆盖配置并落盘，回 `OK` 或 `ERR <reason>` |

**端口仲裁**：

1. 服务开机先绑 47667；绑不上（极少见：用户抢先启动）→ 服务记日志并每 30s 重试。
2. 用户态守护启动时先探测：`VER` 返回 `mode=service` → **直接退出**（不抢端口、不弹通知）；
   端口被占但 `VER` 无响应/非本程序 → 记日志退出（沿用现状）。
3. 界面「启动/停止守护」按钮在服务态下改为对服务的控制，避免两套按钮打架。

---

## 8. 安装 / 卸载 / 升级

### 安装（一次 UAC）

由独立的提权助手完成，避免整个安装器常驻高权限：

```
CampusNetAuth.exe service install --data "C:\ProgramData\CampusNetAuth"
```

步骤与失败处理：

1. 建目录 + `icacls` 收紧 ACL（失败 → 中止，不留半成品）。
2. 机器 DPAPI 写入凭据（从当前用户凭据解密后转存；当前用户没有凭据 → 提示先登录一次）。
3. `sc create CampusNetAuthSvc binPath= "...\CampusNetAuth.exe service" start= auto obj= LocalSystem`
4. `sc sdset`（见 §6）、`sc start`
5. 移除 HKCU Run 键（避免登录后再起一个用户态守护）
6. 写 `config.json` 的 `service_mode = "on"`

任一步失败 → 逆序回滚（删服务、删凭据、恢复 Run 键），并回显具体失败步骤。

### 卸载（一次 UAC）

`service uninstall`：`sc stop` → `sc delete` → 删凭据 → 删目录（保留日志 7 天可选）→
恢复 HKCU Run 键 → `service_mode = "off"`。**必须校验服务确实删掉了**，否则下次开机
仍会以旧二进制启动。

### 升级

服务运行中会锁住 `CampusNetAuth.exe`，Velopack 换文件前必须先停：

1. 界面收到更新 → `POST /api/update/install`
2. 若 `service_mode=on`：`sc stop CampusNetAuthSvc`（等待 Stopped，最多 15s）
3. `Upgrade.Apply()`（现有流程）
4. `sc start CampusNetAuthSvc`；失败则提示"更新已安装，但服务未能启动"并给出日志位置

不走 Velopack 的 `--veloapp-*` 钩子，因为升级入口在我们自己的界面里，控制点更明确。
（若将来启用后台自动更新，再补钩子。）

---

## 9. API 与界面契约

```
GET  /api/service/status   → {ok, state: "not_installed"|"installed"|"installing"|"error",
                              running, start_type, pid, version, data_dir, error}
POST /api/service/install  → {ok} | {ok:false, step, message}
POST /api/service/uninstall→ {ok} | {ok:false, message}
POST /api/service/restart  → {ok} | {ok:false, message}
```

状态机（界面按钮可用性见《开机认证页》一节）：

```
not_installed --install--> installing --ok--> installed --uninstall--> not_installed
                                └--fail--> error --install--> installing
installed --(exe 版本 != 服务版本)--> installed(stale) → 提示"重启服务以生效"
```

**待办（非 MVP）**：通知回传。服务把要弹的通知写入 state 的 `notify_queue`，界面登录后
取走并弹一次（带 id 去重）。MVP 阶段服务只写事件、不弹。

---

## 10. 安全与合规

| 威胁 | 现状（用户态） | 服务态 | 缓解 |
|---|---|---|---|
| 同机其他标准用户读密码 | 用户 DPAPI，读不到 | ACL 拒绝读文件 | 目录 ACL 收紧（§5） |
| 同机管理员读密码 | 用户 DPAPI，**能**（可注入用户进程） | 能（可改服务或读 ACL 内文件） | 无解，界面明确告知 |
| 拷走凭据文件到别的机器 | 无意义（用户 DPAPI 绑用户） | 无意义（机器 DPAPI 绑本机） | 保持机器 DPAPI |
| 服务被替换成恶意程序 | — | 需管理员权限 | 服务目录继承安装目录 ACL |
| 卸载残留 | — | 服务/凭据残留会让旧密码继续可用 | 卸载后断言服务不存在、凭据文件不存在 |

**产品声明**：实验性开关，默认关闭；启用即视为用户接受"本机管理员可解密"这一前提。

---

## 11. 测试与验收

服务相关用例不能进日常自检（需要管理员 + 真实 SCM），单独成脚本
`csharp/tests/e2e_service.ps1`（手动/发版前跑，CI 里以 admin 身份可选跑）：

1. **安装**：目录 ACL 断言（`icacls` 解析）、服务存在且 `start= auto`、Run 键已移除。
2. **锁屏场景**：安装后重启机器（或模拟：停掉用户态守护 + 结束界面），确认服务仍在跑且
   能完成一次认证（用假门户 + `detect_targets` 指本机，避免真实断网）。
3. **单例**：手动启动用户态守护 → 应在 3s 内退出，日志含 `mode=service`。
4. **升级**：装 1.2.0 → 装 1.2.1（同 AppId 的临时包）→ 服务重启、版本号更新。
5. **卸载**：服务不存在、`sc query` 报 1060、凭据文件不存在、Run 键恢复。
6. **回滚**：安装中途 kill 提权助手 → 再点安装应能继续（幂等），不出现"半个服务"。

现有 85 项离线自检继续全绿；`/api/service/*` 的占位实现要被真实实现替换后，
`Tests.ServiceUi.cs` 的三条用例同步改成断言真实状态机。

---

## 12. 里程碑与工作量

| 阶段 | 内容 | 估时 |
|---|---|---|
| M1 | `service` 子命令 + ProgramData + 机器 DPAPI + `VER mode=` 单例仲裁 | 0.5 天 |
| M2 | `SNAP`/`CONFIG` 指令 + 界面状态源切换 | 0.5 天 |
| M3 | 提权安装/卸载助手（含回滚）+ SDDL + Run 键迁移 | 0.5 天 |
| M4 | 升级停/启服务 + `e2e_service.ps1` + 文档与发布说明 | 0.5 天 |
| 合计（MVP） | 可用、可卸载、可升级 | **2 天** |
| 增强 | LSA Secret、通知回传、代理接管 | +0.5–1 天 |

---

## 13. 待定问题（需要拍板）

1. **凭据**：MVP 用机器 DPAPI + ACL 可以吗？还是直接上 LSA Secret（多半天，难调试）。
2. **通知**：MVP 服务态完全不弹、只记事件，能接受吗？（登录后补弹放到增强阶段）
3. **多用户**：同一台电脑有多个 Windows 账户时，服务只认安装时的那份账号——需要在
   发布说明里写清楚，还是直接禁止在检测到多用户时启用？
4. **服务名**：`CampusNetAuthSvc` 是否合适（显示名「CampusNetAuth 开机认证」）。

答完这四条我就按 M1–M4 开工。
