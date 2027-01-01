# 交接文档 — v0.8.0 及全量复核补丁已完成

更新时间：2026-12-04。接手者请先读根目录 `AGENTS.md`（构建环境、测试纪律、文件约定），本文件记录当前状态、已验证结论与真机冒烟项。

## 一句话现状

- 工作区 **`E:\code\limoclip`**（2026-12-03 从 `E:\code\liveSurveilance` 迁移，原目录仅作只读备份），当前分支 `main`（基于 `v0.8.0` `15bfe7e` 含后续全量复核补丁）。
- 深度 Code Review 清单的 **PR1（8 项 P0）**、**PR2（12 项 P1）**、**6 平台过期 Cookie 自动降级修复**、**PR3（`3.1`–`3.9` 全部，含 `Desktop/ViewModels/` 四组领域目录归档）**、**工作区并发起播（`ce78073`）与退出焦点分级并发追实时（`8e593e9`）**、**`8788aaf..v0.8.0` 全量复核检出的 14 项补丁（H-1~H-8 + M-1~M-6）** 以及 **运行期资源/结构与单测提速优化** 已全部完成，Release 全量构建 0 错误、五套全量测试 **3488 / 3488 通过**（Danmaku 128、Platforms 909、Media 325、Data 39、Desktop 2087；`Desktop.Tests` 由 ~123s 降至 ~23s）。
- 下一步：保持本地分支清洁，按需推送远端或进入下一版本开发。

## 先用 3 条命令确认现状

```powershell
# 构建（本机没有全局 dotnet，统一走仓库内便携 SDK）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev-dotnet.ps1 build LiveMonitor.sln -c Release --no-restore

# 全量测试（五套并行约 30 秒，期望 3488 通过 / 0 失败）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev-dotnet.ps1 test LiveMonitor.sln -c Release --no-build

# 核对工作区改动量（应无 CRLF churn）
git status --porcelain
git diff --ignore-cr-at-eol --stat
```

## PR1 明细（8 项 P0，commit `357313d`，全部红→绿）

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

## PR2 与额外修复明细（12 项 P1 + 过期 Cookie 降级，全部红→绿）

| 编号 | Commit | 关键改动 | 回归测试 |
| --- | --- | --- | --- |
| 2.1 + 2.2 | `3faa80a` | `FfmpegSegmentMerger.MeasureDurationsAsync` 移除单分片跳过以探测真实时长并拦截坏片；`RecordingManager` 增加 `_mergingSessions`/`_deletingSessions` 互斥、`DeleteSessionAsync` 清理 `.partNNN` 与 `.offsets.json`、`RecoverUnfinishedSessionsAsync` 汇总分片体积 | `SegmentMergerTests`、`RecordingManagerTests`（+8） |
| 2.3 | `6459558` | `FfmpegSegmentMerger` 接入可选 `ProcessJobGuard`、补 `-nostdin`、`-map 0:v:0? -map 0:a:0?` 兼容纯音频、`.merging.tmp` 原子落盘、动态超时 `Clamp(120 + totalSize/20MB, 120, 3600)` | `SegmentMergerTests`（+9） |
| 2.4 | `6dc9dc5` | 抽离 `AudioMeterLogic`；`MpvPlayerView.Dispose` 先释放 `context` 后删临时文件并退订 mpv 事件；启动清理超 1h 历史 `meter-*.txt`；暂停态跳过读盘 | `AudioMeterLogicTests`（+6） |
| 2.5 | `f006397` | `DouyinDanmakuClient` 保留外部/生命周期 `OperationCanceledException`；心跳检查非 `Open` 状态；`NotifyDisconnected` 先 `AbortConnection()` 再通知上层 | `DouyinDanmakuClientTests`（+2） |
| 2.6 | `18344c5` | `DouyuDanmakuClient._joinDeadline` 改为 `ConnectAsync`/`RunReceiveLoopAsync` 启动时计时，未 `joined` 阶段读取加登录超时 | `DouyuDanmakuStreamTests`（+2） |
| 2.7 | `e2cc10a` | `LocalClipPlayerView` 重载期间停/启 `_positionTimer`、离线入口重置 `force-seekable=no`、`Ready` 同步暂停 `DanmakuLayer`、释放前退订 mpv 事件 | `ClipPlaybackStateLogicTests`（+9） |
| 2.8 | `09626c0` | `RecordingManager.DisposeAsync` 并行停止并收尾全部活跃录制、`MaybeScheduleRetryAsync` 检查已释放；`FinalizeAsync` 合并后复查 `StopRequested` | `RecordingManagerTests`（+2） |
| 2.9 | `fca3cc3` | `DanmakuManager` 登记 `ReleaseHandle` 后台停会话任务到 `_stoppingTasks`，`DisposeAsync` 等待全部断连释放后再返回 | `DanmakuManagerTests`（+1） |
| 2.10 | `d99a8a1` | `WorkspacePlayerManager` 字典状态统一加锁；新增 `_downgradedMaxHeights`，`ApplyQualityCoreAsync` 在自适应降级或丢帧保护期内不回升画质且保留 15fps 保护态 | `WorkspacePlayerManagerTests`（+2） |
| 2.11 | `ea43453` | `MainWindowViewModel` 增加 `_focusCts`/`_focusReloadCts` 取消挂载与起播、`ExitFocus` 补发 `ShouldPushDanmakuToTiles`；浮层接入 `RefreshRequested`/`ReconnectRequested`；焦点期间后台重播窗格自动静音并暂停 | `FocusRenderInvariantTests`（+3） |
| 2.12 | `89c244f` | 抽离 `WorkspaceHostSwitchGuard` 防重入与串行化回调；`OnFreeformPipPreset` 移除 200ms 硬编码改为等待 `ToggleFreeformLayoutCoreAsync`；移除 `_savedDockLayout`，`Layout` 更新补调 `EnsureSplitterTemplate()` | `WorkspaceHostSwitchGuardTests`（+6） |
| 额外修复 | `7d12a79` | B 站弹幕 `/nav` 校对登录态并在过期/握手被踢时自动降级游客态（修复本地 Cookie 过期导致 B 站整站无弹幕）；同步补齐抖音、Twitch（GQL）、虎牙、YouTube、斗鱼（getH5Play）过期 Cookie 匿名降级 | 6 平台测试文件（+9） |

