# 交接文档 — PR1 已完成，PR2 / PR3 待接手

更新时间：2026-12-02。接手者请先读根目录 `AGENTS.md`（构建环境、测试纪律、文件约定），本文件记录当前状态、已验证结论与剩余路线图。

## 一句话现状

- 工作区 **`E:\code\limoclip`**（2026-12-03 从 `E:\code\liveSurveilance` 迁移，原目录仅作只读备份），分支 `feat/pr1-p0-fixes`，**尚未 push**。
- 深度 Code Review 清单的 **PR1（8 项 P0）已全部修完并提交**（22 文件，1440 insertions / 112 deletions），21 个新增回归单测全部"先红后绿"，Release 全量测试 **3324 / 3324 通过**。
- 交接材料（`AGENTS.md`、`HANDOFF.md`、`scripts/dev-dotnet.ps1`、清单原文）已随 PR1 提交；之后补了工作区迁移、SDK 健康检查回退、一个 flaky 测试修复（见下方「Antigravity IDE 环境」）。
- 下一步：按 `docs/LimoClip 深度 Code Review 修复与回归测试清单.md` 做 **PR2（12 项 P1）→ PR3（9 项 P1/P2）**。

## 先用 3 条命令确认现状

```powershell
# 构建（本机没有全局 dotnet，统一走仓库内便携 SDK）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev-dotnet.ps1 build LiveMonitor.sln -c Release --no-restore

# 全量测试（约 2 分钟，期望 3324 通过 / 0 失败）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev-dotnet.ps1 test LiveMonitor.sln -c Release --no-build

# 核对工作区改动量（应无 CRLF churn；新增文件 2 个）
git status --porcelain
git diff --ignore-cr-at-eol --stat
```

## PR1 明细（8 项 P0，全部红→绿）

| 编号 | 问题 | 关键改动 | 新增测试 |
| --- | --- | --- | --- |
| 1.1 | 剪辑台刷新列表后恢复选中项触发自动重开，冲掉选区 / ASR | `ClipStudioViewModel`：恢复选中项移入 `_suppressSessionOpen` 抑制块；setter 对"同场次已打开"短路 | `RefreshSessionsAsync_WhenSessionAlreadyOpen_PreservesInOutSelectionAndAsrState`、`LiveSessionCompleteAsync_AfterRefreshSessions_KeepsRestoredSelectionAndPosition` |
| 1.2 | 高光加载吞取消且无版本守卫，旧加载反向覆盖新视频 | `OpenVideoCoreAsync` await 后补 `version != _loadVersion` 守卫；`LoadHighlightsAsync` 查询后补取消/释放检查 | `OpenSessionAsync_RapidSwitchDuringHighlightLoad_OnlyLoadsLatestVideo` |
| 1.3 | 斗鱼 EOF 静默断线、外部取消令牌杀死常驻循环 | `DouyuDanmakuClient`：EOF 转 `EndOfStreamException` 触发一次 `Disconnected`；后台循环只绑定 `_cts.Token`；新增一次性门禁与测试接缝 `ConnectionStreamOverride` | `RunReceiveLoopAsync_WhenStreamReachesEof_RaisesDisconnectedOnce`、`ConnectAsync_CallerTokenCanceledAfterConnected_DoesNotKillBackgroundLoops` |
| 1.4 | RecordingSessionWorker 事件未退订 + `_recorderExited` 跨分段残留 | 显式 `UnsubscribeRecorder` + 引用相等守卫；续段成功起流后显式重置退出状态 | `PartRestart_FirstAttemptFailsAndRaisesExited_SecondAttemptContinuesWithoutImmediateKill` |
| 1.5 | 断流续录走手动入口 `StartAsync`，抹掉停录抑制并绕过自动录制开关 | 新增 `TryStartAutoRetryAsync`（偏好 / 抑制 / 已下播二次复核），续录巡检改调它；`StartAsync` 语义不变 | `RetryLoop_WhenAutoRecordDisabledBeforeDue_DoesNotStartRecording`、`RetryLoop_WhenRoomManuallySuppressed_DoesNotClearSuppressionOrRestart` |
| 1.6 | 方案切换"原地复用"丢弃比例与主副屏拓扑，重建漏 `NotifyProfileLoaded` | 复用条件 = PaneId 相同 + Hero 拓扑一致 + `TryApplyProportions` 成功；重建补 `NotifyProfileLoaded` + 触发 `ProportionsRestored` | `LoadProfileAsync_SameFourPanesGridToHero_RebuildsHeroTopology`、`..._SameFourPanesDifferentProportions_AppliesNewProportionsAndRaisesRestored`、`..._DifferentPaneCount_NotifiesLayoutProfilesLoaded` |
| 1.7 | 播放器并发起播 / 重载无代际保护，孤儿加载超时篡改正常状态 | 新增 `Player/PlayerLoadCycle.cs`（代际 + TCS 生命周期），两视图改为用它；`ClipStudioView` 三个处理器静默忽略被取代的取消 | `PlayerLoadCycleTests`（7 个用例，见 `tests/LiveMonitor.Desktop.Tests/Player/PlayerLoadCycleTests.cs`） |
| 1.8 | 实时同步未绑定会话取消，切离线后旧同步覆写成片状态；释放信号量竞态 | `LiveSessionCoordinator`：会话级 CTS + 每个 await 后 `IsSessionCurrent` 复查；`ExtractWaveformAsync` finally 捕获 `ObjectDisposedException` | `SyncManualAsync_WhenSessionCompletesMidSync_AbortsWithoutOverwritingOfflineState`、`..._WhenSessionCancelledMidSync_AbortsWithoutOverwritingState`、`Dispose_WhileExtractWaveformInFlight_DoesNotThrowObjectDisposedException` |

