# 使用仓库内置便携 .NET SDK 执行 dotnet 命令。
# 本机可能没有安装全局 dotnet，也不应污染全局环境；所有构建/测试都走本脚本。
# 用法：
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev-dotnet.ps1 --version
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev-dotnet.ps1 build LiveMonitor.sln -c Release --no-restore
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev-dotnet.ps1 test tests/LiveMonitor.Media.Tests/LiveMonitor.Media.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~RecordingManagerTests"
param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]] $RemainingArgs
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dotnet = Join-Path $root '.dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) {
    throw "缺少便携 .NET SDK：$dotnet（应由 scripts/fetch-sdk 逻辑或手工解压 dotnet-sdk 到 .dotnet/，见 AGENTS.md）"
}

# 工程文件里 UseWindowsForms/UseWPF/WebView2 等依赖的 NuGet 包已离线还原在 .nuget/packages。
$env:DOTNET_ROOT = Join-Path $root '.dotnet'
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
