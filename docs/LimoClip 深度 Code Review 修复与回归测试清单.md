# LimoClip (`8788aaf`) 深度 Code Review 修复与回归测试清单

* **审查基线**：`8788aaf40739246b58c397577462243e0759483a`（完成 v4 架构整顿与模块解耦后的快照）
* **覆盖范围**：3 大批次共 18 个核心文件（工程 CI / 组合根 / 录制引擎与合并偏移 / 播放器双接口与 MPV 宿主 / 工作区与主窗口 / 剪辑台与边录边剪 / 弹幕管理器与抖音、斗鱼客户端）
* **缺陷统计**：共 **29 项**（其中 **P0 高危止血项 8 个**、**P1 资源泄漏与并发竞态项 14 个**、**P2 边界交互与工程细节项 7 个**）
* **推进纪律**：
  1. 建议严格拆分为 **3 个独立 PR** 顺序推进，避免单次改动横跨过多并发状态机。
  2. 每个修复项先写能复现问题的红灯单元测试（或补充断言），修复转绿后再跑全量 `dotnet test -c Release` 与真机冒烟。
  3. 严守既有红线：**不引入新 NuGet 包**（保持离线可构建）；触及 `LIVEMONITOR_DB` 的测试必须挂载 `[Collection(AppServicesDatabaseCollection.Name)]`。

---

## PR 1：P0 止血级状态篡改、数据重置与断线僵死修复（共 8 项）

本批次聚焦会导致**用户已编辑状态/ASR 结果丢失、健康录制/播放被幽灵信号误杀、弹幕静默断线永不重连、方案切换失效**的 P0 缺陷。

### 1.1 [P0] `ClipStudioViewModel.RefreshSessionsAsync` 恢复选中项未受 `_suppressSessionOpen` 保护，导致切回剪辑台清空选区与 ASR
* **定位**：`src/LiveMonitor.Desktop/ViewModels/ClipStudioViewModel.cs`（`RefreshSessionsAsync`）
* **根因**：`Sessions.Clear()` 在 `_suppressSessionOpen = true` 块内执行，会将 `SelectedSession` 置为 `null`；但在 `finally` 把 `_suppressSessionOpen` 恢复为 `false` **之后**，才执行 `SelectedSession = Sessions.FirstOrDefault(...)`。引用变化触发 setter 内的 `_ = OpenSessionAsync(value.Session)`，导致：① 切回剪辑台标签页时全量重载视频，选区被重置为 `[0, Duration]` 且 `Asr.Reset()` 清空付费转写结果；② 边录边剪自然结束 `CompleteAsync` 刚恢复的选区与播放位置被几毫秒后的后台重开冲掉。
* **修复动作**：
  - [x] 将 `if (previousId is { } id) { SelectedSession = Sessions.FirstOrDefault(item => item.Session.Id == id); }` 移入 `_suppressSessionOpen = true` 的 `try` 块内部。
  - [x] 额外防御：在 `SelectedSession` setter 触发自动打开前，若 `_currentSession?.Id == value.Session.Id && HasVideo`（同一场次已加载且状态未变），跳过重复 `OpenSessionAsync`。
* **回归单测（`ClipStudioViewModelTests.cs`）**：
  - [x] `RefreshSessionsAsync_WhenSessionAlreadyOpen_PreservesInOutSelectionAndAsrState`：打开某场次并设置自定义入出点 `[10s, 25s]`，调用 `RefreshSessionsAsync()`，断言 `LoadVideoRequested` 未再次触发且 `InPoint == 10s`、`OutPoint == 25s`。
  - [x] `LiveSessionCompleteAsync_AfterRefreshSessions_KeepsRestoredSelectionAndPosition`：模拟 live 结束切离线，断言最终 `InPoint`/`OutPoint`/`Position` 保持结束前快照而非被重置为 `0`。

### 1.2 [P0] `ClipStudioViewModel.OpenVideoCoreAsync` 在 `LoadHighlightsAsync` 吞掉取消异常后缺少版本守卫，旧加载反向覆盖新视频
* **定位**：`src/LiveMonitor.Desktop/ViewModels/ClipStudioViewModel.cs`（`OpenVideoCoreAsync`、`LoadHighlightsAsync`）
* **根因**：`LoadHighlightsAsync` 内部 `catch (OperationCanceledException) { }` 吞掉了取消异常且未在写 `Highlights` 前检查 `ct.IsCancellationRequested`；`OpenVideoCoreAsync` 在 `await LoadHighlightsAsync(...)` 返回后未检查 `version != _loadVersion || _disposed`，直接继续执行 `LoadVideoRequested?.Invoke(videoPath)` 与状态栏更新。
* **修复动作**：
  - [x] 在 `LoadHighlightsAsync` 的 `await _highlights.GetByRecordingSessionAsync(...)` 之后立即检查 `if (ct.IsCancellationRequested || _disposed) return;`。
  - [x] 在 `OpenVideoCoreAsync` 的 `await LoadHighlightsAsync(...)` 之后立即补上 `if (version != _loadVersion || _disposed) return;`。
