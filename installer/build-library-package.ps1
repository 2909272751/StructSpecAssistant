# ============================================================================
# 结构规范助手 - 规范库伴随安装包构建入口（可重复运行）
# ----------------------------------------------------------------------------
# 用途：
#   为 1.0.0 同一 GitHub Release 构建「规范库伴随安装器」：
#     StructSpecAssistant-Library-Setup-<版本>-win-x64.exe
#   数据包安装到 %LOCALAPPDATA%\StructSpecAssistant\Library，
#   主程序自动识别该目录，用户无需填写路径或重新导入 CHM。
#
# 用法示例（-SourceLibrary 必填；本文件不内置任何用户绝对路径作为默认值）：
#   powershell -ExecutionPolicy Bypass -File .\installer\build-library-package.ps1 `
#     -SourceLibrary "C:\Users\Lenovo\AppData\Local\StructSpecAssistant\Library.v2.r2.building-b6d368592ac34552bbfc1d6b307eaf30"
#
# 可选参数：
#   -Version        数据包版本，默认 1.0.0（不提升应用版本号）。
#   -SkipCompile    仅执行源库验证与 staging，不调用 Inno Setup 编译
#                   （用于预检/验证 staging 内容）。
#
# 前置条件：
#   - Inno Setup 6（ISCC.exe）。未安装时给出明确中文提示后退出，
#     不会自行下载或安装任何外部软件。
#
# 产物：
#   artifacts\library-staging\Library\       （白名单 staging，含 library-package.json）
#   artifacts\library-installer\StructSpecAssistant-Library-Setup-<版本>-win-x64.exe
#
# 打包白名单（仅复制运行时所需）：
#   library.sqlite、manifest.json、manifest.v2.json、content\、reader-cache\
# 不复制：evidence.v2.sqlite、备份 SQLite、WAL/SHM、恢复目录、reader-cache-smoke、
#         日志、trace、队列、CHM、提取缓存、AI 设置/凭据、.tools 等一切非白名单内容。
# ============================================================================

