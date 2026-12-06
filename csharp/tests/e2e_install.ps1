# E2E: install then uninstall a Velopack package in an isolated location.
#
# The real installation is never touched: this script packs a throwaway build with a
# distinct packId ("CampusNetAuthE2E") and packTitle, so its uninstall key and shortcut
# names cannot collide with the shipped app. The app is started with --no-launch, so no
# autostart Run value is created either.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File csharp/tests/e2e_install.ps1
#   ... -Version 1.0.6        # label the throwaway package
#   ... -KeepInstall          # stop after install (inspect manually, clean up yourself)
#
# Prereq: csharp/dist/publish must exist (dotnet publish output). Build it with
#   dotnet publish csharp/src/CampusNetAuth.App -c Release -r win-x64 --self-contained -o csharp/dist/publish
param(
    [string]$Version = "1.0.6",
    [switch]$KeepInstall
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$csharp = Split-Path -Parent $here
$dotnetRoot = Join-Path $env:USERPROFILE ".dotnet"
$vpk = Join-Path $dotnetRoot "tools\vpk.exe"
$dotnet = Join-Path $dotnetRoot "dotnet.exe"

# vpk targets .NET 10; point it at the user-local SDK or it picks up Program Files\dotnet
$env:DOTNET_ROOT = $dotnetRoot
$env:PATH = "$dotnetRoot;$dotnetRoot\tools;$env:PATH"

$publish = Join-Path $csharp "dist\publish"
$out = Join-Path $env:TEMP "cna_e2e_pack"
$inst = Join-Path $env:TEMP "cna_e2e_install"
$keyPath = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\CampusNetAuthE2E"
$title = "CampusNetAuth E2E"

function Assert($cond, $what) {
    if (-not $cond) { throw "ASSERT FAILED: $what" }
    Write-Host "  [ok] $what"
}

if (-not (Test-Path (Join-Path $publish "CampusNetAuth.exe"))) {
    throw "publish dir missing: $publish (run dotnet publish first)"
}
if (-not (Test-Path $vpk)) { throw "vpk not found: $vpk" }
if (Test-Path $keyPath) {
    throw "CampusNetAuthE2E is already installed (uninstall it first: Update.exe --uninstall)"
}

# --- pack an isolated build -------------------------------------------------
Write-Host "1/4 packing isolated package ($title $Version) ..."
foreach ($d in @($out, $inst)) {
    if (Test-Path $d) { Remove-Item -LiteralPath $d -Recurse -Force }
}
New-Item -ItemType Directory -Path $out | Out-Null

& $vpk pack --packId CampusNetAuthE2E --packVersion $Version --packTitle $title `
    --packAuthors "Origin-XiChen" --mainExe CampusNetAuth.exe --packDir $publish `
    --runtime win-x64 --instLocation PerUser `
    --icon (Join-Path $csharp "assets\app.ico") `
    --splashImage (Join-Path $csharp "assets\splash.png") `
    --outputDir $out | Out-Null
if ($LASTEXITCODE -ne 0) { throw "vpk pack failed (exit $LASTEXITCODE)" }

# --- install silently -------------------------------------------------------
Write-Host "2/4 installing to $inst ..."
$setup = Join-Path $out "CampusNetAuthE2E-win-Setup.exe"
& $setup --silent --installto $inst | Out-Null
if ($LASTEXITCODE -ne 0) { throw "installer failed (exit $LASTEXITCODE)" }
Start-Sleep -Seconds 3

Assert (Test-Path (Join-Path $inst "current\CampusNetAuth.exe")) "current\CampusNetAuth.exe installed"
Assert (Test-Path (Join-Path $inst "Update.exe")) "Update.exe present"
Assert (Test-Path (Join-Path $inst "packages")) "packages cache present"
Assert (Test-Path $keyPath) "uninstall registry key created"
$reg = Get-ItemProperty $keyPath
Assert ($reg.DisplayName -eq $title) "DisplayName = $title"
Assert ($reg.DisplayVersion -eq $Version) "DisplayVersion = $Version"
Assert ($reg.QuietUninstallString -like "*Update.exe*--uninstall*") "QuietUninstallString targets Update.exe"

$desk = [Environment]::GetFolderPath("Desktop")
$startMenu = [Environment]::GetFolderPath("Programs")
$deskLnk = Join-Path $desk "$title.lnk"
$startLnk = Join-Path $startMenu "$title.lnk"
Assert (Test-Path $deskLnk) "desktop shortcut created"
Assert (Test-Path $startLnk) "start menu shortcut created"

# The throwaway build is never launched, so it must not register an autostart value.
$run = Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
$e2eRun = $run.PSObject.Properties | Where-Object { $_.Name -like "*E2E*" }
Assert ($null -eq $e2eRun) "no autostart value created"

if ($KeepInstall) {
    Write-Host "Stopped after install (-KeepInstall). Clean up with:"
    Write-Host "  & '$inst\Update.exe' --uninstall --silent"
    exit 0
}

# --- uninstall silently -----------------------------------------------------
Write-Host "3/4 uninstalling ..."
& (Join-Path $inst "Update.exe") --uninstall --silent | Out-Null
if ($LASTEXITCODE -ne 0) { throw "uninstall failed (exit $LASTEXITCODE)" }
Start-Sleep -Seconds 4

Assert (-not (Test-Path $inst)) "install directory removed"
Assert (-not (Test-Path $keyPath)) "uninstall registry key removed"
Assert (-not (Test-Path $deskLnk)) "desktop shortcut removed"
Assert (-not (Test-Path $startLnk)) "start menu shortcut removed"

# --- report -----------------------------------------------------------------
Write-Host "4/4 checking the real installation was left alone ..."
$realKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\CampusNetAuth"
if (Test-Path $realKey) {
    $real = Get-ItemProperty $realKey
    Write-Host "  real install: $($real.DisplayName) $($real.DisplayVersion) @ $($real.InstallLocation)"
    Assert ($real.DisplayVersion -ne $Version -or $real.InstallLocation -notlike "*cna_e2e*") `
        "real install entry still points at its own location"
}
Remove-Item -LiteralPath $out -Recurse -Force
Write-Host "PASS: install + uninstall E2E complete."
