# CampusNetAuth 服务模式实机验证（需管理员）
#
# 用法（管理员 PowerShell）：
#   .\e2e_service.ps1                 # 用已安装的 CampusNetAuth.exe 跑完整装→验→卸
#   .\e2e_service.ps1 -KeepService    # 装完保留服务，方便接着做锁屏测试
#   .\e2e_service.ps1 -Exe "D:\path\CampusNetAuth.exe"
#
# 它只做四件事：装服务 → 断言注册项/自启/目录 → 验单例 → （默认）卸载并断言清理干净。
# 全程不碰校园网认证凭据以外的数据；配置里的 service_mode 会被改回 off。

param(
    [switch]$KeepService,
    [string]$Exe = ""
)

$ErrorActionPreference = "Stop"
$ServiceName = "CampusNetAuthSvc"
$DataDir = Join-Path $env:ProgramData "CampusNetAuth"
$RunKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
$RunValue = "CampusNetAuth"

function Fail($msg) { Write-Host "[FAIL] $msg" -ForegroundColor Red; exit 1 }
function Ok($msg) { Write-Host "[ OK ] $msg" -ForegroundColor Green }
function Info($msg) { Write-Host "[ .. ] $msg" -ForegroundColor Cyan }

# ---------- 前置 ----------
$principal = New-Object Security.Principal.WindowsPrincipal(
    [Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Fail "请以管理员身份运行（右键 PowerShell → 以管理员身份运行）"
}

if (-not $Exe) {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA "CampusNetAuth\current\CampusNetAuth.exe"),
        (Join-Path $PSScriptRoot "..\..\dist\publish\CampusNetAuth.exe")
    )
    $Exe = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $Exe -or -not (Test-Path $Exe)) { Fail "找不到 CampusNetAuth.exe，请用 -Exe 指定" }
$Exe = (Resolve-Path $Exe).Path
Info "目标程序：$Exe"
Info "版本：$(& $Exe --version)"

$preRun = (Get-ItemProperty -Path $RunKey -Name $RunValue -ErrorAction SilentlyContinue).$RunValue
$preService = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
Write-Host "      安装前：Run 键=$(if($preRun){'有'}else{'无'})，服务=$(if($preService){$preService.Status}else{'未安装'})"

# ---------- 安装 ----------
Info "安装服务（会写 ProgramData、注册服务、移除登录自启）…"
& $Exe service install
if ($LASTEXITCODE -ne 0) { Fail "service install 返回 $LASTEXITCODE" }

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $svc) { Fail "安装后服务不存在" }
Ok "服务已注册：$($svc.Status)"

$startType = (Get-CimInstance Win32_Service -Filter "Name='$ServiceName'").StartMode
if ($startType -ne "Auto") { Fail "启动类型不是 Auto，实际：$startType" }
Ok "启动类型：Auto"

$runNow = (Get-ItemProperty -Path $RunKey -Name $RunValue -ErrorAction SilentlyContinue).$RunValue
if ($runNow) { Fail "安装后 Run 键仍在：$runNow" }
Ok "登录自启已移除（改由服务托管）"

if (-not (Test-Path $DataDir)) { Fail "数据目录不存在：$DataDir" }
Ok "数据目录：$DataDir"

$status = & $Exe service status
Write-Host ($status -join "`n")
if (($status -join "`n") -notmatch "已安装\s*:\s*是") { Fail "service status 未报告已安装" }
if (($status -join "`n") -notmatch "运行中\s*:\s*是") { Fail "service status 未报告运行中" }
Ok "service status 自检通过"

# ---------- 单例仲裁：用户态守护应主动退出 ----------
Info "验证单例：启动一个用户态守护，它应当在 5 秒内自行退出…"
$logPath = Join-Path $env:APPDATA "CampusNetAuth\campusnet.log"
$before = if (Test-Path $logPath) { (Get-Item $logPath).Length } else { 0 }
$p = Start-Process -FilePath $Exe -ArgumentList "daemon" -PassThru -WindowStyle Hidden
$exited = $p.WaitForExit(5000)
if (-not $exited) {
    Stop-Process -Id $p.Id -Force
    Fail "用户态守护 5 秒内没有退出（服务已托管时应立即退出）"
}
Ok "用户态守护已退出（退出码 $($p.ExitCode)）"

if (Test-Path $logPath) {
    $tail = Get-Content $logPath -Tail 40 -Encoding UTF8
    if (($tail -join "`n") -match "系统服务.*托管") { Ok "日志确认：检测到服务托管" }
    else { Write-Host "[WARN] 日志里没找到'系统服务托管'的说明，请人工看一眼 $logPath" -ForegroundColor Yellow }
}

if ($KeepService) {
    Write-Host ""
    Write-Host "服务已保留，接下来请做锁屏测试：" -ForegroundColor Cyan
    Write-Host "  1. 重启电脑，停在锁屏界面不要登录" -ForegroundColor Cyan
    Write-Host "  2. 等 1-2 分钟，然后登录" -ForegroundColor Cyan
    Write-Host "  3. 打开界面 →「开机认证」页，看'最近认证'时间是否早于你的登录时间" -ForegroundColor Cyan
    Write-Host "  4. 测完回来执行：& '$Exe' service uninstall" -ForegroundColor Cyan
    exit 0
}

# ---------- 卸载 ----------
Info "卸载服务（恢复登录自启）…"
& $Exe service uninstall
if ($LASTEXITCODE -ne 0) { Fail "service uninstall 返回 $LASTEXITCODE" }

$still = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($still) { Fail "卸载后服务仍存在：$($still.Status)" }
Ok "服务已删除"

$runAfter = (Get-ItemProperty -Path $RunKey -Name $RunValue -ErrorAction SilentlyContinue).$RunValue
if (-not $runAfter) { Fail "卸载后 Run 键未恢复（登录将不会自启）" }
Ok "登录自启已恢复：$runAfter"

$cfg = Join-Path $env:APPDATA "CampusNetAuth\config.json"
if (Test-Path $cfg) {
    $mode = (Get-Content $cfg -Raw -Encoding UTF8 | ConvertFrom-Json).service_mode
    if ($mode -ne "off") { Fail "config.service_mode 未回到 off，实际：$mode" }
    Ok "配置已回到 service_mode=off"
}

Write-Host ""
Write-Host "全部通过。" -ForegroundColor Green
