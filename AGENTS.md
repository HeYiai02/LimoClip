# AGENTS.md — LimoClip 仓库协作约定（AI Agent 必读）

## 项目概览

- LimoClip：Windows 桌面直播监控 / 录制 / 剪辑应用，技术栈 .NET 8 + Avalonia 11 + libmpv + 插件式平台适配（Bilibili / 斗鱼 / 抖音 / 虎牙 / Twitch / YouTube / 自定义清流）。
- 解决方案：`LiveMonitor.sln`（`src/` 产品工程，`tests/` 五套 xUnit 测试）。
- 架构说明：`ARCHITECTURE.md`；人工冒烟清单：`docs/qa-smoke-checklist.md`。
- 当前交接状态与下一步路线图：`HANDOFF.md`；深度 Code Review 修复清单：`docs/LimoClip 深度 Code Review 修复与回归测试清单.md`（PR1、PR2、PR3 含 `3.9` `Desktop/ViewModels/` 领域目录归档均已完成）。

## 构建与测试（重要：本机没有全局 dotnet）

仓库内置了便携 .NET SDK（`.dotnet/`，已被 git 忽略），不要依赖全局 `dotnet`，也不要改动 `global.json` 的 SDK 版本策略。

- **工作区位置**：以 `E:\code\limoclip` 为准（2026-12-03 从 `E:\code\liveSurveilance` 整体迁移）。原目录在 Antigravity IDE 的命令执行环境里无法启动**任何位于该目录下的 exe**（`.dotnet` 的 `coreclr.dll` 报 `0x8007045A`，`ffmpeg` / `testhost` 报 `0xC0000142`），清掉目录 ACL 异常项后仍复现；同一套文件放到 `E:\code\limoclip` 后构建与全量 3324 测试全部通过。原目录只作只读备份，不要继续编辑。
- SDK 查找顺序（`scripts/dev-dotnet.ps1` 自动解析，逐个探测 `--version`，失败自动回退，可用 `LIMOCLIP_DOTNET` 覆盖）：仓库内 `.dotnet/` > C 盘投放副本 `%LOCALAPPDATA%\LimoClip\dotnet` > PATH 上的全局 dotnet。正常情况下完全使用仓库内 SDK；C 盘副本只在仓库 SDK 无法运行时兜底。

```powershell
# 统一入口：scripts/dev-dotnet.ps1 会设置 DOTNET_ROOT / NUGET_PACKAGES / TEMP 等环境变量
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev-dotnet.ps1 build LiveMonitor.sln -c Release --no-restore
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev-dotnet.ps1 test LiveMonitor.sln -c Release --no-build
```

- 环境变量的作用：`DOTNET_ROOT=<解析到的 SDK 目录>`、`DOTNET_CLI_HOME=.dotnet-home`、`NUGET_PACKAGES=.nuget/packages`、`TEMP/TMP/APPDATA/LOCALAPPDATA` 都指到仓库内目录；否则 MSBuild 会因系统临时目录不可写报 `MSB1025`。
- 离线构建：NuGet 包已还原在 `.nuget/packages`（`--no-restore` 即可编译）。**禁止新增 NuGet 包**，会破坏离线还原；确需新依赖先与维护者确认。
- 第三方二进制（libmpv / yt-dlp / ffmpeg）在 `tools/`，不进 Git：`tools/ffmpeg/ffmpeg.exe` 是否存在决定大量媒体测试是否真跑（缺失时用例直接 `return`，xUnit 仍记 Passed）。CI 使用 `scripts/fetch-tools.ps1 -WithFfmpeg`。
- 测试基线（v0.8.0 复核补丁与运行期/结构优化后，Release）：5 套共 **3488 通过 / 0 失败** —— Danmaku 128、Platforms 909、Media 325、Data 39、Desktop 2087（Desktop 单跑约 23 s，五套并行总耗时约 30 s）。
- 只跑单项目 / 单测类更快：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev-dotnet.ps1 test tests/LiveMonitor.Media.Tests/LiveMonitor.Media.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~RecordingManagerTests"
```

- 已知无害警告：`MSB3277`（WebView2/WindowsBase 版本冲突）、`CS9057`、`WFAC010`、`AVLN3001` 等，数量少且不阻塞。

## 测试纪律（硬规则）

- 修 bug / 改行为：**先写能复现的红灯测试，再改代码转绿**；并在交付说明里给出红灯证据（失败断言）与绿灯结果。
- 提交前跑全量 `dotnet test -c Release`；若只跑了部分范围，必须在说明里写清楚范围与理由。
- 触及真实 SQLite / `LIVEMONITOR_DB` 环境变量的测试必须挂 `[Collection(AppServicesDatabaseCollection.Name)]`（串行执行，避免数据库争用与并行污染）。
- UI 视图层（Avalonia `UserControl`）**没有 headless 测试基建**（测试工程不引用 Avalonia.Headless，也不应为此新增包）：
  - 可测逻辑抽到纯类（如 `Player/PlayerLoadCycle.cs`、`ViewModels/*Logic.cs`）再挂单测；
  - 视图接线类改动必须按 `docs/qa-smoke-checklist.md` 做真机冒烟，并在交付说明里列出冒烟项。
- 单测不要依赖真实网络与真实播放；用 `TaskCompletionSource` 精确卡时序，等待用 `WaitUntilAsync` 风格（5s 上限），避免 `Thread.Sleep` 轮询。
- 注意测试耗时陷阱：自定义清流房间 `RawUrl` 未清空时，每次起播会等约 5 秒播放探测超时；纯布局/状态用例应在 arrange 阶段把 `RawUrl` 清空（`CustomStreamProvider` 会立刻报错进入失败态）。

## 代码与文件约定

- 源文件换行统一为 **LF**（`git ls-files --eol` 可核对）。不要用脚本整文件重写导致换行符 churn；提交前用 `git diff --ignore-cr-at-eol --stat` 自查，diff 应与真实改动一致。注意：ACP / 编辑类工具写文件会产出 CRLF，改完必须归一化回 LF（`python` 读入后 `\r\n`→`\n` 再写回，保留原 BOM 策略）。
- 非 ASCII 的 PowerShell 脚本需要 **UTF-8 BOM**（Windows PowerShell 5.1 否则按 ANSI 解析报语法错误）；C# / md 等文本文件用无 BOM UTF-8。
- 注释、状态文案、测试说明用中文，风格与相邻代码保持一致；不引入无意义的格式化噪声。
- 不手工编辑 `obj/`、`bin/`、`.cache/`、`.dotnet/`、`.dev/`、`tools/` 等生成或本地目录（均已忽略或为工具目录）。
- 分支 `main` 走 PR 流程（CI：`.github/workflows/ci.yml`，Windows runner，含 ffmpeg 门禁）；提交信息沿用 `fix(scope): ...`、`feat(scope): ...` 中文描述风格。
- 不要动 `git stash` 里的历史遗留项（`program-cs-eol-revert`、`danmaku-diagnostics-temp`），也不要 `git reset --hard` / `git checkout -- .` 丢弃工作区改动。

## 交接

`HANDOFF.md` 记录了 PR1（8 项 P0）、PR2（12 项 P1）、多平台过期 Cookie 降级修复与 PR3（`3.1`–`3.9`）的完成内容、关键实现决策与冒烟清单。接手前先读它。