## 关键实现决策（改之前先看，别轻易回退）

- **1.3 行为契约变化**：斗鱼弹幕流读到 EOF 现在会触发一次 `Disconnected`（原先静默），`DouyuDanmakuStreamTests` 中既有的握手用例已同步改断言。
- **1.5 测试用反射注入 `_suppressedRooms`**：公开 API 只在存在活动录制时才落抑制，无法从外部构造"抑制中又到续录时点"的窗口。
- **1.6 复用条件必须"先比较拓扑，再套比例"**：`WorkspaceDockBuilder.TryApplyProportions` 在结构不一致时可能已写入部分 `Proportion` 才返回 false，所以拓扑判断要排在它前面。
- **1.7 / 2.4 / 2.7 / 2.12 视图层无 Headless 单测**：测试工程不引用 Avalonia.Headless（也不新增包），通过 `PlayerLoadCycle`、`AudioMeterLogic`、`ClipPlaybackStateLogic`、`WorkspaceHostSwitchGuard` 等纯类单测覆盖状态机，视图接线靠真机冒烟验证。
- **1.8 释放语义**：`Dispose` 后不再回写 `SetWaveformLoading(false)`；会话 CTS 旧源只取消不 `Dispose`。
- **2.1 行为契约变化**：单分片 `FfmpegSegmentMerger.MergeAsync` 现在同样调用 `ffmpeg` 探测真实时长并拒绝损坏单分片，`SegmentMergerTests` 两个旧用例已改为传入真实测试 mkv + `_ffmpegPath`。
- **2.8 行为契约变化**：`FinalizeAsync` 在合并期间收到停止请求后按用户停止收尾（`Completed`，不安排续录），`ManualStop_DuringStallFinalize_SuppressesRetryScheduling` 断言已对齐该契约。
- **B 站 Cookie 降级语义（`7d12a79`）**：`/x/web-interface/nav` 明确未登录时直接降级游客（`uid = 0` 且不带失效 Cookie）；若缓存期内登录态被吊销，握手失败自动回退游客重连一次，回退仍失败则重抛原始异常。
- **3.1 行为契约变化**：`SegmentOffsetMap.TryMapOffset` 将落在被跳过分片空档的偏移标记为 `isInSkippedGap = true`，剪辑台弹幕映射（`ClipStudioPresentationLogic.MapDanmakuOffsets`）会过滤空档弹幕而高能标记（`ProjectHighlights`）继续用 `MapOffset` 贴合接缝；`ClipStudioViewModelTests.OpenSession_AppliesSegmentOffsetMap_ToDanmakuAndHighlights` 已同步更新以覆盖早段保留、空档过滤与第二段前移三种情况。
- **3.7 视图层逻辑抽离**：主窗口侧栏拦截与剪辑台快捷键修饰键规则已抽到 `Views/MainWindowShortcutLogic.cs`（`MainWindowShortcutLogicTests` 18 用例覆盖），`MainWindow.axaml.cs` 的 Tunnel 监听、`TextBox/ComboBox/Slider` 焦点放行与 `OnSettings` 异常兜底需在桌面端做人工冒烟。

