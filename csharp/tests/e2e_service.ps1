﻿# CampusNetAuth 服务模式实机验证（需管理员）
#
# 用法（管理员 PowerShell）：
#   .\e2e_service.ps1                 # 用已安装的 CampusNetAuth.exe 跑完整装→验→卸
#   .\e2e_service.ps1 -KeepService    # 装完保留服务，方便接着做锁屏测试
#   .\e2e_service.ps1 -Exe "D:\path\CampusNetAuth.exe"
#
# 安全约定（每一轮都按这个执行）：
#   1. 服务已存在时**直接拒绝**——不覆盖、不删除别人装好的服务与凭据。
#   2. 任何一步失败都会回滚：卸载本次安装的服务、按原值恢复登录自启。
#   3. -KeepService 只保留服务本身；脚本会打印清理命令，提醒你测完卸载。
#   4. 不读写与验证无关的个人文件（只碰 ProgramData 目录、Run 键与 config 的 service_mode）。

param(
    [switch]$KeepService,
    [string]$Exe = ""
)

$ErrorActionPreference = "Stop"
$ServiceName = "CampusNetAuthSvc"
$DataDir = Join-Path $env:ProgramData "CampusNetAuth"
$RunKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
$RunValue = "CampusNetAuth"

function Ok($msg) { Write-Host "[ OK ] $msg" -ForegroundColor Green }
function Info($msg) { Write-Host "[ .. ] $msg" -ForegroundColor Cyan }
function Warn($msg) { Write-Host "[WARN] $msg" -ForegroundColor Yellow }
function Fail($msg) { throw $msg }

function ReadRunValue {
    (Get-ItemProperty -Path $RunKey -Name $RunValue -ErrorAction SilentlyContinue).$RunValue
}

# ---------- 前置 ----------
$principal = New-Object Security.Principal.WindowsPrincipal(
    [Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host "[FAIL] 请以管理员身份运行（右键 PowerShell → 以管理员身份运行）" -ForegroundColor Red
    exit 1
}

if (-not $Exe) {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA "CampusNetAuth\current\CampusNetAuth.exe"),
        (Join-Path $PSScriptRoot "..\..\dist\publish\CampusNetAuth.exe")
    )
    $Exe = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $Exe -or -not (Test-Path $Exe)) {
    Write-Host "[FAIL] 找不到 CampusNetAuth.exe，请用 -Exe 指定" -ForegroundColor Red
    exit 1
}
$Exe = (Resolve-Path $Exe).Path

Info "目标程序：$Exe"
Info "版本：$(& $Exe --version)"

$preRun = ReadRunValue
$preService = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue

if ($preService) {
    Write-Host "[FAIL] 本机已安装 $ServiceName（$($preService.Status)）。" -ForegroundColor Red
    Write-Host "       为避免覆盖/删除已有服务与凭据，本脚本拒绝继续。" -ForegroundColor Red
    Write-Host "       如需重装：& '$Exe' service uninstall 之后再跑。" -ForegroundColor Red
    exit 1
}

Write-Host "      安装前：Run 键=$(if($preRun){'有'}else{'无'})，服务=未安装"

$installedByMe = $false
$keep = $false