* **回归单测（`ClipStudioViewModelTests.cs`）**：
  - [x] `OpenSessionAsync_RapidSwitchDuringHighlightLoad_OnlyLoadsLatestVideo`：用 `TaskCompletionSource` 卡住第一场次的 `GetByRecordingSessionAsync`，期间打开第二场次，随后放行第一场次，断言最终 `CurrentVideoPath`、`Highlights` 与最后一次 `LoadVideoRequested` 均属于第二场次。

### 1.3 [P0] `DouyuDanmakuClient` 服务端优雅关闭（EOF）不触发 `Disconnected`，且将 `ConnectAsync` 外部取消令牌绑入常驻循环
* **定位**：`src/LiveMonitor.Plugins.Douyu/DouyuDanmakuClient.cs`（`ConnectAsync`、`RunReceiveLoopAsync`）
* **根因**：① `ReadExactAsync` 读到 0 字节返回 `false` 时直接 `break` 正常退出 `try` 块，不进 `catch`，上层 `DanmakuManager` 收不到 `Disconnected` 事件；② `ConnectAsync(cancellationToken)` 创建了未释放的 `CreateLinkedTokenSource(_cts.Token, cancellationToken)` 传给后台收包与心跳循环，调用方连接超时令牌一旦在连上后到期，两条后台循环会静默退出且永不重连。
* **修复动作**：
  - [x] `ConnectAsync` 中后台循环仅传入 `_cts.Token`（`cancellationToken` 只用于 `ConnectAsync` 握手与首包 `loginreq` 发送）。
  - [x] 引入 `private int _disconnectedRaised;` 原子门禁（`ConnectAsync` 成功时置 `0`），新增 `NotifyDisconnected(Exception? error)` 并关闭底层 Socket 唤醒另一条循环。
  - [x] `RunReceiveLoopAsync` 中当 `!read` 时记录 `failure = new EndOfStreamException("斗鱼弹幕服务端关闭了连接。")` 并 `break`，在 `finally` 中当 `!_disconnectRequested` 时统一调用 `NotifyDisconnected(failure)`。
* **回归单测（`Douyu/DouyuDanmakuClientTests.cs`）**：
  - [x] `RunReceiveLoopAsync_WhenStreamReachesEof_RaisesDisconnectedOnce`：注入读完一帧 `loginres` 后返回 `0` 字节的内存流，断言 `Disconnected` 准确触发 1 次。
  - [x] `ConnectAsync_CallerTokenCanceledAfterConnected_DoesNotKillBackgroundLoops`（或针对生命周期令牌的等价验证）。

### 1.4 [P0] `RecordingSessionWorker` 录制器事件未退订 + 续段重试未重置 `_recorderExited`，导致新起流分段被幽灵退出信号误杀
* **定位**：`src/LiveMonitor.Media/Recording/RecordingSessionWorker.cs`（`SubscribeRecorder`、`TryStartNextPartAsync`）
* **根因**：全类无 `UnsubscribeRecorder`；且 `TryStartNextPartAsync` 仅在 `for` 重试循环外清了一次 `_recorderExited = false`。若第 0 次续段尝试启动失败或 `DisposeAsync` 触发了 `OnRecorderExited` 将 `_recorderExited` 置回 `true`，第 1 次尝试成功起流时未在锁内重置 `_recorderExited = false`，下一轮 `MonitorAsync` 会将刚健康运行的录制器当作已退出流销毁重开。
* **修复动作**：
  - [x] 将事件绑定改为捕获当前实例局部变量的委托（或在回调开头 `lock (_sync)` 校验 `if (!ReferenceEquals(senderRecorder, _recorder)) return;`），并在每次 `recorder.DisposeAsync()` 前显式解绑事件。
  - [x] 在 `TryStartNextPartAsync` 新录制器 `StartAsync` 成功的 `lock (_sync)` 块内显式重置 `_recorderExited = false; _exitCode = 0; _stderrTail = null;`。
* **回归单测（`RecordingManagerTests.cs`）**：
  - [x] `PartRestart_FirstAttemptFailsAndRaisesExited_SecondAttemptContinuesWithoutImmediateKill`：模拟第 2 段首次 `StartAsync` 触发 `OnExited` 并抛异常、二次重试成功，推进监控时钟断言第 2 段录制器持续存活未被误杀。

### 1.5 [P0] `RecordingManager.ProcessDueRetriesAsync` 跨异步间隙调用手动入口 `StartAsync`，抹除手动停止抑制并绕过自动录制开关
* **定位**：`src/LiveMonitor.Media/Recording/RecordingManager.cs`（`ProcessDueRetriesAsync`）
* **根因**：`ProcessDueRetriesAsync` 锁外查库后直接调用 `StartAsync(room, ct)`，而 `StartAsync` 顶部无条件执行 `_suppressedRooms.Remove(room.Id)` 且不检查 `RecordingTarget.AutoRecordEnabled`。异步窗口内用户若关闭了自动录制或手动停录，后台到期续录仍会强行起录并清掉抑制状态。
* **修复动作**：
  - [x] 新增内部 `TryStartAutoRetryAsync(LiveRoom room, CancellationToken ct)`：校验 `target is { AutoRecordEnabled: true }`、在 `lock (_gate)` 内二次确认 `_retries.ContainsKey(room.Id) && !_suppressedRooms.Contains(room.Id)`，解析 `provider` / `cookie` / `status`（若 `!status.IsLive` 则移除 `_retries` 交给常规轮询），最后调用 `StartCoreAsync`。