## 真机冒烟（合并前/后建议按需验收）

- 剪辑台：录制中反复刷新 / 切场次不丢选区与 ASR；边录边剪同步期间切离线不闪回；刚开录前 5 秒进入边录边剪后自动展开选区、快捷设点与高能跳转不越过安全缓冲线（`3.6`）；结束录制后切离线恢复位置、首帧暂停时弹幕不滚动、关闭无残留声音/定时器（`1.1`、`1.2`、`1.7`、`1.8`、`2.7`）。
- 剪辑台快捷键与主窗口交互：剪辑台视图下顶栏侧栏按钮被拦截不切出侧栏；点击子按钮后按 `Space` 正常播放/暂停；`Ctrl+I` / `Alt+Left` 等组合键不被剪辑台抢占；在文本框/下拉框/滑块上操作方向键与空格不受干扰；设置弹窗关闭后弹幕热更新正常（`3.7`）。
- 播放器、静音与焦点全屏：多路播放与电平条正常（`2.4`）；开启全局静音 → 拖拽互换房间或新增房间 → 解除全局静音后按原房间恢复静音态且新增房间不误开声（`3.4`）；焦点全屏进出、快速退出无错误提示、浮层内刷新/重连可用（`2.11`）；多路高 GPU 负载降档后缩放窗口不回升原画（`2.10`）。
- 布局与自由画布：4 格 ↔ 1 主 3 副 ↔ 自定义比例互切保留拓扑与比例（`1.6`）；平铺 ↔ 自由画布快速连点不闪退、平铺下直接点「画中画」能切入自由画布并套用布局、切回平铺后分隔条可拖动（`2.12`）。
- 录制与平台：多路同时录制关闭主窗口可正常收尾；分段录制首帧对齐、流内重复 GOP 去重、跳段弹幕空档过滤及删除历史行无 `.partNNN`/`.offsets.json` 残留（`1.4`、`1.5`、`2.1`–`2.3`、`2.8`、`3.1`、`3.2`）；B 站/斗鱼/抖音断网重连及过期 Cookie 自动降级正常（`1.3`、`2.5`、`2.6`、`2.9`、`7d12a79`）。
- 详细清单：`docs/qa-smoke-checklist.md`。

## 已知坑 / 测试基建经验

