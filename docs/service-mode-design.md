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
- 登录前（锁屏未解锁）时的桌面弹窗：Session 0 隔离弹不到桌面，改为解锁后补弹（§9）。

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
| 桌面通知 | 自绘横幅 | 写 `notify_queue`；**解锁后由界面按通知配置补弹**（标记来源 service） |
| 认证归属 | 唯一执行者 | 与用户态守护互斥：先成功者作数，另一个取消本轮（§7） |
| 状态读取 | 直接读 state.json | 界面走 `SNAP` 指令取快照，不直接读文件 |
| 更新 | 界面调用 Velopack | 界面先停服务 → 更新 → 重启服务 |
| 单实例 | 47667 端口 | 服务先占；用户守护发现 `mode=service` 即退出 |

**代理守卫的处置**：服务模式在配置里强制 `proxy_guard=off`，并在界面「系统代理守卫」卡片
顶部显示一条说明——"当前由系统服务托管，代理守卫不可用"。不静默禁用，否则用户会以为它
还在工作。

---

## 5. 凭据存储

SYSTEM 解不开用户 DPAPI 的 `cred.bin`，必须另存一份。三个候选：

| 方案 | 谁能解 | ACL 配错会怎样 | 跨机拷贝 | 卸载残留 | 实现成本 |
|---|---|---|---|---|---|
| 明文文件 | 能读文件的人 | — | 直接泄露 | 高 | 最低 |
| 机器 DPAPI + 严格 ACL | **能读密文文件的任何进程**（不需要管理员） | **等同明文** | 不可解（绑本机主密钥） | 文件残留=可解 | 低（10 行） |
| **LSA Secret** | 仅 SYSTEM（管理员也读不到，LsaRetrievePrivateData 只认 SYSTEM） | 无影响 | 不可解 | 存在 `HKLM\SECURITY`，需显式删除 | 中（5 个 P/Invoke + SYSTEM 调试） |

**决定：LSA Secret**（依据"密码严防死守"）。

- 保护不依赖文件 ACL——这是与机器 DPAPI 的本质差别：DPAPI 的密文谁都能解，安全全押在
  `icacls` 上，一次继承没去掉就全盘皆输；LSA 的解密权由 LSA 自己强制，只有 SYSTEM 进程能读。
- 名字：`CampusNetAuthSvc.Cred.v1`（带版本，升级时可并存迁移）。
- 写入：安装时由提权助手（管理员）调用 `LsaOpenPolicy(POLICY_CREATE_SECRET)` + `LsaStorePrivateData`；
  读取：服务以 SYSTEM 调 `LsaRetrievePrivateData`。
- 删除：卸载时 `LsaStorePrivateData(name, NULL)`；**必须断言返回成功**，否则旧密码继续可用。
- 调试：本地验证要用 `psexec -s` 以 SYSTEM 身份跑一次读取自检，普通管理员权限读不到属正常。
- 降级：若目标机 LSA 调用失败（极少数加固环境），回落到机器 DPAPI + ACL，并在界面标注
  「本机使用兼容存储」。

```csharp
// 结构体与调用要点（P/Invoke）：LSA_UNICODE_STRING 的 Buffer 必须是可写内存，
// 字符串要按 UTF-16 手动分配，不能用 C# string 直接传指针。
```

---

## 6. 数据与权限

### 目录布局

```
C:\ProgramData\CampusNetAuth\
  config.json       服务自己的配置副本（界面通过 CONFIG 指令更新）
  state.json        事件、统计、最近错误、通知队列（界面用 SNAP 读取）
  campusnet.log     服务日志
  svc.pid
```

凭据不落盘（LSA Secret，见 §5）；仅当降级到机器 DPAPI 时才会出现 `svc-cred.bin`，
该文件必须单独去掉继承、只留 SYSTEM 与 Administrators。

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

**认证互斥（两种来源只能成功一个）**