## PR1 未提交改动清单（16 修改 + 2 新增）

源码（10，含 1 个新增文件）：

- `src/LiveMonitor.Desktop/Player/LocalClipPlayerView.axaml.cs`
- `src/LiveMonitor.Desktop/Player/MpvPlayerView.axaml.cs`
- `src/LiveMonitor.Desktop/Player/PlayerLoadCycle.cs`（新增）
- `src/LiveMonitor.Desktop/ViewModels/ClipStudioViewModel.cs`
- `src/LiveMonitor.Desktop/ViewModels/LiveSessionCoordinator.cs`
- `src/LiveMonitor.Desktop/ViewModels/MainWindowViewModel.cs`
- `src/LiveMonitor.Desktop/Views/ClipStudioView.axaml.cs`
- `src/LiveMonitor.Media/Recording/RecordingManager.cs`
- `src/LiveMonitor.Media/Recording/RecordingSessionWorker.cs`
- `src/LiveMonitor.Plugins.Douyu/DouyuDanmakuClient.cs`

测试（8，含 1 个新增文件）：

- `tests/LiveMonitor.Desktop.Tests/ClipStudioViewModelTests.cs`
- `tests/LiveMonitor.Desktop.Tests/LiveSessionCoordinatorTests.cs`
- `tests/LiveMonitor.Desktop.Tests/ProfileSwitchHostTests.cs`
- `tests/LiveMonitor.Desktop.Tests/Player/PlayerLoadCycleTests.cs`（新增）
- `tests/LiveMonitor.Media.Tests/RecordingManagerTestSupport.cs`
- `tests/LiveMonitor.Media.Tests/RecordingManagerTests.cs`
- `tests/LiveMonitor.Media.Tests/RecordingSessionWorkerTests.cs`
- `tests/LiveMonitor.Platforms.Tests/Douyu/DouyuDanmakuStreamTests.cs`

除上述 PR1 改动外，本次交接还新增了 4 个未跟踪文件：`AGENTS.md`、`HANDOFF.md`、`scripts/dev-dotnet.ps1`、`docs/LimoClip 深度 Code Review 修复与回归测试清单.md`（清单原文，方便接手者直接读）。另有 2 条历史遗留 stash，与本轮无关。

## 关键实现决策（改之前先看，别轻易回退）

- **1.3 行为契约变化**：斗鱼弹幕流读到 EOF 现在会触发一次 `Disconnected`（原先静默），`DouyuDanmakuStreamTests` 中既有的握手用例已同步改断言。这是"静默断线不重连"的修复实质，不是测试妥协。
- **1.5 测试用反射注入 `_suppressedRooms`**：公开 API 只在存在活动录制时才落抑制，无法从外部构造"抑制中又到续录时点"的窗口；这是刻意的测试接缝说明，写在测试辅助方法注释里。
- **1.6 复用条件必须"先比较拓扑，再套比例"**：`WorkspaceDockBuilder.TryApplyProportions` 在结构不一致时可能已写入部分 `Proportion` 才返回 false，所以拓扑判断要排在它前面。
- **1.7 视图层没有 UI 单测**：测试工程不引用 Avalonia.Headless（也不新增包），`PlayerLoadCycle` 是纯逻辑替身；视图接线（`MpvPlayerView` / `LocalClipPlayerView` / `ClipStudioView` 的 catch 顺序）只能靠真机冒烟覆盖。
- **1.8 释放语义**：`Dispose` 后不再回写 `SetWaveformLoading(false)`；会话 CTS 旧源只取消不 `Dispose`（在途任务可能仍持有令牌，提前释放会抛 `ObjectDisposedException`）。

## 真机冒烟（PR1 交付必须补）

