# 使用便携 .NET SDK 执行 dotnet 命令。
# 本机可能没有安装全局 dotnet，也不应污染全局环境；所有构建/测试都走本脚本。
# 用法：
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev-dotnet.ps1 --version
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev-dotnet.ps1 build LiveMonitor.sln -c Release --no-restore
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev-dotnet.ps1 test tests/LiveMonitor.Media.Tests/LiveMonitor.Media.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~RecordingManagerTests"
# SDK 查找顺序：LIMOCLIP_DOTNET 覆盖 > C 盘投放副本(%LOCALAPPDATA%\LimoClip\dotnet) > 仓库内 .dotnet > PATH 上的 dotnet。
# 背景：Antigravity IDE 的命令执行环境从 E: 盘加载 coreclr.dll 会失败（HRESULT: 0x8007045A），
# 把同一套 SDK 原样放到 C 盘即可运行；详见 AGENTS.md「构建与测试」。
param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]] $RemainingArgs
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

$stagedDotnet = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'LimoClip\dotnet\dotnet.exe'
$repoDotnet = Join-Path $root '.dotnet\dotnet.exe'
if ($env:LIMOCLIP_DOTNET -and (Test-Path $env:LIMOCLIP_DOTNET)) {
    $dotnet = $env:LIMOCLIP_DOTNET
} elseif (Test-Path $stagedDotnet) {
    $dotnet = $stagedDotnet
} elseif (Test-Path $repoDotnet) {
    $dotnet = $repoDotnet
} else {
    $dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    if (-not $dotnet) {
        throw "未找到 .NET SDK：请把便携 SDK 解压到 $repoDotnet，或安装全局 dotnet（见 AGENTS.md）"
    }
}
$dotnetRoot = Split-Path -Parent $dotnet

# 工程文件里 UseWindowsForms/UseWPF/WebView2 等依赖的 NuGet 包已离线还原在 .nuget/packages。
$env:DOTNET_ROOT = $dotnetRoot
$env:DOTNET_CLI_HOME = Join-Path $root '.dotnet-home'
$env:NUGET_PACKAGES = Join-Path $root '.nuget\packages'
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