* **回归单测（`RecordingManagerTests.cs`）**：
  - [x] `RetryLoop_WhenAutoRecordDisabledBeforeDue_DoesNotStartRecording`
  - [x] `RetryLoop_WhenRoomManuallySuppressed_DoesNotClearSuppressionOrRestart`

### 1.6 [P0] `MainWindowViewModel.LoadProfileAsync` 原地复用分支丢弃目标分割比例与主副屏拓扑，且重建分支漏调 `NotifyProfileLoaded`
* **定位**：`src/LiveMonitor.Desktop/ViewModels/MainWindowViewModel.cs`（`LoadProfileAsync`）
* **根因**：仅凭 `HasSamePaneIds(previousLayout, layout)` 就走原地复用，完全丢弃反序列化出的目标 `layout` 树（4 格均分 ↔ 1 主 3 副 ↔ 自定义比例互切时布局与分割条完全不变，且 `SetHeroLayout` 误查 `previousLayout`）；走到下方重建分支时又漏调了 `LayoutProfiles.NotifyProfileLoaded(profile)`。
* **修复动作**：
  - [x] 平铺模式下，仅当 `HasSamePaneIds(previousLayout, layout)` **且** `IsHeroLayout == WorkspaceDockBuilder.ContainsDockId(layout, "workspace-hero")` **且** `WorkspaceDockBuilder.TryApplyProportions(previousLayout, layout)` 成功时才走原地复用，并在复用分支末尾触发 `ProportionsRestored?.Invoke(this, EventArgs.Empty)`；否则走重建分支。
  - [x] 原地复用分支中将 `profile.Slots.ToDictionary(...)` 改为防重复键的 `GroupBy(s => s.PaneId).ToDictionary(g => g.Key, g => g.First())`。
  - [x] 重建分支补齐 `LayoutProfiles.NotifyProfileLoaded(profile)`，并清理已被 `DisposePlayers(previousLayout)` 覆盖的无用 `transferred` 与 `diff.Removed` 死代码。
* **回归单测（`MainWindowViewModelTests.cs` / `ProfileSwitchHostTests.cs`）**：
  - [x] `LoadProfileAsync_SameFourPanesGridToHero_RebuildsHeroTopology`
  - [x] `LoadProfileAsync_SameFourPanesDifferentProportions_AppliesNewProportionsAndRaisesRestored`
  - [x] `LoadProfileAsync_DifferentPaneCount_NotifiesLayoutProfilesLoaded`

### 1.7 [P0] `MpvPlayerView` 与 `LocalClipPlayerView` 并发起播/重载无版本号保护，孤儿 `_loadTcs` 超时后篡改正常播放状态
* **定位**：
  * `src/LiveMonitor.Desktop/Player/MpvPlayerView.axaml.cs`（`PlayAsyncCore`）
  * `src/LiveMonitor.Desktop/Player/LocalClipPlayerView.axaml.cs`（`LoadAsyncCore`、`ReloadAtPositionAsync`）
* **根因**：新请求直接覆盖 `_loadTcs = loadTcs` 而未取消旧 `TaskCompletionSource`；旧请求的 20 秒超时定时器到期后抛 `TimeoutException`，在无版本号校验的 `catch` 中把正在正常播放的画面直接改为 `PlayerState.Failed` / `ClipPlayerState.Failed`。
* **修复动作**：
  - [x] 在两个播放器视图中分别引入 `private long _loadGeneration;`。
  - [x] 每次进入加载/起播/重载时：`var gen = ++_loadGeneration; _loadTcs?.TrySetCanceled(); _loadTcs = loadTcs;`。
  - [x] 在 `OnFileLoaded` / `OnEndFile` 及所有 `catch` 分支更新状态前校验 `if (gen != Volatile.Read(ref _loadGeneration)) return;`。
* **回归单测（可抽入 `ClipPlaybackStateLogicTests.cs` 或新增加载代际协调单测）**：
  - [x] 验证第二次加载取代第一次加载后，第一次加载超时或取消不会修改当前状态或触发 `PlaybackFailed`。