- 剪辑台：录制中反复刷新 / 切场次，不丢选区、不丢 ASR 结果；录制结束切离线后选区、位置、波形保持。
- 剪辑台：边录边剪同步（手动 / 自动）期间切离线，不闪回、不被旧同步覆写成片波形。
- 斗鱼房间：断网 / 服务端关闭后自动重连（不再静默假在线）。
- 工作区：4 格均分 ↔ 1 主 3 副 ↔ 自定义比例互切，比例与主副屏关系保持；重建后方案下拉不跳回旧方案。
- 播放器：工作区 / 剪辑台快速连点切换视频、切方案不停留在 Failed；边录边剪重载不卡死。
- 详细清单：`docs/qa-smoke-checklist.md`。

## 已知坑 / 测试基建经验（PR1 踩过的）

- 源文件统一 **LF**：脚本整文件重写会把 CRLF 混进 diff，导致改动量虚增 10 倍；提交前用 `git diff --ignore-cr-at-eol --stat` 自查。
- 带中文的 `.ps1` 必须存 **UTF-8 BOM**，否则 Windows PowerShell 5.1 按 ANSI 解析直接语法错误（`scripts/dev-dotnet.ps1` 已带 BOM）。
- 布局类用例要清空测试房间 `RawUrl`：否则每个播放器起播会等约 5s 探测超时，4 路白耗 20s。
- 时序测试用 `TaskCompletionSource` 卡在中间步骤 + `WaitUntilAsync` 轮询；红灯校验可靠的姿势是 `git stash push -- <源码文件>` 后重跑，再 `git stash pop`（PR1 八项都这样验证过）。
- **不要断言异步操作收尾后的中间态**：例如「取消后立刻断言状态=正在取消…」，取消续体可能抢先跑完把状态改成终态。正确姿势是用 TCS 让任务保持挂起、由测试显式放行，再断言中间态（参考 `ClipAsrViewModelTests.CancelAsr_WhileRunning_ReportsCancelledAndClearsError`）。
- 用 ACP / 编辑类工具改文件后，文件会变成 CRLF：必须归一化回 LF，否则 `git diff` 整文件 churn（本仓库踩过两次）；`git diff --ignore-cr-at-eol --stat` 与普通 diff 统计应一致。
- 工作区有 2 条历史遗留 stash（`program-cs-eol-revert`、`danmaku-diagnostics-temp`），与本次改动无关，不要动。

## Antigravity IDE 环境（2026-12-03 最终结论，重要）

- 现象：在 Antigravity IDE 里执行 `scripts/dev-dotnet.ps1` 必然失败：`.dotnet` 的 `coreclr.dll` 报
  `Failed to load the dll ... HRESULT: 0x8007045A`；随后 `testhost.exe` / `tools\ffmpeg\ffmpeg.exe` 报 `0xC0000142`；
  而同一台机、同一套文件在普通终端（cmd、PowerShell、DSH）里完全正常。
- 排查过程：与终端沙箱开关无关（Turbo、`enableTerminalSandbox=false` 后仍复现）；不是整盘问题（`E:\limoclip-probe\ffmpeg.exe`、`F:\limoclip-probe\ffmpeg.exe` 都能运行）；junction 指回原目录仍失败（问题跟目录走）；原目录 ACL 里确有异常项（Deny Everyone 删除子目录 + 无法解析的 `S-1-4-*` 只写无执行 SID），但删除并复查干净后**仍然失败**。
- 最终方案：整体迁移到干净目录 **`E:\code\limoclip`**（同盘、同盘符，`robocopy` 复制，排除 `.cache/` 与 `artifacts/`），迁移后构建 0 错误、全量 **3324 通过**；Antigravity 打开该目录后 dotnet / ffmpeg / build 全部正常。根因未定（疑似 IDE/安全组件按目录建立的隔离状态），不再深挖；原目录 `E:\code\liveSurveilance` 保持原样作为只读备份，不要继续编辑。
- 已做的调整：
  - `scripts/dev-dotnet.ps1`：SDK 查找改为「`LIMOCLIP_DOTNET` 覆盖 > 仓库内 `.dotnet`（先探测 `--version`）> C 盘投放副本 `%LOCALAPPDATA%\LimoClip\dotnet` > PATH」，不可用时自动回退；C 盘副本保留作兜底，仓内 SDK 正常时不依赖它。
  - 验证方式：把仓库 `.dotnet` 改名后脚本自动回退到 C 盘副本仍 `--version` = 8.0.428；正常路径下 `build LiveMonitor.sln -c Release --no-restore` = 0 错误。
