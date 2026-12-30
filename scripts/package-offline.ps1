param(
    [string]$Configuration = "Release",
    [string]$Version = "1.0.1",
    [string]$RhinoInstallDir = "D:\Programs\Rhino 8",
    # 覆盖部署到稳定的平铺目录（不经过 yak 多版本目录），见 README「覆盖更新」
    [switch]$Install,
    # 已确认 Rhino 已关闭时使用
    [switch]$Force
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$pluginProj = Join-Path $root "src\RhinoAgent.Plugin\RhinoAgent.Plugin.csproj"
$distRoot = Join-Path $root "dist"
$pkgDir = Join-Path $distRoot "RhinoAgent"

if ($Install -and -not $Force) {
    $rhino = Get-Process -Name "Rhino" -ErrorAction SilentlyContinue
    if ($rhino) {
        throw "检测到 Rhino 正在运行（PID: $($rhino.Id -join ', ')）。请先完全关闭 Rhino 再执行 -Install，否则文件被占用、覆盖不会生效（确认已关闭可加 -Force）。"
    }
}

Write-Host "[1/4] Building RhinoAgent.Plugin ($Configuration, v$Version)..."
# 把版本号写进程序集（PlugInManager 与面板都会显示），避免总是旧版本号
& dotnet build $pluginProj -c $Configuration -p:Version="$Version" -p:RhinoInstallDir="$RhinoInstallDir"
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed." }

$binDir = Join-Path $root "src\RhinoAgent.Plugin\bin\$Configuration\net8.0-windows"
if (!(Test-Path (Join-Path $binDir "RhinoAgent.rhp"))) {
    throw "RhinoAgent.rhp not found in $binDir"
}

Write-Host "[2/4] Preparing self-contained offline plugin folder..."
if (Test-Path $pkgDir) {
    try {
        Remove-Item $pkgDir -Recurse -Force -ErrorAction Stop
    }
    catch {
        $stamp = Get-Date -Format "yyyyMMdd_HHmmss"
        $pkgDir = Join-Path $distRoot "RhinoAgent_$stamp"
        Write-Warning "dist\RhinoAgent is locked (likely loaded in a running Rhino 8 session). Staging to $pkgDir instead."
    }
}
New-Item -ItemType Directory -Path $pkgDir -Force | Out-Null

# Top-level Default ALC assemblies (RhinoAgent.rhp + RhinoAgent.Contracts.dll only)
Get-ChildItem $binDir -File | Where-Object { $_.Extension -ne ".pdb" } | ForEach-Object {
    Copy-Item $_.FullName -Destination $pkgDir -Force
}

# Loose frontend: the panel loads <plugin>\ui\index.html first (embedded copy is only a fallback)
$uiSrc = Join-Path $binDir "ui"
if (Test-Path $uiSrc) {
    Copy-Item $uiSrc -Destination $pkgDir -Recurse -Force
} else {
    throw "ui\index.html not found in $binDir (check the Content item in RhinoAgent.Plugin.csproj)."
}

# Isolated core\ folder containing RhinoAgent.Core, ModelContextProtocol.Core, and System.Text.Json 10.x
$coreSrc = Join-Path $binDir "core"
if (!(Test-Path (Join-Path $coreSrc "RhinoAgent.Core.dll"))) {
    throw "Isolated core runtime not found in $coreSrc"
}
$coreDst = Join-Path $pkgDir "core"
New-Item -ItemType Directory -Path $coreDst -Force | Out-Null
Get-ChildItem $coreSrc -File | Where-Object { $_.Extension -ne ".pdb" -and $_.Name -ne "RhinoAgent.Contracts.dll" } | ForEach-Object {
    Copy-Item $_.FullName -Destination $coreDst -Force
}

Write-Host "[3/4] Writing manifest.yml..."
$manifest = @"
name: rhino-agent
version: $Version
authors:
  - RhinoAgent
description: Offline-ready Rhino 8 + Grasshopper MCP AI Agent plugin for industrial design and geometric/structural analysis.
keywords:
  - rhino8
  - grasshopper
  - mcp
  - ai
  - agent
"@
Set-Content -Path (Join-Path $pkgDir "manifest.yml") -Value $manifest -Encoding UTF8

$yakExe = Join-Path $RhinoInstallDir "System\Yak.exe"
if (Test-Path $yakExe) {
    Write-Host "[4/4] Building offline .yak package with Yak.exe..."
    Push-Location $pkgDir
    $prevEap = $ErrorActionPreference
    try {
        $ErrorActionPreference = "Continue" # yak 可能输出非致命 WARNING 到 stderr
        & $yakExe build --platform win
        if ($LASTEXITCODE -ne 0) { throw "Yak build failed." }
        Get-ChildItem $pkgDir -Filter "*.yak" | ForEach-Object {
            Move-Item $_.FullName -Destination $distRoot -Force
        }
    }
    finally {
        $ErrorActionPreference = $prevEap
        Pop-Location
    }
}
else {
    Write-Host "[4/4] Yak.exe not found at $yakExe; skipped .yak creation."
}

if ($Install) {
    Write-Host "[Install] Overwriting stable flat plugin folder..."
    $stable = Join-Path $env:APPDATA "McNeel\Rhinoceros\8.0\Plug-ins\RhinoAgent"
    if (Test-Path $stable) {
        Remove-Item $stable -Recurse -Force
    }
    New-Item -ItemType Directory -Path $stable -Force | Out-Null
    Copy-Item (Join-Path $pkgDir "*") -Destination $stable -Recurse -Force

    # 旧 yak 多版本目录（packages\8.0\rhino-agent\<version>）是 Rhino <= 8.31 覆盖更新后仍加载旧版的根因，安装平铺版后移除
    $legacy = Join-Path $env:APPDATA "McNeel\Rhinoceros\packages\8.0\rhino-agent"
    if (Test-Path $legacy) {
        try {
            Remove-Item $legacy -Recurse -Force -ErrorAction Stop
            Write-Host "已移除旧 yak 包目录: $legacy"
        }
        catch {
            Write-Warning "无法移除旧 yak 包目录 $legacy ：$($_.Exception.Message)。请在 Rhino 的 PackageManager 中卸载 rhino-agent。"
        }
    }

    Write-Host ""
    Write-Host "已覆盖部署到稳定目录: $stable"
    Write-Host "首次改用平铺目录：打开 Rhino 8 -> PlugInManager -> 卸载旧的 rhino-agent（若列表仍有）-> 安装 $stable\RhinoAgent.rhp。"
    Write-Host "之后每次更新只需：关闭 Rhino -> 运行本脚本 -Install -> 重新打开 Rhino，新版本立即生效。"
}

Write-Host "Done! Offline staging folder: $pkgDir"
Get-ChildItem $distRoot | Select-Object Name, Length