### 1.8 [P0] `LiveSessionCoordinator` 同步任务未绑定实时会话取消令牌，切离线后在途同步反向覆盖成片波形与状态
* **定位**：`src/LiveMonitor.Desktop/ViewModels/LiveSessionCoordinator.cs`（`SyncManualAsync`、`AutoSyncAsync`、`SyncCoreAsync`、`ExtractWaveformAsync`、`Dispose`）
* **根因**：同步传 `CancellationToken.None` 且跨多个 `await` 未复查会话活跃度与 `SessionId`，`CompleteAsync` 切回离线成片后，慢速返回的在途同步会覆盖完整录像波形并触发重载；`Dispose` 释放 `_waveformGate` 后在途任务 `finally` 调 `Release()` 会抛 `ObjectDisposedException`。
* **修复动作**：
  - [x] 维护会话级 `CancellationTokenSource? _sessionCts`（在 `OpenAsync` 重建，在 `StopAutoSync` / `CompleteAsync` / `Dispose` 取消）。
  - [x] `SyncManualAsync` 与 `AutoSyncAsync` 传入 `_sessionCts.Token`；`SyncCoreAsync` 开头记录 `expectedSessionId = _session.Info?.SessionId`，在每个 `await` 返回后校验 `!ct.IsCancellationRequested && _session.IsActive && _session.Info?.SessionId == expectedSessionId`。
  - [x] `ExtractWaveformAsync` 的 `finally` 中对 `_waveformGate.Release()` 捕获 `ObjectDisposedException`。
* **回归单测（`LiveSessionCoordinatorTests.cs` / `LiveSessionCoordinatorCompleteTests.cs`）**：
  - [x] `SyncManualAsync_WhenSessionCompletesMidSync_AbortsWithoutOverwritingOfflineState`
  - [x] `Dispose_WhileExtractWaveformInFlight_DoesNotThrowObjectDisposedException`

---

## PR 2：P1 资源泄漏、合并容错与并发退出竞态修复（共 12 项）

本批次消除磁盘文件残留（GB 级分片与音频电平文件）、大文件合并超时死锁、半开连接空转与进程退出竞态。

### 2.1 [P1] 单分片调用 `RetryMergeAsync` 会将数据库录像时长清零为 `0`，且与 `DeleteSessionAsync` 缺并发互斥
* **定位**：`src/LiveMonitor.Media/Recording/RecordingManager.cs`（`RetryMergeAsync`、`FindRecordedParts`）、`SegmentMerger.cs`（`MeasureDurationsAsync`）
* **修复动作**：
  - [x] `MeasureDurationsAsync` 移除 `segments.Count <= 1` 的无条件跳过：当 `segments.Count == 1` 时同样执行 `TryMeasureDurationAsync`（既测出真实时长回填 `Duration`，又拦截写坏的残缺单分片）。
  - [x] 在 `RecordingManager` 增加 `HashSet<Guid> _mergingSessions`（受 `_gate` 保护）：`RetryMergeAsync` 与 `DeleteSessionAsync` 同时检查 `_active` 与 `_mergingSessions`，防止同一会话并发合并或边合并边删除。
* **回归单测（`SegmentMergerTests.cs`、`RecordingManagerTests.cs`）**：
  - [x] `RetryMergeAsync_SinglePartWithZeroInitialDuration_ProbesAndPersistsActualDuration`
  - [x] `RetryMergeAsync_ConcurrentCallsForSameSession_RejectsSecondCall`

### 2.2 [P1] `DeleteSessionAsync` 漏删 `.partNNN` 分片与 `.offsets.json`，且崩溃恢复未统计分片体积
* **定位**：`src/LiveMonitor.Media/Recording/RecordingManager.cs`（`DeleteSessionAsync`、`RecoverUnfinishedSessionsAsync`）
* **修复动作**：
  - [x] `DeleteSessionAsync` 中当视频目录存在时，调用 `FindRecordedParts(session.VideoFilePath, dir)` 将所有残留 `.partNNN` 加入 `DeleteFileIfExists(..., failures)`，并在删库前调用 `SegmentOffsetMapFile.TryDelete(session.VideoFilePath)`。
  - [x] `RecoverUnfinishedSessionsAsync` 当最终 `VideoFilePath` 长度为 `0` 时，累加同目录下 `FindRecordedParts` 的分片总字节数更新 `session.FileSizeBytes`。
* **回归单测（`RecordingManagerTests.cs`）**：
  - [x] `DeleteSessionAsync_UnmergedFailedSession_DeletesAllPartFilesAndSidecar`
  - [x] `InitializeAsync_UnfinishedSessionWithPartFiles_RecoversTotalPartFileSize`

### 2.3 [P1] `FfmpegSegmentMerger` 超时硬编码死锁在 92 秒、非原子直接覆盖目标文件且未接入 `ProcessJobGuard`
* **定位**：`src/LiveMonitor.Media/Recording/SegmentMerger.cs`
* **修复动作**：
  - [x] 构造函数增加可选 `ProcessJobGuard? jobGuard = null`（由 `RecordingManager` 传入 `_jobGuard`），在 `TryMeasureDurationAsync` 与 `RunFfmpegAsync` 的 `process.Start()` 后调用 `jobGuard?.TryAssign(process)`。
  - [x] 两个 FFmpeg 启动参数均补上 `-nostdin`；`TryMeasureDurationAsync` 将 `-map 0:v:0` 改为 `-map 0:v:0? -map 0:a:0?` 兼容纯音频流。
  - [x] `TryMergeCoreAsync` 先输出到临时路径 `var tempOutputPath = outputPath + ".merging.tmp";`，校验退出码为 `0` 且 `TryGetFileLength(tempOutputPath) > 0` 后，执行 `File.Move(tempOutputPath, outputPath, overwrite: true)` 再删原分片；`finally` 中 `TryDelete(tempOutputPath)`。
  - [x] 超时公式改为按总字节数估算（按保底 `20 MB/s` 磁盘吞吐计算：`Math.Clamp(120 + totalSize / (20L * 1024 * 1024), 120, 3600)` 秒）。
