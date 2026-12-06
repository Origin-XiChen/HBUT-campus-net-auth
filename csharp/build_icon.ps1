# Regenerate app icon assets from assets/icon.html (code-drawn, no watermark).
# Everything is C#: IconRenderer renders the HTML to PNG, then exports ico/png/splash.
# Usage: powershell -ExecutionPolicy Bypass -File build_icon.ps1
$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$dotnetRoot = Join-Path $env:USERPROFILE ".dotnet"
$env:PATH = "$dotnetRoot;$env:PATH"
$env:DOTNET_ROOT = $dotnetRoot
$dotnet = Join-Path $dotnetRoot "dotnet.exe"
$proj = Join-Path $here "tools\IconRenderer"

& $dotnet run --project $proj -- `
    (Join-Path $here "assets\icon.html") (Join-Path $here "assets\icon-render.png") 1024
if ($LASTEXITCODE -ne 0) { throw "icon render failed (exit $LASTEXITCODE)" }

& $dotnet run --project $proj -- --assets (Join-Path $here "assets")
if ($LASTEXITCODE -ne 0) { throw "asset export failed (exit $LASTEXITCODE)" }

Write-Host "Icon assets regenerated (app.ico / app-1024.png / app-256.png / splash.png)"
