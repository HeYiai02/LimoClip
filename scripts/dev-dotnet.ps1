# 使用便携 .NET SDK 执行 dotnet 命令。
# 本机可能没有安装全局 dotnet，也不应污染全局环境；所有构建/测试都走本脚本。
# 用法：
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev-dotnet.ps1 --version
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev-dotnet.ps1 build LiveMonitor.sln -c Release --no-restore
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev-dotnet.ps1 test tests/LiveMonitor.Media.Tests/LiveMonitor.Media.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~RecordingManagerTests"
# SDK 查找顺序（逐个探测能否运行，失败自动回退）：LIMOCLIP_DOTNET 覆盖 > 仓库内 .dotnet > C 盘投放副本 > PATH 上的全局 dotnet。
# 背景：Antigravity IDE 的命令执行环境在个别工作区目录里无法加载/启动位于该目录内的 exe
# （coreclr.dll 报 0x8007045A、ffmpeg/testhost 报 0xC0000142）；把仓库搬到正常目录后仓库内 .dotnet 即可用，
# C 盘投放副本只作为兜底。详见 AGENTS.md「构建与测试」。
# 使用内置 $args 透传全部参数，不声明 [Parameter(...)]，避免 -o / -v / -d 等短选项被 PowerShell 公共参数拦截。
$RemainingArgs = $args

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

function Test-DotnetUsable {
    param([string] $Path)
    if (-not $Path -or -not (Test-Path -LiteralPath $Path)) {
        return $false
    }

    try {
        & $Path --version *> $null
        return ($LASTEXITCODE -eq 0)
    } catch {
        return $false
    }
}

$stagedDotnet = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'LimoClip\dotnet\dotnet.exe'
$repoDotnet = Join-Path $root '.dotnet\dotnet.exe'
$dotnet = $null
foreach ($candidate in @($env:LIMOCLIP_DOTNET, $repoDotnet, $stagedDotnet)) {
    if (Test-DotnetUsable -Path $candidate) {
        $dotnet = $candidate
        break
    }
}

if (-not $dotnet) {
    $dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    if (-not $dotnet) {
        throw "未找到可用的 .NET SDK：请把便携 SDK 解压到 $repoDotnet，或安装全局 dotnet（见 AGENTS.md）"
    }
}

$dotnetRoot = Split-Path -Parent $dotnet

# 工程文件里 UseWindowsForms/UseWPF/WebView2 等依赖的 NuGet 包若已离线还原在 .nuget/packages 则优先使用；
# 外部克隆尚无仓内离线包目录时保留系统默认全局缓存，避免重复全量下载。
$env:DOTNET_ROOT = $dotnetRoot
$env:DOTNET_CLI_HOME = Join-Path $root '.dotnet-home'
$repoNugetPackages = Join-Path $root '.nuget\packages'
if (Test-Path -LiteralPath $repoNugetPackages) {
    $env:NUGET_PACKAGES = $repoNugetPackages
}
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

# MSBuild 默认把临时文件写到系统 TEMP；某些沙箱环境对它不可写（MSB1025），统一指到仓库内。
foreach ($name in @('temp', 'appdata', 'localappdata')) {
    New-Item -ItemType Directory -Force -Path (Join-Path $root ".cache\$name") | Out-Null
}
$env:TEMP = Join-Path $root '.cache\temp'
$env:TMP = $env:TEMP
$env:APPDATA = Join-Path $root '.cache\appdata'
$env:LOCALAPPDATA = Join-Path $root '.cache\localappdata'

& $dotnet @RemainingArgs
exit $LASTEXITCODE