* **回归单测（`SegmentMergerTests.cs`）**：
  - [x] `MergeAsync_WhenFfmpegFails_DoesNotLeavePartialTargetFileOnDisk`
  - [x] `MergeAsync_AudioOnlySegments_MeasuresAndMergesSuccessfully`

### 2.4 [P1] `MpvPlayerView` 音频电平临时文件因释放顺序颠倒永久泄漏，且暂停/后台态仍在 UI 线程每 120ms 读盘
* **定位**：`src/LiveMonitor.Desktop/Player/MpvPlayerView.axaml.cs`（`Dispose`、`UpdateAudioMeter`、`CreateAudioMeterPath`）
* **修复动作**：
  - [x] `Dispose()` 中先记录 `var meterPath = _audioMeterPath; _audioMeterPath = null;`，将文件删除移到后台 `_disposeTask` 的 `context.Dispose()` **完成之后**执行；同时在 `Dispose()` 中退订 `context.StartFile / FileLoaded / EndFile` 并补齐 `RefreshRequested = null;`。
  - [x] 应用启动首次解析 `audio-meter` 目录时，顺手清理超过 1 小时未修改的历史孤儿 `meter-*.txt`（忽略被其他实例占用的文件）。
  - [x] `UpdateAudioMeter()` 顶部增加 `if (_paused) { _audioMeterLevel = 0; AudioMeter.Level = 0; return; }`，避免焦点全屏后台暂停或用户暂停时继续高频打开文件。
* **回归单测（`Player/AudioMeterLogicTests.cs` 或集成测试）**：
  - [x] 验证 `MpvPlayerView`（或清理辅助函数）清理陈旧 `meter-*.txt` 的行为。

### 2.5 [P1] `DouyinDanmakuClient` 心跳在非 `Open` 状态空转不触发断线，且 `ConnectAsync` 吞改外部 `OperationCanceledException`
* **定位**：`src/LiveMonitor.Plugins.Douyin/DouyinDanmakuClient.cs`（`ConnectAsync`、`HeartbeatLoopAsync`、`SendAsync`）
* **修复动作**：
  - [x] `ConnectAsync` 在 `catch (Exception ex)` 之前补上 `catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _lifetime.IsCancellationRequested)` 分支：清理 `connection`、将 `_state` 置回 `0` 后直接 `throw;`，保留标准取消类型。
  - [x] `HeartbeatLoopAsync` 每次循环检查 `var conn = _connection; if (conn is null || conn.State != WebSocketState.Open) throw new WebSocketException("抖音弹幕连接已不再处于打开状态。");`，确保半死连接必进 `catch` 触发 `NotifyDisconnected` + `AbortConnection()`。
* **回归单测（`Douyin/DouyinDanmakuClientTests.cs`）**：
  - [x] `HeartbeatLoop_WhenSocketStateBecomesAborted_RaisesDisconnected`
  - [x] `ConnectAsync_WhenCallerTokenCanceled_ThrowsOperationCanceledException`

### 2.6 [P1] `DouyuDanmakuClient._joinDeadline` 在构造时提前计时，且黑洞连接无首包读取超时
* **定位**：`src/LiveMonitor.Plugins.Douyu/DouyuDanmakuClient.cs`
* **修复动作**：
  - [x] 将 `_joinDeadline` 初始化移入 `ConnectAsync`（与 `RunReceiveLoopAsync` 开头兜底 `_joinDeadline = DateTimeOffset.UtcNow.Add(JoinGroupTimeout)`）。
  - [x] 在 `!joined` 阶段，使用 `CancellationTokenSource.CreateLinkedTokenSource(ct)` + `CancelAfter(JoinGroupTimeout)` 包裹 `ReadExactAsync`，若因该超时取消则抛出 `TimeoutException("斗鱼弹幕登录超时（未收到 loginres）。")` 触发断线重连。
* **回归单测（`Douyu/DouyuDanmakuClientTests.cs`）**：
  - [x] `RunReceiveLoopAsync_ConstructedLongBeforeStart_DoesNotFalseTimeoutOnFirstPacket`
  - [x] `RunReceiveLoopAsync_BlackholeStreamWithoutLoginRes_TimesOutAndRaisesDisconnected`