[CmdletBinding()]
param(
    [string]$SourceLibrary,
    [string]$Version = '1.0.0',
    [switch]$SkipCompile
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$stagingRoot = Join-Path $root 'artifacts\library-staging'
$stagingLib = Join-Path $stagingRoot 'Library'
$installerOut = Join-Path $root 'artifacts\library-installer'
$issPath = Join-Path $PSScriptRoot 'structspecassistant-library.iss'

$whitelist = @('library.sqlite', 'manifest.json', 'manifest.v2.json', 'content', 'reader-cache')

Write-Host ''
Write-Host '=== 结构规范助手 规范库伴随安装包构建入口 ===' -ForegroundColor Cyan

# 1) 校验 -SourceLibrary（默认值不得写入用户绝对路径）
if (-not $SourceLibrary) {
    Write-Host ''
    Write-Host '错误：未指定源规范库目录（-SourceLibrary 为必填参数）。' -ForegroundColor Red
    Write-Host '用法示例：' -ForegroundColor Yellow
    Write-Host '  powershell -ExecutionPolicy Bypass -File .\installer\build-library-package.ps1 -SourceLibrary "C:\Users\Lenovo\AppData\Local\StructSpecAssistant\Library.v2.r2.building-b6d368592ac34552bbfc1d6b307eaf30"' -ForegroundColor Yellow
    Write-Host '（示例路径为当前 1.0.0 正式 V2 库目录；脚本不内置任何用户绝对路径。）' -ForegroundColor Yellow
    exit 1
}
if (-not (Test-Path -LiteralPath $SourceLibrary)) {
    Write-Host ''
    Write-Host ("错误：源库目录不存在：{0}" -f $SourceLibrary) -ForegroundColor Red
    exit 1
}

# 2) 先验证源库：manifest ready / ContentComplete 且证据队列为零，否则停止
$manifest1Path = Join-Path $SourceLibrary 'manifest.json'
$manifest2Path = Join-Path $SourceLibrary 'manifest.v2.json'
foreach ($required in @($manifest1Path, $manifest2Path, (Join-Path $SourceLibrary 'library.sqlite'), (Join-Path $SourceLibrary 'content'), (Join-Path $SourceLibrary 'reader-cache'))) {
    if (-not (Test-Path -LiteralPath $required)) {
        Write-Host ''
        Write-Host ("错误：源 V2 库缺少必需运行时载荷：{0}" -f $required) -ForegroundColor Red
        Write-Host '已停止，不会选用不完整库进行打包。' -ForegroundColor Yellow
        exit 1
    }
}

$m1 = Get-Content -LiteralPath $manifest1Path -Raw -Encoding UTF8 | ConvertFrom-Json
$m2 = Get-Content -LiteralPath $manifest2Path -Raw -Encoding UTF8 | ConvertFrom-Json
$ev = $m2.Evidence

$manifestOk = ($m1.state -eq 'ready') -and ($m2.State -eq 'ready') -and ($m2.ContentComplete -eq $true) `
    -and ($ev.PendingLocal -eq 0) -and ($ev.PendingReview -eq 0) `
    -and ($ev.MissingSource -eq 0) -and ($ev.HumanReviewRequired -eq 0)

if (-not $manifestOk) {
    Write-Host ''
    Write-Host '错误：源 V2 库未达到 ready / ContentComplete，或证据队列不为零。' -ForegroundColor Red
    Write-Host ("  manifest.state={0}  v2.State={1}  ContentComplete={2}" -f $m1.state, $m2.State, $m2.ContentComplete) -ForegroundColor Red
    Write-Host ("  Evidence: PendingLocal={0}  PendingReview={1}  MissingSource={2}  HumanReviewRequired={3}" -f $ev.PendingLocal, $ev.PendingReview, $ev.MissingSource, $ev.HumanReviewRequired) -ForegroundColor Red
    Write-Host '已停止，不得选用旧 Library 或任一不完整库。' -ForegroundColor Yellow
    exit 1
}
Write-Host ''
Write-Host ('源库验证通过：state={0} / ContentComplete={1}，证据队列全零。' -f $m1.state, $m2.ContentComplete) -ForegroundColor Green
Write-Host ('来源：{0}' -f $SourceLibrary) -ForegroundColor DarkGray

# 3) 清理并重新建立 staging（仅白名单）
Write-Host ''
Write-Host '[1/2] 清理并重建 staging ...' -ForegroundColor Cyan
if (Test-Path -LiteralPath $stagingRoot) { Remove-Item -LiteralPath $stagingRoot -Recurse -Force }
New-Item -ItemType Directory -Path $stagingLib -Force | Out-Null

foreach ($item in $whitelist) {
    $src = Join-Path $SourceLibrary $item
    $dst = Join-Path $stagingLib $item
    Copy-Item -LiteralPath $src -Destination $dst -Recurse -Force
}
Write-Host ('staging：{0}' -f $stagingLib) -ForegroundColor Green

# 4) 为每个顶层载荷生成 SHA-256 / 大小记录，并写出 library-package.json
Write-Host ''
Write-Host '[2/2] 生成 library-package.json（文件清单与 SHA-256）...' -ForegroundColor Cyan

$payloads = @()
foreach ($item in $whitelist) {
    $dst = Join-Path $stagingLib $item
    $isDir = (Get-Item -LiteralPath $dst).PSIsContainer
    if (-not $isDir) {
        $hash = (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash.ToLowerInvariant()
        $payloads += @{
            name = $item
            kind = 'file'
            sizeBytes = (Get-Item -LiteralPath $dst).Length
            sha256 = $hash
        }
        continue
    }
    $files = @(Get-ChildItem -LiteralPath $dst -Recurse -File)
    $sizeBytes = ($files | Measure-Object -Property Length -Sum).Sum
    $fileLines = @($files | ForEach-Object {
        $rel = $_.FullName.Substring($dst.Length + 1).Replace('\', '/')
        $h = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        '{0}|{1}|{2}' -f $rel, $_.Length, $h
    } | Sort-Object)
    $agg = [System.Text.Encoding]::UTF8.GetBytes(($fileLines -join "`n"))
    $aggHash = (Get-FileHash -InputStream ([System.IO.MemoryStream]::new($agg)) -Algorithm SHA256).Hash.ToLowerInvariant()
    $payloads += @{
        name = $item
        kind = 'directory'
        fileCount = $files.Count
        sizeBytes = $sizeBytes
        sha256 = $aggHash
        files = $fileLines
    }
}

$package = @{
    package = 'StructSpecAssistant-Library'
    version = $Version
    generatedUtc = (Get-Date).ToUniversalTime().ToString('o')
    source = @{
        libraryPath = $SourceLibrary
        manifestSummary = @{
            state = $m1.state
            v2State = $m2.State
            contentComplete = $m2.ContentComplete
            pagesProcessed = $m2.PagesProcessed
            clausesImported = $m2.ClausesImported
            tablesImported = $m1.TablesImported
            figuresImported = $m1.FiguresImported
            evidence = @{
                artifacts = $ev.Artifacts
                verified = $ev.Verified
                candidates = $ev.Candidates
                diagrams = $ev.Diagrams
                pendingLocal = $ev.PendingLocal
                pendingReview = $ev.PendingReview
                missingSource = $ev.MissingSource
                humanReviewRequired = $ev.HumanReviewRequired
            }
        }
    }
    files = $payloads
} | ConvertTo-Json -Depth 12

$packageJsonPath = Join-Path $stagingLib 'library-package.json'
[System.IO.File]::WriteAllText($packageJsonPath, $package, (New-Object System.Text.UTF8Encoding($false)))
Write-Host ('library-package.json 已写出：{0}' -f $packageJsonPath) -ForegroundColor Green

if ($SkipCompile) {
    Write-Host ''
    Write-Host '已按 -SkipCompile 跳过 Inno Setup 编译（仅完成源库验证与 staging）。' -ForegroundColor Yellow
    exit 0
}

# 5) 探测 Inno Setup 6 并编译库安装器
$isccCandidates = @(
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 5\ISCC.exe')
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $isccCandidates) {
    Write-Host ''
    Write-Host '错误：未检测到 Inno Setup 6（ISCC.exe）。' -ForegroundColor Red
    Write-Host '编译规范库安装包需要 Inno Setup 6。请手动下载并安装（保持默认组件勾选）：' -ForegroundColor Yellow
    Write-Host '  https://jrsoftware.org/isinfo.php' -ForegroundColor Yellow
    Write-Host '安装完成后重新运行本脚本即可；本脚本不会下载或安装任何外部软件。' -ForegroundColor Yellow
    exit 1
}
Write-Host ('使用 Inno Setup：{0}' -f $isccCandidates) -ForegroundColor Green

New-Item -ItemType Directory -Path $installerOut -Force | Out-Null
& $isccCandidates $issPath "/DAppVersion=$Version" "/O$installerOut"
if ($LASTEXITCODE -ne 0) {
    Write-Host '规范库安装器编译失败。' -ForegroundColor Red
    exit $LASTEXITCODE
}

$libExe = Join-Path $installerOut "StructSpecAssistant-Library-Setup-$Version-win-x64.exe"
Write-Host ''
Write-Host ('完成：{0}' -f $libExe) -ForegroundColor Green