服务在开机后可能已经认证成功，用户登录后守护又起来一轮——必须保证"谁先成功谁作数，
另一个取消"，既不能双份提交凭据，也不能弹两条成功通知：

- **命名互斥体** `Global\CampusNetAuth.Auth`：登录动作跨会话串行化，抢不到的直接跳过本轮。
- **state 记录归属**：`auth_owner`（`service` / `user`）、`auth_at`、`auth_epoch`。
  守护在登录前先读：若 `auth_owner=service` 且 `online=true`，只做校验不做登录。
- **抢先者胜**：登录成功后原子写 `auth_owner`；后到者检测到归属已变即放弃本轮，
  不再写事件、不再发通知。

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

### 通知回传与来源配色

- 服务不直接弹窗（Session 0 弹不出来），改为**入队**：`state.notify_queue[]` 每项含
  `{id, topic, title, message, source:"service", t}`。
- 界面解锁后首次轮询时取队列，**逐条按 `config.notify` 过滤**（总开关、主题开关同样生效），
  弹完回写 `consumed_at`，同一 id 不重复弹；队列超过 50 条丢最旧。
- **来源配色**：`source="service"` 的成功卡用 **紫色 `#7A5AF8`**——既不是状态绿/红，
  也不是品牌蓝，一眼能看出"这是登录前系统服务替我认证的"。用户态成功仍是绿色。
  为此 `NotifyKind` 增加 `Service`，`NotificationUi` 用它切换主色与图标。
- 配置项复用 `notify.auth_ok / auth_error`：关掉对应主题，服务队列里的同类通知也不弹。

---

## 10. 安全与合规

| 威胁 | 现状（用户态） | 服务态 | 缓解 |
|---|---|---|---|
| 同机其他标准用户读密码 | 用户 DPAPI，读不到 | LSA 只认 SYSTEM，读不到 | LSA 强制（不依赖 ACL） |
| 同机管理员读密码 | 用户 DPAPI，**能**（可注入用户进程） | **不能直接读**（需替换服务或拿 SYSTEM） | LSA 不暴露给管理员；替换服务需篡改安装目录 |
| 拷走凭据到别的机器 | 无意义（用户 DPAPI 绑用户） | 无意义（LSA 存本机 `HKLM\SECURITY`） | 保持 LSA |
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
| 合计（MVP） | 可用、可卸载、可升级，LSA 凭据 + 解锁补弹 + 认证互斥 | **2.5 天** |
| 增强 | LSA Secret、通知回传、代理接管 | +0.5–1 天 |

---

## 13. 决策记录

| # | 问题 | 决定 |
|---|---|---|
| 1 | 凭据存哪 | **LSA Secret**（`CampusNetAuthSvc.Cred.v1`），仅在 LSA 不可用的加固环境降级为机器 DPAPI + ACL 并标注 |
| 2 | 服务态通知 | **解锁后补弹**，走 `notify_queue` + 现有通知开关；服务来源用紫色 `#7A5AF8` |
| 3 | 多用户 | **只认安装时的那份账号**：服务绑定 `owner_sid`，其他 Windows 账号不共享；其界面提示需管理员卸载后自行配置 |
| 4 | 服务名 | `CampusNetAuthSvc`，显示名「CampusNetAuth 开机认证」 |

**多用户的落地细节**：服务以 `owner_sid` 记录启用者。其他 Windows 账号登录后：

- 若该账号有自己的校园网配置，界面显示「本机已由 <用户名> 启用开机认证，同一时间只支持
  一份账号；如需使用你自己的账号，请让管理员卸载服务」。
- 用户态守护此时无法绑定 47667（被服务占用），**必须优雅退出并提示**，不能静默失败。
- 不提供"多账号轮流认证"——网络会话本身就是机器级的，多账号只会互相踢下线。

**仍需确认**：来源紫色用 `#7A5AF8` 还是换成琥珀 `#D97706`（紫色在深色任务栏上更稳，
琥珀在浅色界面上更"提示"）。定了我按这个值写进 `NotificationUi`。
