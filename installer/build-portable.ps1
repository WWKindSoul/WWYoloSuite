# ============================================================================
# WWYoloSuite 一键构建绿色免安装 ZIP（复用 installer\publish 自包含产物）
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File installer\build-portable.ps1
#   powershell -ExecutionPolicy Bypass -File installer\build-portable.ps1 -Version 2.0.0
#   powershell -ExecutionPolicy Bypass -File installer\build-portable.ps1 -RebuildPublish
#
# 说明：
#   - 默认复用 installer\publish（由 build-installer.ps1 生成的 win-x64 自包含产物）。
#   - -RebuildPublish 会先执行 dotnet publish（自包含 Release）再打包。
#   - 产物：installer\output\WWYoloSuite-$Version-win-x64-portable.zip
#   - ZIP 内顶层文件夹为 WWYoloSuite-$Version-win-x64/，解压即用。
# ============================================================================

[CmdletBinding()]
param(
    [string]$Version = '2.0.0',
    [string]$Configuration = 'Release',
    [switch]$RebuildPublish
)

$ErrorActionPreference = 'Stop'
$root        = Split-Path -Parent $PSScriptRoot          # 仓库根（installer 的上级）
$proj        = Join-Path $root 'WWYoloSuite\WWYoloSuite.csproj'
$publishDir  = Join-Path $PSScriptRoot 'publish'
$outputDir   = Join-Path $PSScriptRoot 'output'
$stagingRoot = Join-Path $PSScriptRoot 'portable'
$folderName  = "WWYoloSuite-$Version-win-x64"
$stageDir    = Join-Path $stagingRoot $folderName
$readmeTpl   = Join-Path $PSScriptRoot 'PortableReadme.txt'
$zipPath     = Join-Path $outputDir "WWYoloSuite-$Version-win-x64-portable.zip"

function Find-DotNet {
    $cmd = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $fallback = 'C:\Program Files\dotnet\dotnet.exe'
    if (Test-Path -LiteralPath $fallback) { return $fallback }
    throw '未找到 dotnet.exe，请安装 .NET SDK 11.0.100。'
}

# 1) 可选：重新 publish（自包含 win-x64）
if ($RebuildPublish) {
    if (-not (Test-Path -LiteralPath $proj)) { throw "找不到项目文件：$proj" }
    Write-Host '==> [1/3] dotnet publish（win-x64，SelfContained=true）...' -ForegroundColor Cyan
    if (Test-Path -LiteralPath $publishDir) { Remove-Item -Recurse -Force $publishDir }
    $dotnet = Find-DotNet
    $dotnetArgs = @(
        'publish', $proj,
        '-c', $Configuration,
        '-r', 'win-x64',
        '-o', $publishDir,
        "-p:Version=$Version",
        '-p:DebugType=none',
        '--self-contained', 'true'
    )
    & $dotnet @dotnetArgs
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish 失败。' }
}

if (-not (Test-Path -LiteralPath (Join-Path $publishDir 'WWYoloSuite.exe'))) {
    throw "未找到 publish 产物：$publishDir\WWYoloSuite.exe。请先运行 build-installer.ps1，或加 -RebuildPublish。"
}

# 2) 准备暂存目录并复制产物
Write-Host '==> [1/3] 复制 publish 到暂存目录 ...' -ForegroundColor Cyan
if (Test-Path -LiteralPath $stagingRoot) { Remove-Item -Recurse -Force $stagingRoot }
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

& robocopy $publishDir $stageDir /E /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "robocopy 复制失败，退出码 $LASTEXITCODE" }

# 3) 放入 ZIP 内使用说明（UTF-8 BOM，保证旧版记事本也能正确显示中文）
if (Test-Path -LiteralPath $readmeTpl) {
    $readmeDest = Join-Path $stageDir '使用说明.txt'
    $readmeText = Get-Content -LiteralPath $readmeTpl -Raw -Encoding UTF8
    [System.IO.File]::WriteAllText($readmeDest, $readmeText, (New-Object System.Text.UTF8Encoding($true)))
    Write-Host '    已写入 使用说明.txt' -ForegroundColor DarkGray
} else {
    Write-Warning "缺少 $readmeTpl，ZIP 内将不含使用说明。"
}

# 4) 压缩（includeBaseDirectory=true，ZIP 内保留顶层文件夹）
Write-Host '==> [2/3] 压缩为 ZIP（Optimal，可能需要一两分钟）...' -ForegroundColor Cyan
if (-not (Test-Path -LiteralPath $outputDir)) { New-Item -ItemType Directory -Path $outputDir -Force | Out-Null }
if (Test-Path -LiteralPath $zipPath) { Remove-Item -Force $zipPath }

Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $stageDir,
    $zipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $true)

# 5) 校验 ZIP 结构
Write-Host '==> [3/3] 校验 ZIP ...' -ForegroundColor Cyan
$zip = Get-Item -LiteralPath $zipPath
$archive = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
try {
    $entryCount = $archive.Entries.Count
    $hasExe = [bool]($archive.Entries | Where-Object { $_.FullName -like "$folderName/WWYoloSuite.exe" })
    $hasReadme = [bool]($archive.Entries | Where-Object { $_.FullName -like "$folderName/使用说明.txt" })
} finally {
    $archive.Dispose()
}

Write-Host ('==> 绿色 ZIP 已生成：{0}（{1:N1} MB，{2} 个条目，主程序={3}，说明={4}）' -f `
    $zip.FullName, ($zip.Length / 1MB), $entryCount, $hasExe, $hasReadme) -ForegroundColor Green

if (-not $hasExe) { throw 'ZIP 内未找到顶层 WWYoloSuite.exe，打包结构异常。' }

# 成功路径显式返回 0（避免最后一个原生程序 robocopy 的成功退出码 1 被外层误判为失败）
exit 0
