#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$InstallDir = 'D:\TETRA',
    [switch]$SkipBuild,
    [switch]$NoStop,
    [switch]$Launch,
    [switch]$RunTests,
    [switch]$PackZip,
    [switch]$SelfContained
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$desktopDir = $PSScriptRoot
$repoRoot = (Resolve-Path (Join-Path $desktopDir '..\..')).ProviderPath
$protoDir = (Resolve-Path (Join-Path $desktopDir '..\tetra-prototype')).ProviderPath
$testsProj = Join-Path $desktopDir '..\tetra-desktop.Tests\TETRA.Tests.csproj'
$publishDir = Join-Path $desktopDir 'publish'

[xml]$csprojXml = Get-Content -LiteralPath (Join-Path $desktopDir 'TETRA.csproj') -Raw -Encoding UTF8
$appVersion = ($csprojXml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1).Trim()
if ([string]::IsNullOrWhiteSpace($appVersion)) { $appVersion = '0.0.0' }

if ($RunTests -and (Test-Path -LiteralPath $testsProj)) {
    Write-Host '=== 运行单元测试 (TETRA.Tests) ===' -ForegroundColor Cyan
    & dotnet run --project $testsProj -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw "单元测试失败 (exit=$LASTEXITCODE)" }
}

if (-not $SkipBuild) {
    Write-Host '=== 1/3 构建前端（原型 + 桌面 WebView2 单文件）===' -ForegroundColor Cyan
    Push-Location $protoDir
    try {
        & node '.\build.cjs'
        if ($LASTEXITCODE -ne 0) { throw "原型构建失败 (exit=$LASTEXITCODE)" }
    } finally { Pop-Location }

    Push-Location $desktopDir
    try {
        & node '.\build.cjs'
        if ($LASTEXITCODE -ne 0) { throw "桌面前端构建失败 (exit=$LASTEXITCODE)" }
    } finally { Pop-Location }

    Write-Host "=== 2/3 发布 .NET 桌面程序 (Release$(if ($SelfContained) { ' · SelfContained' } else { '' })) ===" -ForegroundColor Cyan
    if (Test-Path -LiteralPath $publishDir) {
        Remove-Item -LiteralPath $publishDir -Recurse -Force
    }
    Push-Location $desktopDir
    try {
        $pubArgs = @('publish', '.\TETRA.csproj', '-c', 'Release', '-o', $publishDir, '--nologo')
        if ($SelfContained) {
            $pubArgs += @('--self-contained', 'true', '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true')
        }
        & dotnet @pubArgs
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败 (exit=$LASTEXITCODE)" }
    } finally { Pop-Location }
}

$pubExe = Join-Path $publishDir 'TETRA.exe'
$pubUi = Join-Path $publishDir 'ui\index.html'
if (-not (Test-Path -LiteralPath $pubExe) -or -not (Test-Path -LiteralPath $pubUi)) {
    throw "发布目录缺少关键产物：$publishDir"
}

Write-Host "=== 3/3 安全部署到 $InstallDir（保留 data\ 用户数据）===" -ForegroundColor Cyan
New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $InstallDir 'ui') -Force | Out-Null

# 检查并安全关闭运行中的 TETRA 进程，避免文件锁导致更新不完整
$running = @(Get-Process -Name 'TETRA' -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    if ($NoStop) {
        throw "检测到正在运行的 TETRA 进程 (PID: $(($running | Select-Object -ExpandProperty Id) -join ', '))，请先关闭后重试。"
    }
    Write-Host "正在关闭运行中的 TETRA 进程 (PID: $(($running | Select-Object -ExpandProperty Id) -join ', '))..." -ForegroundColor Yellow
    foreach ($proc in $running) {
        try { [void]$proc.CloseMainWindow() } catch { }
    }
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $deadline) {
        $alive = @(Get-Process -Name 'TETRA' -ErrorAction SilentlyContinue)
        if ($alive.Count -eq 0) { break }
        Start-Sleep -Milliseconds 150
    }
    $stillRunning = @(Get-Process -Name 'TETRA' -ErrorAction SilentlyContinue)
    if ($stillRunning.Count -gt 0) {
        $stillRunning | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 400
    }
    if (@(Get-Process -Name 'TETRA' -ErrorAction SilentlyContinue).Count -gt 0) {
        throw '无法关闭运行中的 TETRA 进程，部署已中止。'
    }
}