### 2.7 [P1] `LocalClipPlayerView` 重载期间位置轮询抢写归零、`force-seekable` 污染离线文件及首帧弹幕未暂停
* **定位**：`src/LiveMonitor.Desktop/Player/LocalClipPlayerView.axaml.cs`
* **修复动作**：
  - [x] `ReloadAtPositionAsync` 开始前 `_positionTimer.Stop()`，在 `seek` 下发并恢复状态后再 `_positionTimer.Start()`。
  - [x] `LoadAsync`（普通离线入口）在调用 `LoadAsyncCore` 前显式重置 `context.SetOptionString("force-seekable", "no")`（带 `try/catch` 回退 `SetPropertyFlag("force-seekable", false)`）。
  - [x] `LoadAsyncCore` 首帧暂停进入 `Ready` 状态时同步设置 `DanmakuLayer.IsPaused = true;`。
  - [x] `Dispose()` 中在释放 `context` 前退订 `StartFile` / `FileLoaded` / `EndFile`。
* **回归单测**：
  - [x] 核查 `ClipPlaybackStateLogic` 在 `Ready` 状态下的暂停一致性。

### 2.8 [P1] `RecordingManager.DisposeAsync` 串行停录易击穿 `AppServices` 5 秒预算，且收尾未复查中途停止意图
* **定位**：`src/LiveMonitor.Media/Recording/RecordingManager.cs`（`DisposeAsync`、`MaybeScheduleRetryAsync`）、`RecordingSessionWorker.cs`（`FinalizeAsync`）
* **修复动作**：
  - [x] `RecordingManager.DisposeAsync` 对所有活跃 `workers` 使用 `Task.WhenAll(workers.Select(StopAndFinalizeWorkerAsync))` **并行**执行优雅停止与分片合并收尾。
  - [x] `MaybeScheduleRetryAsync` 开头增加 `if (Volatile.Read(ref _disposed) != 0) return;`。
  - [x] `RecordingSessionWorker.FinalizeAsync` 在 `MergePartsAsync` 完成后重新计算 `userStop = requestedStop || StopRequested;`，避免自然收尾合并期间用户点停止或关窗仍被安排续录。
* **回归单测（`RecordingManagerTests.cs`）**：
  - [x] `DisposeAsync_MultipleActiveRooms_StopsAndFinalizesInParallel`
  - [x] `FinalizeAsync_WhenStopRequestedDuringMerge_TreatsAsUserStopWithoutRetry`

### 2.9 [P1] `DanmakuManager.ReleaseHandle` 后台断连任务未被跟踪，退出时与插件宿主卸载竞态
* **定位**：`src/LiveMonitor.Danmaku/DanmakuManager.cs`（`ReleaseHandle`、`DisposeAsync`）
* **修复动作**：
  - [x] 新增受 `_gate` 保护的 `HashSet<Task> _stoppingTasks = new()`；`ReleaseHandle` 启动后台 `StopSessionAsync` 时登记该 `Task`，完成后在 `ContinueWith` / `finally` 中锁内移除。
  - [x] `DisposeAsync` 在等待 `_sessions` 收尾的同时，快照并 `await Task.WhenAll(stoppingTasks)`，确保所有插件弹幕客户端彻底释放后再返回给 `AppServices.Dispose` 卸载插件 ALC。
* **回归单测（`DanmakuManagerTests.cs`）**：
  - [x] `DisposeAsync_ImmediatelyAfterHandleDispose_WaitsForClientDisconnectAndDispose`

### 2.10 [P1] `WorkspacePlayerManager` 字典跨线程无锁访问，且 `SizeChanged` 防抖覆盖手动/丢帧降级档位
* **定位**：`src/LiveMonitor.Desktop/Services/WorkspacePlayerManager.cs`
* **修复动作**：
  - [x] `WirePlayer` 中的 `StateChanged` 回调先切回 `Dispatcher.UIThread`（或对 `_retryCounts` / `_playerByPane` / `_statuses` 统一加 `lock (_gate)`）。
  - [x] 记录每个窗格的降级上限或冷却时间（如 `_downgradedMaxHeight`），`ApplyQualityAsync` 在全局 `_adaptiveQualityDegraded` 或单窗格处于丢帧降级保护期内，不得切到高于当前降级档位的清晰度，且不得清除 `_autoCompactPanes` 中记录的 15fps 保护态。
* **回归单测（`WorkspacePlayerManagerTests.cs`）**：
  - [x] `SizeChanged_WhileAdaptiveDegradedOrDropProtected_DoesNotUpgradeBackToOriginalQuality`

### 2.11 [P1] 主窗口焦点全屏（`FocusPlayer`）退出竞态误弹错误 Toast，且浮层内刷新/重连按钮无响应
* **定位**：`src/LiveMonitor.Desktop/ViewModels/MainWindowViewModel.cs`（`ToggleFocusAsync`、`ExitFocus`、`StartAsync` 联动）
* **修复动作**：
  - [x] 新增 `CancellationTokenSource? _focusCts`：`ExitFocus()` 中先取消并释放 `_focusCts`，补发 `OnPropertyChanged(nameof(ShouldPushDanmakuToTiles))`；`ToggleFocusAsync` 将 `_focusCts.Token` 传给 `Task.Delay(150, token)` 与 `player.PlayAsync(quality, token)`，捕获 `OperationCanceledException` / `ObjectDisposedException` 时静默返回。
  - [x] 为 `FocusPlayer` 订阅 `RefreshRequested` 与 `ReconnectRequested`（重新按焦点策略选画质并调用 `PlayAsync`）。
  - [x] 后台窗格在 `IsFocused` 期间若因重连/复检完成起播，自动对其补调 `SetPaused(true)` 与 `SetMute(true)`。
