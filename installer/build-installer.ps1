# ============================================================================
# 结构规范助手 - 安装器构建入口（可重复运行）
# ----------------------------------------------------------------------------
# 用法：
#   powershell -ExecutionPolicy Bypass -File .\installer\build-installer.ps1
#   powershell -ExecutionPolicy Bypass -File .\installer\build-installer.ps1 -Version 1.0.0
#
# 前置条件：
#   - .NET SDK 8（dotnet 在 PATH 中）
#   - Inno Setup 6（ISCC.exe）。若未安装，本脚本会给出中文提示后退出，
#     不会自行下载或安装任何外部软件。
#
# 产物：
#   artifacts\publish\win-x64\                     （自包含发布输出）
#   artifacts\installer\StructSpecAssistant-Setup-<版本>-win-x64.exe
# ============================================================================

[CmdletBinding()]
param(
    [string]$Version
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$appCsproj = Join-Path $root 'src\StructSpecAssistant.App\StructSpecAssistant.App.csproj'
$issPath = Join-Path $PSScriptRoot 'structspecassistant-setup.iss'
$publishOut = Join-Path $root 'artifacts\publish\win-x64'
$installerOut = Join-Path $root 'artifacts\installer'

Write-Host '=== 结构规范助手 安装器构建入口 ===' -ForegroundColor Cyan

# 1) 版本号：优先使用 -Version 参数，否则从 App csproj 的 <Version> 读取
if (-not $Version) {
    $m = Select-String -Path $appCsproj -Pattern '<Version>([^<]+)</Version>'
    if ($m) { $Version = $m.Matches[0].Groups[1].Value }
}
if (-not $Version) { $Version = '1.0.0' }
Write-Host ("目标版本：{0}" -f $Version) -ForegroundColor Green

# 2) 检查 .NET SDK
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) {
    Write-Host ''
    Write-Host '错误：未检测到 .NET SDK 8（dotnet 命令不可用）。' -ForegroundColor Red
    Write-Host '请先安装 .NET SDK 8：https://dotnet.microsoft.com/download/dotnet/8.0' -ForegroundColor Yellow
    Write-Host '本脚本不会自动安装任何外部软件。' -ForegroundColor Yellow
    exit 1
}

# 3) 查找 Inno Setup 6 的 ISCC.exe（常见安装位置）
$isccCandidates = @(
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 5\ISCC.exe')
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $isccCandidates) {
    Write-Host ''
    Write-Host '错误：未检测到 Inno Setup 6（ISCC.exe）。' -ForegroundColor Red
    Write-Host '构建安装包需要 Inno Setup 6。请手动下载并安装（保持默认组件勾选）：' -ForegroundColor Yellow
    Write-Host '  https://jrsoftware.org/isinfo.php' -ForegroundColor Yellow
    Write-Host '安装完成后重新运行本脚本即可；本脚本不会下载或安装任何外部软件。' -ForegroundColor Yellow
    exit 1
}
Write-Host ("使用 Inno Setup：{0}" -f $isccCandidates) -ForegroundColor Green

# 4) 生成自包含发布输出（含图标与离线资源，不依赖本机 .NET 运行时）
Write-Host ''
Write-Host '[1/2] dotnet publish -c Release -r win-x64 --self-contained true ...' -ForegroundColor Cyan
& dotnet publish $appCsproj -c Release -r win-x64 --self-contained true --no-restore -p:NuGetAudit=false -o $publishOut
if ($LASTEXITCODE -ne 0) { Write-Host 'publish 失败。' -ForegroundColor Red; exit $LASTEXITCODE }

# 5) 编译安装器
Write-Host ''
Write-Host '[2/2] 编译安装器（ISCC）...' -ForegroundColor Cyan
& $isccCandidates $issPath "/DAppVersion=$Version" "/O$installerOut"
if ($LASTEXITCODE -ne 0) { Write-Host '安装器编译失败。' -ForegroundColor Red; exit $LASTEXITCODE }

$setupExe = Join-Path $installerOut "StructSpecAssistant-Setup-$Version-win-x64.exe"
Write-Host ''
Write-Host ('完成：{0}' -f $setupExe) -ForegroundColor Green