- 源文件统一 **LF**：编辑工具产出 CRLF 后必须归一化回 LF，提交前用 `git diff --ignore-cr-at-eol --stat` 自查，避免换行符 churn。
- 带中文的 `.ps1` 必须存 **UTF-8 BOM**（`scripts/dev-dotnet.ps1` 已带 BOM）。
- 布局类用例要清空测试房间 `RawUrl`：否则每个播放器起播会等约 5s 探测超时。
- 时序测试用 `TaskCompletionSource` + `WaitUntilAsync`；不要对无门控的异步续体中间态做竞争断言。
- 构建全量 `LiveMonitor.sln` 前请确保已退出正在运行的 `LimoClip.exe`，否则 `LiveMonitor.Desktop\bin\Release\net8.0-windows\` 会被文件锁占用报 `MSB3021/MSB3027`。
- 工作区有 2 条历史遗留 stash（`program-cs-eol-revert`、`danmaku-diagnostics-temp`），与本次改动无关，不要动。

## Antigravity IDE 环境（2026-12-03 结论）

- 原因目录 `E:\code\liveSurveilance` 在 Antigravity IDE 命令环境内无法启动该目录下的 exe（`0x8007045A` / `0xC0000142`）；整体迁移至干净目录 **`E:\code\limoclip`** 后构建与全量测试完全正常。原目录仅作只读备份。
- `scripts/dev-dotnet.ps1` 按「`LIMOCLIP_DOTNET` > 仓内 `.dotnet` > `%LOCALAPPDATA%\LimoClip\dotnet` > PATH」自动探测 `--version` 回退。

## PR3 明细（`3.1`–`3.8` + `3.9` 重命名，分支 `feat/pr3-p2-fixes`）

| 编号 | Commit | 关键改动 | 回归测试 |
| --- | --- | --- | --- |
| 3.1 | `3bc5dd3` | `RecordingSessionWorker` 对齐各分片首帧锚点并以 `_anchorUtc ?? _recordingStartUtc` 为零点；`SegmentOverlapPlanner` 补充流内 PTS 重叠兜底裁剪；`SegmentOffsetMap` 新增 `TryMapOffset`、`ClipStudioPresentationLogic.MapDanmakuOffsets` 过滤跳段空档弹幕 | `SegmentOverlapPlannerTests`、`SegmentOffsetMapTests`、`RecordingSessionWorkerTests`、`ClipStudioPresentationLogicTests`（+5，更新 1 处旧集成断言） |
| 3.2 | `f1d2151` | `RecordingSessionWorker.DetachDanmaku` 释放前先退订 `MessagesReceived`；抽出 `CloseDanmakuRecorderAsync` 用 `Interlocked.Exchange` 原子释放 `_jsonl` 并保留已写入计数，供启动失败、卡死分支与 `FinalizeAsync` 复用 | `RecordingSessionWorkerTests`（+2） |
| 3.3 | `b576091` | `MainWindowViewModel` 新增 `UnwireTileInteractions`/`UnwireTileInteraction`，在 `DisposePlayers`、`RemoveRoomFromWorkspaceAsync` 与 `Dispose` 中退订 `FocusRequested`/`RemoveRequested`/`SwapRequested` 并清理 `_wiredTiles` | `MainWindowViewModelTests`（+1） |
| 3.4 | `9029725` | `MainWindowViewModel._masterMuteSnapshot` 改按 `LiveRoomId` 索引，焦点浮层改用 `_masterMuteFocusWasMuted`；全局静音期间互换/新增/重建/起播窗格保持静音 | `MainWindowViewModelTests`（+2） |
| 3.5 | `2dcfc2d` | `MainWindowViewModel` 新增 `RunSafeAsync` 消除 `_roomStatusTimer.Tick` 的 `async void` 并兜底窗格交互丢弃任务异常；`Dispose` 在 `_services.Dispose()` 前退订 `DanmakuManager` 两个事件 | `MainWindowViewModelTests`（+3） |
| 3.6 | `ae7b2e8` | `ClipStudioViewModel` 的 `SetInFromPosition`/`SetOutFromPosition`/`JumpToHighlight` 对齐 `ClipSelectionLogic.UpperBound`；`LiveSessionSyncHost.ApplyProgress` 在初期 `_outPoint == 0` 且首次建立安全区时自动展开选区为 `[0, SafeClipDuration]` | `ClipStudioViewModelTests`（+2） |
| 3.7 | `2f74e2c` | 抽离 `MainWindowShortcutLogic`；`MainWindow.axaml.cs` 在剪辑台拦截侧栏按钮、改用 `RoutingStrategies.Tunnel` 监听窗口键盘事件并过滤 `Ctrl/Alt/Meta` 与 `TextBox/ComboBox/Slider`、`OnSettings` 将 `ApplyDanmakuMasterSettingAsync` 纳入 `try/catch` | `MainWindowShortcutLogicTests`（+18） |
| 3.8 | `f6d55ac` | `.github/workflows/ci.yml` 的 `tools` 缓存键纳入 `tools/cacert.crt`，测试日志改为 `--logger trx` 避免多工程 `.trx` 同名覆盖 | CI 工作流配置检查 |
| 3.9 | `068fe5c` / `882f882` | 将 `ReconnectPolicy` 及对应测试/文档引用重命名为 `PlayerReconnectPolicy`；将 `Desktop/ViewModels/` 下 58 个领域文件按 `ClipStudio/`、`Recording/`、`Settings/`、`Workspace/` 归档（保持 `namespace LiveMonitor.Desktop.ViewModels;` 不变） | 全量测试回归 |

## v0.8.0 新增特性与 `8788aaf..v0.8.0` 复核补丁明细

| 主题 | 关键改动 | 回归测试 |
| --- | --- | --- |
| 工作区并发起播与在启路数下限（`ce78073` + H-1） | `MainWindowViewModel.StartTilesConcurrentlyAsync` 并发起播；`WorkspacePlayerManager` 通过 `_pendingInitialPanes` 与 `_starts` 统计在启路数下限（不依赖真实 `MpvPlayerView` 初始 `Offline` 状态），并在 `_parseGate.Release()` 与 `StartAsync` 异常分支加释放守卫 | `MainWindowViewModelTests`、`WorkspacePlayerManagerTests` |
| 退出焦点分级追实时与全局静音正交快照（`8e593e9` + H-2/H-3/M-5） | `FocusResumePolicy` 按 `<5s` / `5–60s` / `>=60s` 分级恢复；维护 `_pendingFocusResumes` 账本防止退出焦点追实时在途重入焦点后卡在暂停/取消态；`_masterMuteSnapshot` 与 `_focusMuteSnapshot` 层级正交读写，焦点期解除全局静音立即打开浮层声音并保持隐藏后台静音；`ReloadLiveEdgeAsync` 后补调 `ApplyQualityAsync` | `FocusResumePolicyTests`、`FocusRenderInvariantTests` |
| 录制、合并与离线波形密度加固（H-5 + M-1/M-3/M-4） | `RecordingSessionWorker.TryStartNextPartAsync` 在挂载事件前清零 `_recorderExited` 避免吞掉新分段秒退信号，`OnProgress` 补实例守卫；`FfmpegSegmentMerger` 为时长探测补动态超时并对非零退出的残缺单分片强制走重封装；PTS 重叠裁剪对齐 `SegmentOffsetMap` 起点且 `WaveformService` 弹幕密度接入 `.offsets.json`；`RecordingManager.DisposeAsync` 等待在途 `RetryMergeAsync` 与 `_startGate` | `RecordingSessionWorkerTests`、`SegmentMergerTests`、`SegmentOverlapPlannerTests`、`SegmentOffsetMapTests`、`WaveformServiceTests`、`RecordingManagerTests` |
| 播放器代际派发守卫与剪辑台边界（H-4/H-6/H-7 + M-2） | `PlayerLoadCycle` 增加 `PendingDispatched`（`MarkDispatched`）并在 `CancelPending` 递增代际号；`ClipPlaybackStateLogic.ClassifyEnd` 支持重载期间报错唤醒等待任务并在 live 模式忽略 EOF；`ClipSelectionLogic.UpperBound` 在 live 未建安全区时严格钳到 `0` 并支持真实 `0 < t <= 5s` 自动展开；边录边剪同步保留高能卡片 ASR 结果，分段停止后录制完成自动切入完整录像 | `PlayerLoadCycleTests`、`ClipPlaybackStateLogicTests`、`ClipSelectionLogicTests`、`ClipStudioViewModelTests` |
| 六平台过期 Cookie 降级跨层补齐（H-8） | `BilibiliDanmakuClient` / `BilibiliProvider` 填充 `HttpRequestException.StatusCode` 并支持拉流侧匿名降级；`HuyaApiClient` 传回 `EffectiveCookie` 使降级后拉流头与弹幕不再带失效 Cookie；补齐 `YouTubeProvider`、`DouyuApiClient`（`betard`）、`TwitchProvider`（`yt-dlp` 兜底）匿名重试；`DouyinApiClient` 默认禁用 `CookieContainer` | 6 平台测试集（+7） |
| 发布脚本与文档同步（`15bfe7e` + M-6） | `dev-dotnet.ps1` 改用 `$args` 透传短参数且仅在仓内存在 `.nuget\packages` 时覆盖 `NUGET_PACKAGES`；`package-release.ps1` 接入便携 SDK 并更新默认版本与 `+build` 元数据切分 | 全量 3488 测试回归 |
| 运行期长周期优化与架构提速 | `WorkspacePlayerManager` 25s `RoomStatus` 缓存与失效重试、`RoomCatalogViewModel` 跳过在播/在录房间远端轮询并移除死代码 `TransferPlayer`；`MpvPlayerView` 切换为纯内存 `af-metadata/meter` 音频电平采样（零 `meter-*.txt` 落盘）；`SystemMetricsService` 切换为单常驻 `nvidia-smi --loop-ms=2000` 进程 + `ProcessJobGuard` 与无卡熔断；剪辑台复用内存已加载弹幕生成波形密度、缓存指纹纳入 `.jsonl` 元数据、`.wf.json`/`.asr.json` 200 文件淘汰、补齐 `ProcessJobGuard` 并增加 `ClipTimelineControl` 静态 `StreamGeometry` 图层缓存；`DanmakuManager` 启动清理 >30 天未绑定高能事件并引入 `BoundedUniqueCounter` 有界独轮车去重；从 `MainWindowViewModel` 抽离 `WorkspaceFocusMuteCoordinator`；SQLite 合并建表迁移事务 + WAL `synchronous=NORMAL` 并清理慢测试探测超时，使 `Desktop.Tests` 由 123s 提速至 23s | `WorkspacePlayerManagerTests`、`RoomCatalogViewModelTests`、`AudioMeterLogicTests`、`SystemMetricsServiceTests`、`WaveformServiceTests`、`ClipTimelineViewLogicTests`、`HighlightEventRepositoryTests`、`BoundedUniqueCounterTests`、`WorkspaceFocusMuteCoordinatorTests`（+29） |