* **回归单测（`MainWindowViewModelTests.cs`）**：
  - [x] `ExitFocus_WhileFocusStartupDelayInFlight_DoesNotShowFailureStatus`

### 2.12 [P1] `MainWindow.axaml.cs` 自由画布切换无重入锁、画中画硬编码 `200ms` 竞态与 `_savedDockLayout` 残留
* **定位**：`src/LiveMonitor.Desktop/Views/MainWindow.axaml.cs`（`OnToggleFreeformLayout`、`OnFreeformPipPreset`、`LeaveFreeformHostAsync`）
* **修复动作**：
  - [x] 增加 `private bool _switchingWorkspaceHost;` 防重入守卫，将 `OnToggleFreeformLayout` 拆出可等待的 `private async Task ToggleFreeformLayoutCoreAsync()`。
  - [x] `OnFreeformPipPreset` 改为 `if (!_viewModel.IsFreeformMode) await ToggleFreeformLayoutCoreAsync();` 完成后再同步调用 `ApplyFreeformPreset`。
  - [x] 移除 `_savedDockLayout` 字段，`LeaveFreeformHostAsync` 直接绑定回 `_viewModel.Layout`，并在 `PropertyChanged` 监听 `Layout` 更新时统一调用 `EnsureSplitterTemplate()`。

---

## PR 3：P1/P2 时间轴精度、内存卫生与交互细节打磨（共 9 项）

### 3.1 [P1] 分片时间轴偏移对齐首帧 `_anchorUtc`、兼顾流内时间戳去重与跳段弹幕空档识别
* **定位**：`src/LiveMonitor.Media/Recording/RecordingSessionWorker.cs`（`CaptureCurrentPart`）、`SegmentMerger.cs`（`SegmentOverlapPlanner`）、`SegmentOffsetMap.cs`
* **修复动作**：
  - [x] `RecordingSessionWorker` 在新分片起流成功或首帧到达时记录分片起点，计算 `StartOffset` 时优先以 `_anchorUtc ?? _recordingStartUtc` 为零点基准，与 `.jsonl` 弹幕及高能偏移对齐。
  - [x] `SegmentOverlapPlanner.ComputeStartTrims` 当墙钟算出的 `overlap <= MinimumTrimSeconds` 但相邻两段均具备连续有效的 `SourceTimelineStartSeconds` 且流内时间戳显示存在回退重叠时，取流内重叠量兜底裁剪 CDN 缓存 GOP。
  - [x] `SegmentOffsetMap` 新增 `TryMapOffset(TimeSpan originalOffset, out TimeSpan mappedOffset, out bool isInSkippedGap)`：高能标记跳转继续使用 `MapOffset`（贴合接缝），而剪辑台弹幕映射过滤掉 `isInSkippedGap == true` 的孤立跳段弹幕，防止损坏分片跳过处单帧堆积数百条弹幕。
* **回归单测（`SegmentOverlapPlannerTests.cs`、`ClipStudioPresentationLogicTests.cs`）**：
  - [x] `ComputeStartTrims_WallClockNoOverlapButStreamPtsOverlaps_TrimsDuplicateGop`
  - [x] `MapDanmakuOffsets_WhenMiddleSegmentSkipped_DropsGapDanmakuInsteadOfPilingAtSeam`

### 3.2 [P2] `RecordingSessionWorker` 弹幕句柄退订与卡死分支 `_jsonl` 原子释放
* **定位**：`src/LiveMonitor.Media/Recording/RecordingSessionWorker.cs`（`DetachDanmaku`、`MonitorAsync`、`FinalizeAsync`）
* **修复动作**：
  - [x] `DetachDanmaku()` 在 `handle.Dispose()` 前先执行 `handle.MessagesReceived -= OnDanmakuBatch;`。
  - [x] 抽出 `CloseDanmakuRecorderAsync()`：先 `DetachDanmaku()`，再用 `Interlocked.Exchange(ref _jsonl, null)` 原子取出并 `DisposeAsync()`，供 `CleanupStartFailureAsync`、`MonitorAsync`（卡死分支）与 `FinalizeAsync` 统一复用。

### 3.3 [P2] `MainWindowViewModel._wiredTiles` 退订清理，消除长生命周期窗格引用滞留
* **定位**：`src/LiveMonitor.Desktop/ViewModels/MainWindowViewModel.cs`（`WireTileInteractions`、`DisposePlayers`）
* **修复动作**：
  - [x] 新增 `UnwireTileInteractions(IRootDock? layout)`，退订 `FocusRequested` / `RemoveRequested` / `SwapRequested` 并从 `_wiredTiles` 移除，在 `DisposePlayers` 与 `RemoveRoomFromWorkspaceAsync` 中调用。