- 顺手修复的 flaky 测试：`ClipAsrViewModelTests.CancelAsr_WhileRunning_ReportsCancelledAndClearsError` 在 Antigravity 的全量运行中偶发（取消续体可能抢在断言前收尾，把「正在取消…」直接改成「已取消」）。已改为用 `TaskCompletionSource` 卡住转写、由测试显式放行，消除对线程池调度的依赖。
- 接手注意：如果换机器/换目录后再次出现 `0x8007045A`，优先换一个干净目录并确认「该目录内的 exe 能启动」，再跑 `scripts/dev-dotnet.ps1 --version`。不要在 Antigravity 里改安全环境变量或用编码命令绕过限制（官方与用户均明确禁止）。

## PR2 路线图（12 项 P1，标题摘自清单）

1. 2.1 单分片调用 `RetryMergeAsync` 会把数据库录像时长清零，且与 `DeleteSessionAsync` 缺并发互斥。
2. 2.2 `DeleteSessionAsync` 漏删 `.partNNN` 分片与 `.offsets.json`，崩溃恢复未统计分片体积。
3. 2.3 `FfmpegSegmentMerger` 超时硬编码死锁 92 秒、非原子覆盖目标、未接入 `ProcessJobGuard`。
4. 2.4 `MpvPlayerView` 音频电平临时文件释放顺序颠倒永久泄漏，暂停 / 后台态每 120ms 读盘。
5. 2.5 `DouyinDanmakuClient` 心跳空转不断线，`ConnectAsync` 吞改外部取消异常。
6. 2.6 `DouyuDanmakuClient._joinDeadline` 构造时提前计时，黑洞连接无首包读取超时（与 1.3 同文件，注意不要破坏 EOF 契约）。
7. 2.7 `LocalClipPlayerView` 重载期间位置轮询抢写归零、`force-seekable` 污染离线文件、首帧弹幕未暂停（与 1.7 同文件）。
8. 2.8 `RecordingManager.DisposeAsync` 串行停录易击穿 `AppServices` 5 秒预算，收尾未复查中途停止意图。
9. 2.9 `DanmakuManager.ReleaseHandle` 后台断连任务未跟踪，退出时与插件宿主卸载竞态。
10. 2.10 `WorkspacePlayerManager` 字典跨线程无锁访问，`SizeChanged` 防抖覆盖手动 / 丢帧降级档位。
11. 2.11 主窗口焦点全屏退出竞态误弹错误 Toast，浮层内刷新 / 重连按钮无响应。
12. 2.12 `MainWindow.axaml.cs` 自由画布切换无重入锁、画中画硬编码 200ms 竞态、`_savedDockLayout` 残留。

## PR3 路线图（9 项 P1/P2）

1. 3.1 分片时间轴偏移对齐首帧 `_anchorUtc`、流内时间戳去重与跳段弹幕空档识别（P1）。
2. 3.2 `RecordingSessionWorker` 弹幕句柄退订与卡死分支 `_jsonl` 原子释放（P2）。
3. 3.3 `MainWindowViewModel._wiredTiles` 退订清理（P2）。
4. 3.4 全局静音快照改为按 `LiveRoomId` 索引（P2）。
5. 3.5 主窗口 `async void` 异常兜底与 `DanmakuManager` 事件退订（P2）。
6. 3.6 `ClipStudioViewModel` 边录边剪快捷设点上界对齐 `SafeClipDuration`（P2）。
7. 3.7 `MainWindow.axaml.cs` 剪辑台侧栏按钮拦截、Tunnel 快捷键修饰键过滤、`OnSettings` 异常保护（P2）。
8. 3.8 CI `tools/` 缓存键纳入 `tools/cacert.crt`，避免多工程 `.trx` 同名覆盖（P2）。
9. 3.9 消除重连策略命名歧义、整理 `Desktop/ViewModels/` 平铺目录（可选清洁项）。

## 建议的接手第一步

1. **先提交 PR1 作为干净基线**（当前全部改动都是未提交状态），例如：

   ```powershell
   git switch -c feat/pr1-p0-fixes
   git add -A
   git commit -m "fix(p0): 修复 PR1 八项 P0（剪辑台刷新丢选区、斗鱼 EOF 静默断线、录制事件泄漏等）"
   ```

   若要分开评审，可按 1.1/1.2、1.3、1.4/1.5、1.6、1.7/1.8 拆 5 个 commit。
2. 跑一遍上面的构建 + 全量测试，确认 3324 通过。
3. 按 `docs/qa-smoke-checklist.md` 补 PR1 冒烟（重点见上文）。
4. 开始 PR2：建议先 2.1 + 2.2（录像合并 / 删除同区域，可一起设计互斥与清理），再 2.3（merger），然后 2.5 + 2.6（两个弹幕客户端同模式），2.4 + 2.7（播放器侧），2.8（录制收尾），2.9 / 2.10（管理器），最后 2.11 / 2.12（主窗口）。每项仍按"先红灯测试，后修复"推进。