try {
    # ---------- 安装 ----------
    Info "安装服务（写 ProgramData、注册服务、移除登录自启）…"
    & $Exe service install
    if ($LASTEXITCODE -ne 0) { Fail "service install 返回 $LASTEXITCODE" }
    $installedByMe = $true

    $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if (-not $svc) { Fail "安装后服务不存在" }
    Ok "服务已注册：$($svc.Status)"

    $startType = (Get-CimInstance Win32_Service -Filter "Name='$ServiceName'").StartMode
    if ($startType -ne "Auto") { Fail "启动类型不是 Auto，实际：$startType" }
    Ok "启动类型：Auto"

    if (ReadRunValue) { Fail "安装后 Run 键仍在：$(ReadRunValue)" }
    Ok "登录自启已移除（改由服务托管）"

    if (-not (Test-Path $DataDir)) { Fail "数据目录不存在：$DataDir" }
    Ok "数据目录：$DataDir"

    $status = & $Exe service status
    Write-Host ($status -join "`n")
    if (($status -join "`n") -notmatch "已安装\s*:\s*是") { Fail "service status 未报告已安装" }
    if (($status -join "`n") -notmatch "运行中\s*:\s*是") { Fail "service status 未报告运行中" }
    Ok "service status 自检通过"

    # ---------- 单例仲裁 ----------
    Info "验证单例：启动一个用户态守护，它应当在 5 秒内自行退出…"
    $logPath = Join-Path $env:APPDATA "CampusNetAuth\campusnet.log"
    $p = Start-Process -FilePath $Exe -ArgumentList "daemon" -PassThru -WindowStyle Hidden
    if (-not $p.WaitForExit(5000)) {
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        Fail "用户态守护 5 秒内没有退出（服务已托管时应立即退出）"
    }
    Ok "用户态守护已退出（退出码 $($p.ExitCode)）"

    if (Test-Path $logPath) {
        $tail = Get-Content $logPath -Tail 40 -Encoding UTF8
        if (($tail -join "`n") -match "系统服务.*托管") { Ok "日志确认：检测到服务托管" }
        else { Warn "日志里没找到'系统服务托管'的说明，请人工看一眼 $logPath" }
    }

    if ($KeepService) {
        $keep = $true
        Write-Host ""
        Write-Host "服务已保留，接下来请做锁屏测试：" -ForegroundColor Cyan
        Write-Host "  1. 重启电脑，停在锁屏界面不要登录" -ForegroundColor Cyan
        Write-Host "  2. 等 1-2 分钟，然后登录" -ForegroundColor Cyan
        Write-Host "  3. 打开界面 →「开机认证」页，看'最近认证'时间是否早于你的登录时间" -ForegroundColor Cyan
        Write-Host "  4. 测完务必清理：" -ForegroundColor Cyan
        Write-Host "     & '$Exe' service uninstall" -ForegroundColor Cyan
        Write-Host "     （它会删服务、删机器级凭据、恢复登录自启）" -ForegroundColor Cyan
    }
}
catch {
    Write-Host "[FAIL] $($_.Exception.Message)" -ForegroundColor Red
    if ($installedByMe -and -not $keep) {
        Warn "回滚：卸载本次安装的服务并恢复自启…"
        & $Exe service uninstall 2>&1 | Out-Host
        if ($preRun -and -not (ReadRunValue)) {
            New-ItemProperty -Path $RunKey -Name $RunValue -Value $preRun -PropertyType String -Force | Out-Null
            Warn "已按原值恢复登录自启"
        }
    }
    exit 1
}

if ($keep) { exit 0 }

# ---------- 卸载 ----------
try {
    Info "卸载服务（恢复登录自启）…"
    & $Exe service uninstall
    if ($LASTEXITCODE -ne 0) { Fail "service uninstall 返回 $LASTEXITCODE" }

    $still = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($still) { Fail "卸载后服务仍存在：$($still.Status)" }
    Ok "服务已删除"

    if (-not (ReadRunValue)) { Fail "卸载后 Run 键未恢复（登录将不会自启）" }
    Ok "登录自启已恢复：$(ReadRunValue)"

    $cfg = Join-Path $env:APPDATA "CampusNetAuth\config.json"
    if (Test-Path $cfg) {
        $mode = (Get-Content $cfg -Raw -Encoding UTF8 | ConvertFrom-Json).service_mode
        if ($mode -ne "off") { Fail "config.service_mode 未回到 off，实际：$mode" }
        Ok "配置已回到 service_mode=off"
    }
}
catch {
    Write-Host "[FAIL] 卸载阶段：$($_.Exception.Message)" -ForegroundColor Red
    exit 1
}

Write-Host ""
Write-Host "全部通过。" -ForegroundColor Green
