# ============================================================================
# WWYoloSuite 一键构建 Windows 安装包（dotnet publish + Inno Setup ISCC）
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
#   powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 -SelfContained:$false
#   powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 -SkipPublish
#
# 说明：
#   - 默认自包含（win-x64），目标机无需安装 .NET；包体较大（约 150MB 级）。
#   - -SelfContained:$false 改为框架依赖，包体小，但目标机需 .NET 11 Desktop Runtime。
#   - 需本机安装 Inno Setup 6（https://jrsoftware.org/isdl.php）。
#   - Python（ultralytics/torch/opencv/onnxruntime）不打包，由应用启动时自动探测。
# ============================================================================

[CmdletBinding()]
param(
    [bool]$SelfContained = $true,
    [switch]$SkipPublish,
    [string]$Configuration = 'Release',
    [string]$Version = '1.0.0'
)

$ErrorActionPreference = 'Stop'
$root        = Split-Path -Parent $PSScriptRoot          # 仓库根（installer 的上级）
$proj        = Join-Path $root 'WWYoloSuite\WWYoloSuite.csproj'
$publishDir  = Join-Path $PSScriptRoot 'publish'
$outputDir   = Join-Path $PSScriptRoot 'output'
$iss         = Join-Path $PSScriptRoot 'WWYoloSuite.iss'

function Find-DotNet {
    $cmd = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $fallback = 'C:\Program Files\dotnet\dotnet.exe'
    if (Test-Path -LiteralPath $fallback) { return $fallback }
    throw '未找到 dotnet.exe，请安装 .NET SDK 11.0.100。'
}

function Find-ISCC {
    $candidates = @(
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe'
    )
    foreach ($c in $candidates) {
        if ($c -and (Test-Path -LiteralPath $c)) { return $c }
    }
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

# 1) dotnet publish
if (-not $SkipPublish) {
    if (-not (Test-Path -LiteralPath $proj)) { throw "找不到项目文件：$proj" }
    Write-Host '==> [1/2] dotnet publish（win-x64，SelfContained=' $SelfContained '）...' -ForegroundColor Cyan
    if (Test-Path -LiteralPath $publishDir) { Remove-Item -Recurse -Force $publishDir }

    $dotnet = Find-DotNet
    $dotnetArgs = @(
        'publish', $proj,
        '-c', $Configuration,
        '-r', 'win-x64',
        '-o', $publishDir,
        "-p:Version=$Version",
        '-p:DebugType=none',
        '--self-contained', ($(if ($SelfContained) { 'true' } else { 'false' }))
    )
    & $dotnet @dotnetArgs
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish 失败。' }
    if (-not (Test-Path -LiteralPath (Join-Path $publishDir 'WWYoloSuite.exe'))) {
        throw 'publish 输出中缺少 WWYoloSuite.exe。'
    }
    Write-Host '    publish 完成：' $publishDir -ForegroundColor Green
} else {
    Write-Host '==> [1/2] 跳过 publish（-SkipPublish）' -ForegroundColor Yellow
}

# 2) Inno Setup 编译
Write-Host '==> [2/2] Inno Setup 编译安装包 ...' -ForegroundColor Cyan
$iscc = Find-ISCC
if (-not $iscc) {
    throw '未找到 Inno Setup 编译器 ISCC.exe。请先安装 Inno Setup 6：https://jrsoftware.org/isdl.php'
}
Write-Host '    ISCC：' $iscc
if (Test-Path -LiteralPath $outputDir) { Remove-Item -Recurse -Force $outputDir }

& $iscc $iss
if ($LASTEXITCODE -ne 0) { throw 'ISCC 编译失败。' }

$setup = Get-ChildItem -Path $outputDir -Filter '*.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
if ($setup) {
    Write-Host ('==> 安装包已生成：{0}（{1:N1} MB）' -f $setup.FullName, ($setup.Length / 1MB)) -ForegroundColor Green
} else {
    Write-Warning 'ISCC 已执行，但 output 目录未找到 setup.exe，请检查脚本 OutputDir。'
}