# 备份当前已安装的核心文件到 .bak（用于一键回滚，绝不触碰 data\）
$backupDir = Join-Path $InstallDir '.bak'
if (Test-Path -LiteralPath $backupDir) {
    Remove-Item -LiteralPath $backupDir -Recurse -Force
}
New-Item -ItemType Directory -Path (Join-Path $backupDir 'ui') -Force | Out-Null
foreach ($name in @('TETRA.exe', 'TETRA.dll', 'TETRA.deps.json', 'TETRA.runtimeconfig.json', 'TETRA.ico')) {
    $src = Join-Path $InstallDir $name
    if (Test-Path -LiteralPath $src -PathType Leaf) {
        Copy-Item -LiteralPath $src -Destination (Join-Path $backupDir $name) -Force
    }
}
$installedUi = Join-Path $InstallDir 'ui\index.html'
if (Test-Path -LiteralPath $installedUi -PathType Leaf) {
    Copy-Item -LiteralPath $installedUi -Destination (Join-Path $backupDir 'ui\index.html') -Force
}

# 复制最新 Release 产物到安装目录
Get-ChildItem -LiteralPath $publishDir -File | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $InstallDir $_.Name) -Force
}
Copy-Item -LiteralPath $pubUi -Destination $installedUi -Force
$pubAssetsDir = Join-Path $publishDir 'ui\assets'
if (Test-Path -LiteralPath $pubAssetsDir -PathType Container) {
    $installedAssetsDir = Join-Path $InstallDir 'ui\assets'
    New-Item -ItemType Directory -Path $installedAssetsDir -Force | Out-Null
    Get-ChildItem -LiteralPath $pubAssetsDir -File | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $installedAssetsDir $_.Name) -Force
    }
}

# 清理历史挂起的 *.new 暂存文件
$staged = @(
    Get-ChildItem -LiteralPath $InstallDir -File -Filter '*.new' -ErrorAction SilentlyContinue
    Get-ChildItem -LiteralPath (Join-Path $InstallDir 'ui') -File -Filter '*.new' -ErrorAction SilentlyContinue
)
foreach ($item in $staged) {
    Remove-Item -LiteralPath $item.FullName -Force
    Write-Host "已清理旧挂起文件: $($item.FullName)" -ForegroundColor DarkGray
}

$exeVer = (Get-Item (Join-Path $InstallDir 'TETRA.exe')).VersionInfo.ProductVersion
$installedDll = Join-Path $InstallDir 'TETRA.dll'
$dllVer = if (Test-Path -LiteralPath $installedDll) { (Get-Item $installedDll).VersionInfo.ProductVersion } else { '(SingleFile 内嵌)' }
$uiSizeKB = [math]::Round((Get-Item $installedUi).Length / 1KB, 1)
$protoSizeKB = [math]::Round((Get-Item (Join-Path $protoDir 'TETRA-Prototype.html')).Length / 1KB, 1)

Write-Host ''
Write-Host "部署完成！备份已保存至 $backupDir" -ForegroundColor Green
Write-Host "  TETRA.exe 版本 : $exeVer"
Write-Host "  TETRA.dll 版本 : $dllVer"
Write-Host "  原型 HTML 体积  : $protoSizeKB KB"
Write-Host "  桌面 UI 体积    : $uiSizeKB KB"

if ($PackZip) {
    $outDir = Join-Path $repoRoot 'outputs'
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    $suffix = if ($SelfContained) { '-standalone' } else { '' }
    $zipPath = Join-Path $outDir "TETRA-Windows-$appVersion$suffix.zip"
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $zipPath -CompressionLevel Optimal
    $shaAlg = [System.Security.Cryptography.SHA256]::Create()
    try {
        $fs = [IO.File]::OpenRead($zipPath)
        try { $hash = ([BitConverter]::ToString($shaAlg.ComputeHash($fs)) -replace '-', '').ToLowerInvariant() }
        finally { $fs.Dispose() }
    } finally { $shaAlg.Dispose() }
    $shaPath = "$zipPath.sha256"
    [IO.File]::WriteAllText($shaPath, "$hash  $(Split-Path -Leaf $zipPath)`n", [System.Text.UTF8Encoding]::new($false))
    $zipKB = [math]::Round((Get-Item $zipPath).Length / 1KB, 1)
    Write-Host "  发布包已生成    : $zipPath ($zipKB KB, SHA256=$($hash.Substring(0,12))...)" -ForegroundColor Green
}

if ($Launch) {
    Start-Process -FilePath (Join-Path $InstallDir 'TETRA.exe') -WorkingDirectory $InstallDir
}