### 3.4 [P2] 全局静音快照 `_masterMuteSnapshot` 改为按 `LiveRoomId` 索引
* **定位**：`src/LiveMonitor.Desktop/ViewModels/MainWindowViewModel.cs`（`ToggleMasterMute`）
* **修复动作**：
  - [x] 将 `_masterMuteSnapshot` 从 `Dictionary<string, bool>`（按 `PaneId`）改为 `Dictionary<Guid, bool>`（按 `LiveRoomId`），焦点浮层单独用 `bool _masterMuteFocusWasMuted` 记录；全局静音开启期间新加入或互换的窗格默认保持静音。

### 3.5 [P2] 主窗口 `async void` 异常兜底与 `DanmakuManager` 事件退订
* **定位**：`src/LiveMonitor.Desktop/ViewModels/MainWindowViewModel.cs`（`StartRoomStatusMonitor`、`OnTileSwapRequested`、`OnTileRemoveRequested`、`Dispose`）
* **修复动作**：
  - [x] `_roomStatusTimer.Tick` 及窗格交互丢弃任务统一包入带 `try/catch (Exception)` 的私有包装方法。
  - [x] `Dispose()` 中在 `_services.Dispose()` 之前退订 `_services.Danmaku.HighlightTriggered -= OnDanmakuHighlightTriggered` 与 `_services.Danmaku.UnicycleBlockedUserCountChanged -= SetUnicycleBlockedUserCount`。

### 3.6 [P2] `ClipStudioViewModel` 边录边剪快捷设点上界对齐 `SafeClipDuration` 及初期选区自动展开
* **定位**：`src/LiveMonitor.Desktop/ViewModels/ClipStudioViewModel.cs`（`SetInFromPosition`、`SetOutFromPosition`、`JumpToHighlight`、`LiveSessionSyncHost.ApplyProgress`）
* **修复动作**：
  - [x] `SetInFromPosition`、`SetOutFromPosition` 与 `JumpToHighlight` 将 `_duration` 替换为 `ClipSelectionLogic.UpperBound(IsLiveSession, SafeClipDuration, _duration)`。
  - [x] 当刚进入边录边剪时因前 5 秒缓冲导致 `_outPoint == TimeSpan.Zero`，首次同步使 `SafeClipDuration >= ClipSelectionLogic.MinSelection` 时自动将选区扩展为 `[0, SafeClipDuration]`。

### 3.7 [P2] `MainWindow.axaml.cs` 剪辑台侧栏按钮拦截、Tunnel 快捷键修饰键过滤与 `OnSettings` 异常保护
* **定位**：`src/LiveMonitor.Desktop/Views/MainWindow.axaml.cs`
* **修复动作**：
  - [x] `OnToggleSidebar` 改为 `if (_viewModel?.IsRecordingCenterVisible == true || _viewModel?.IsClipStudioVisible == true) return;`。
  - [x] 剪辑台快捷键在存在 `KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta` 时放行不拦截，并改用 `RoutingStrategies.Tunnel` 注册窗口级按键监听（过滤 `TextBox` / `ComboBox` / `Slider` 拖拽态），避免子按钮吞掉 `Space`。
  - [x] `OnSettings` 将末尾 `await _viewModel.ApplyDanmakuMasterSettingAsync();` 一并移入 `try/catch` 块内。

### 3.8 [P2] CI 工作流 `tools/` 缓存键纳入 `tools/cacert.crt` 并避免多工程 `.trx` 同名覆盖
* **定位**：`.github/workflows/ci.yml`
* **修复动作**：
  - [x] 将 `tools` 缓存键改为 `tools-win-${{ hashFiles('scripts/fetch-tools.ps1', 'tools/cacert.crt') }}`，防止单独更新受 Git 跟踪的 `cacert.crt` 后被旧缓存解压覆盖。
  - [x] 将 `--logger "trx;LogFileName=test-results.trx"` 改为 `--logger trx`（由 vstest 按工程名与时间戳自动生成唯一文件名，上传通配符 `**/TestResults/*.trx` 保持不变）。

### 3.9 [P2] 消除重连策略命名歧义与整理 `Desktop/ViewModels/` 平铺文件目录（可选清洁项）
* **定位**：`src/LiveMonitor.Desktop/Services/PlayerReconnectPolicy.cs`、`src/LiveMonitor.Desktop/ViewModels/`
* **修复动作**：
  - [x] 将播放器专用的 `ReconnectPolicy` 重命名为 `PlayerReconnectPolicy`（与 `DanmakuReconnectPolicy` 明确区分）。
  - [x] 按需将 `Desktop/ViewModels/` 下平铺文件按领域归入 `ClipStudio/`、`Settings/`、`Recording/`、`Workspace/` 四组子目录（根目录仅保留跨领域通用格式化类 `PlatformBadgeFormat.cs` 与 `TimeCodeFormat.cs`；保持文件内 `namespace LiveMonitor.Desktop.ViewModels;` 不变，零侵入免改全局引用）。