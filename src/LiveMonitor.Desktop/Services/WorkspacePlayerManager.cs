using Avalonia.Threading;
using LiveMonitor.Core.Enums;
using LiveMonitor.Core.Models;
using LiveMonitor.Desktop.Player;
using LiveMonitor.Desktop.ViewModels;

namespace LiveMonitor.Desktop.Services;

/// <summary>
/// 按窗格管理 <see cref="IWorkspacePlayer"/> 句柄。窗格从 Dock 树上摘下时播放器不销毁，
/// 只有关闭方案/显式移除（<see cref="RemovePlayer"/>）时才 Dispose，避免拖拽换位把正在播放的流杀掉。
/// 句柄由本类独占创建与跟踪，创建入口是可注入工厂，测试可替换为假播放器而不启动 mpv。
/// 可回放 seek（进度条）属于播放器视图内部 chrome，不在此契约内。
/// </summary>
public sealed class WorkspacePlayerManager : IDisposable
{
    private sealed record DropBaseline(long Drops, DateTimeOffset SampledAt, int BadCycles);

    private sealed record CachedRoomStatus(RoomStatus Status, DateTimeOffset FetchedAt, string RawUrl, string? Cookie);

    private readonly AppServices _services;
    private readonly Dictionary<string, CancellationTokenSource> _starts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _offlinePolls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _qualityDebounces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RoomStatus> _statuses = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, CachedRoomStatus> _statusCache = new();
    private readonly Dictionary<string, Guid> _roomByPane = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DropBaseline> _dropBaselines = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _retryCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _retryDelays = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IWorkspacePlayer> _playerByPane = new(StringComparer.Ordinal);
    private readonly Func<IWorkspacePlayer> _createPlayer;
    private readonly SemaphoreSlim _parseGate = new(4, 4);
    private readonly DispatcherTimer _dropTimer;
    private readonly object _gate = new();
    private readonly HashSet<string> _autoCompactPanes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingInitialPanes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _downgradedMaxHeights = new(StringComparer.Ordinal);
    private readonly Func<GpuLoadSnapshot>? _gpuLoad;
    private readonly Func<DateTimeOffset> _clock;
    internal static readonly TimeSpan RoomStatusCacheTtl = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan OfflinePollDelay = TimeSpan.FromSeconds(60);
    private bool _disposed;

    // 自适应画质状态：默认不压帧率；GPU 持续高负载时先压帧率（紧凑模式），仍不够再降一档画质；
    // 负载健康约 30 秒后自动解除压缩并尝试升回策略目标画质。每周期 2 秒（InspectDrops 节拍）。
    private int _pressureCycles;
    private int _healthyCycles;
    private bool _adaptiveCompact;
    private bool _adaptiveQualityDegraded;

    public WorkspacePlayerManager(AppServices services)
        : this(services, static () => new MpvPlayerView(), null, null)
    {
    }

    /// <summary>
    /// 测试/宿主接缝：注入假播放器工厂避免启动真实 mpv，并可注入 GPU 负载采样与测试时钟。
    /// </summary>
    internal WorkspacePlayerManager(
        AppServices services,
        Func<IWorkspacePlayer> createPlayer,
        Func<GpuLoadSnapshot>? gpuLoadProvider = null,
        Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(createPlayer);
        _services = services;
        _createPlayer = createPlayer;
        _gpuLoad = gpuLoadProvider;
        _clock = clock ?? (static () => DateTimeOffset.UtcNow);
        _dropTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _dropTimer.Tick += (_, _) => InspectDrops();
        _dropTimer.Start();
    }

    internal void InvalidateRoomStatusCache(Guid liveRoomId)
    {
        if (liveRoomId == Guid.Empty)
        {
            return;
        }

        lock (_gate)
        {
            _statusCache.Remove(liveRoomId);
        }
    }

    internal bool? TryGetKnownLiveStatus(Guid liveRoomId)
    {
        if (liveRoomId == Guid.Empty || _disposed)
        {
            return null;
        }

        lock (_gate)
        {
            foreach (var (paneId, player) in _playerByPane)
            {
                if (_roomByPane.TryGetValue(paneId, out var trackedRoomId)
                    && trackedRoomId == liveRoomId
                    && player.State == PlayerState.Playing)
                {
                    return true;
                }
            }

            if (_statusCache.TryGetValue(liveRoomId, out var cached)
                && _clock() - cached.FetchedAt <= RoomStatusCacheTtl)
            {
                return cached.Status.IsLive;
            }
        }

        return null;
    }

    private bool TryGetCachedLiveRoomStatus(Guid liveRoomId, string rawUrl, string? cookie, out RoomStatus status)
    {
        lock (_gate)
        {
            if (_statusCache.TryGetValue(liveRoomId, out var cached)
                && cached.Status.IsLive
                && cached.Status.AvailableQualities.Count > 0
                && _clock() - cached.FetchedAt <= RoomStatusCacheTtl
                && string.Equals(cached.RawUrl, rawUrl, StringComparison.Ordinal)
                && string.Equals(cached.Cookie, cookie, StringComparison.Ordinal))
            {
                status = cached.Status;
                return true;
            }
        }

        status = null!;
        return false;
    }

    private void CacheRoomStatus(Guid liveRoomId, string rawUrl, string? cookie, RoomStatus status)
    {
        if (liveRoomId == Guid.Empty)
        {
            return;
        }

        lock (_gate)
        {
            _statusCache[liveRoomId] = new CachedRoomStatus(status, _clock(), rawUrl, cookie);
        }
    }

    /// <summary>
    /// 工作区窗格播放器进入 Playing 状态时的通知：
    /// 供主窗口在焦点全屏期间对重连/复检后新起播的后台窗格补做静音与暂停，防止后台解码抢占 GPU。
    /// </summary>
    internal Action<RoomTileViewModel, IWorkspacePlayer>? PlayerBecamePlaying { get; set; }

    /// <summary>取得（必要时创建）窗格对应的播放器句柄；句柄的实现类型由创建工厂决定。</summary>
    public IWorkspacePlayer EnsurePlayer(RoomTileViewModel tile)
    {
        ArgumentNullException.ThrowIfNull(tile);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (tile.PlayerView is { } existing)
        {
            lock (_gate)
            {
                _playerByPane[tile.PaneId] = existing;
                if (tile.HasRoom && !_statuses.ContainsKey(tile.PaneId))
                {
                    _pendingInitialPanes.Add(tile.PaneId);
                }
            }

            return existing;
        }

        var player = _createPlayer();
        WirePlayer(tile, player);
        tile.PlayerView = player;
        lock (_gate)
        {
            _playerByPane[tile.PaneId] = player;
            if (tile.HasRoom)
            {
                _roomByPane[tile.PaneId] = tile.LiveRoomId;
                if (!_statuses.ContainsKey(tile.PaneId))
                {
                    _pendingInitialPanes.Add(tile.PaneId);
                }
            }
        }

        return player;
    }

    private void WirePlayer(RoomTileViewModel tile, IWorkspacePlayer player)
    {
        player.SetMute(true);
        player.StateChanged += (_, _) =>
        {
            if (player.State == PlayerState.Playing)
            {
                lock (_gate)
                {
                    _retryCounts.Remove(tile.PaneId);
                }

                CancelRetryDelay(tile.PaneId);
                CancelOfflinePoll(tile.PaneId);
                NotifyPlayerBecamePlaying(tile, player);
            }

            OnPlayerStateChanged(tile, player);
        };
        player.ReconnectRequested += (_, _) => ScheduleRetry(tile);
        player.RefreshRequested += (_, _) => _ = RefreshTileAsync(tile);
        // 尺寸变化挂在承载控件上（播放器句柄本身不保证是控件，假播放器的 View 可能为 null）。
        if (player.View is { } view)
        {
            view.SizeChanged += (_, _) => ScheduleQualityCheck(tile, player);
        }
    }

    public async Task StartAsync(RoomTileViewModel tile, CancellationToken ct = default)
    {
        if (tile.IsPlaceholder)
        {
            return;
        }

        var player = EnsurePlayer(tile);
        player.RoomTitle = tile.DisplayTitle;

        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_starts.Remove(tile.PaneId, out var previous))
            {
                previous.Cancel();
                previous.Dispose();
            }

            cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _starts[tile.PaneId] = cts;
        }

        try
        {
            var room = await _services.Rooms.GetByIdAsync(tile.LiveRoomId, cts.Token);
            if (room is null)
            {
                lock (_gate)
                {
                    _pendingInitialPanes.Remove(tile.PaneId);
                    _statuses.Remove(tile.PaneId);
                    _roomByPane.Remove(tile.PaneId);
                }

                player.ShowOffline("房间已被移除");
                return;
            }

            lock (_gate)
            {
                _roomByPane[tile.PaneId] = room.Id;
            }

            tile.Alias = room.Alias;
            tile.DisplayNumber = room.DisplayNumber;
            tile.Platform = room.Platform;
            tile.RoomId = room.RoomId;
            player.RoomTitle = tile.DisplayTitle;
            // 自定义清流没有弹幕服务：隐藏窗格内的弹幕开关，避免误导为「有弹幕但没显示」。
            player.SetDanmakuEnabled(room.Platform != PlatformType.CustomStream);

            var provider = _services.Platforms.GetProvider(room.Platform);
            var cookie = await _services.Credentials.GetCookieAsync(room.Platform, cts.Token);

            // 布局宿主切换（平铺 <-> 自由画布 / 主副屏 / 窗格互换）短时间内重建同一房间播放器时，
            // 直接复用近期解析出的直播状态，避免重复打平台接口与拉起 yt-dlp；起播失败时自动失效回源。
            RoomStatus status;
            var usedCachedStatus = TryGetCachedLiveRoomStatus(room.Id, room.RawUrl, cookie, out var cachedStatus);
            if (usedCachedStatus)
            {
                status = cachedStatus;
            }
            else
            {
                // 20~30 路同时进入时，把真正的外部解析（B站 HTTP / yt-dlp 进程）限制为 4 路并发，
                // 避免 CLI 进程风暴；播放器起播本身不占这个信号量。
                // 这里不能用 ConfigureAwait(false)：后续 SetCompactMode/ShowFailed 会直接写
                // Avalonia 控件，必须回到调用方（UI）的 SynchronizationContext。
                await _parseGate.WaitAsync(cts.Token);
                try
                {
                    status = await provider.GetRoomStatusAsync(room.RoomId, cookie, cts.Token);
                }
                finally
                {
                    try
                    {
                        _parseGate.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }

                CacheRoomStatus(room.Id, room.RawUrl, cookie, status);
            }

            async Task ApplyResolvedStatusAndPlayAsync(RoomStatus resolved, bool allowCachedRetry)
            {
                tile.Status = resolved;
                tile.StateText = resolved.IsLive ? RoomStatusText.Live : RoomStatusText.Offline;
                tile.DetailText = resolved.IsLive ? resolved.Title : RoomStatusText.OfflineDetail(OfflinePollDelay);

                if (!resolved.IsLive || resolved.AvailableQualities.Count == 0)
                {
                    lock (_gate)
                    {
                        _pendingInitialPanes.Remove(tile.PaneId);
                        _statuses[tile.PaneId] = resolved;
                    }

                    player.ShowOffline("主播未开播");
                    ScheduleOfflinePoll(tile);
                    return;
                }

                int activeRoomCount;
                lock (_gate)
                {
                    _pendingInitialPanes.Remove(tile.PaneId);
                    _statuses[tile.PaneId] = resolved;
                    _dropBaselines.Remove(tile.PaneId);
                    _downgradedMaxHeights.Remove(tile.PaneId);
                    _autoCompactPanes.Remove(tile.PaneId);
                    activeRoomCount = CountActiveRoomsLocked();
                }

                var quality = ChooseQuality(resolved, ViewHeight(player), activeRoomCount);
                if (quality is null)
                {
                    player.ShowOffline("没有可用画质");
                    return;
                }

                player.SetCompactMode(_adaptiveCompact);
                try
                {
                    await player.PlayAsync(quality, cts.Token);
                }
                catch (Exception) when (allowCachedRetry && !_disposed && !cts.IsCancellationRequested)
                {
                    InvalidateRoomStatusCache(room.Id);
                    RoomStatus refreshed;
                    await _parseGate.WaitAsync(cts.Token);
                    try
                    {
                        refreshed = await provider.GetRoomStatusAsync(room.RoomId, cookie, cts.Token);
                    }
                    finally
                    {
                        try
                        {
                            _parseGate.Release();
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                    }

                    CacheRoomStatus(room.Id, room.RawUrl, cookie, refreshed);
                    await ApplyResolvedStatusAndPlayAsync(refreshed, allowCachedRetry: false);
                    return;
                }

                if (!_disposed && player.State == PlayerState.Playing)
                {
                    NotifyPlayerBecamePlaying(tile, player);
                }

                // 起播时窗格可能还没完成布局（Bounds.Height=0），按 720P 起播；
                // 起播后拿到真实高度再纠正一次，单路/大窗才能升到原画。
                await ApplyQualityAsync(tile, player);
            }

            await ApplyResolvedStatusAndPlayAsync(status, allowCachedRetry: usedCachedStatus);
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested)
            {
                lock (_gate)
                {
                    _pendingInitialPanes.Remove(tile.PaneId);
                }
            }
        }
        catch (Exception ex) when (!_disposed)
        {
            lock (_gate)
            {
                _pendingInitialPanes.Remove(tile.PaneId);
                _statuses.Remove(tile.PaneId);
            }

            player.ShowFailed(ex.Message);
            tile.StateText = RoomStatusText.PlaybackFailed;
            tile.DetailText = ex.Message;
            ScheduleRetry(tile);
        }
        finally
        {
            lock (_gate)
            {
                if (_starts.TryGetValue(tile.PaneId, out var current) && ReferenceEquals(current, cts))
                {
                    _starts.Remove(tile.PaneId);
                }
            }

            cts.Dispose();
        }
    }

    private int CountActiveRoomsLocked()
    {
        var live = _statuses.Values.Count(status => status.IsLive && status.AvailableQualities.Count > 0);
        // 并发起播时，先拿到状态的窗格尚未等到其他窗格写回 _statuses；
        // 把已预置句柄（_pendingInitialPanes）或正在起播（_starts）且尚未得出结果的窗格纳入下限，
        // 不依赖真实 MpvPlayerView 初始 Offline 状态，避免前几路先选高画质再二次重切。
        var pending = 0;
        foreach (var paneId in _playerByPane.Keys)
        {
            if (!_statuses.ContainsKey(paneId)
                && (_starts.ContainsKey(paneId) || _pendingInitialPanes.Contains(paneId)))
            {
                pending++;
            }
        }

        return live + pending;
    }

    private static StreamQuality? ChooseQuality(RoomStatus status, double height, int activeRoomCount)
        => QualityPolicy.Choose(status, height, activeRoomCount);

    /// <summary>承载控件高度；假播放器没有控件时按 0（等同“还没完成布局”）处理。</summary>
    private static double ViewHeight(IWorkspacePlayer player) => player.View?.Bounds.Height ?? 0;

    private void ScheduleQualityCheck(RoomTileViewModel tile, IWorkspacePlayer player)
    {
        if (_disposed || player.State != PlayerState.Playing)
        {
            return;
        }

        CancellationTokenSource cts;
        lock (_gate)
        {
            if (!_statuses.ContainsKey(tile.PaneId))
            {
                return;
            }

            if (_qualityDebounces.Remove(tile.PaneId, out var previous))
            {
                previous.Cancel();
                previous.Dispose();
            }

            cts = new CancellationTokenSource();
            _qualityDebounces[tile.PaneId] = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500, cts.Token).ConfigureAwait(false);
                await Dispatcher.UIThread.InvokeAsync(() => _ = ApplyQualityAsync(tile, player));
            }
            catch (OperationCanceledException)
            {
                // 新一次 Bounds 变化覆盖了本次检查。
            }
            finally
            {
                lock (_gate)
                {
                    if (_qualityDebounces.TryGetValue(tile.PaneId, out var current) && ReferenceEquals(current, cts))
                    {
                        _qualityDebounces.Remove(tile.PaneId);
                    }
                }

                cts.Dispose();
            }
        });
    }

    internal Task ApplyQualityAsync(RoomTileViewModel tile, IWorkspacePlayer player)
        => ApplyQualityCoreAsync(tile, player);

    internal Task DowngradeForTestAsync(string paneId, IWorkspacePlayer player, RoomStatus status)
        => DowngradeAsync(paneId, player, status);

    internal void SetRoomStatusForTest(string paneId, RoomStatus status)
    {
        lock (_gate)
        {
            _statuses[paneId] = status;
        }
    }

    internal void InspectDropsNow() => InspectDrops();

    private async Task ApplyQualityCoreAsync(RoomTileViewModel tile, IWorkspacePlayer player)
    {
        if (_disposed || player.State != PlayerState.Playing)
        {
            return;
        }

        RoomStatus? status;
        int activeRoomCount;
        bool shouldCompact;
        bool adaptiveDegraded;
        int? downgradedMaxHeight;
        lock (_gate)
        {
            if (!_statuses.TryGetValue(tile.PaneId, out status) || !status.IsLive)
            {
                return;
            }

            activeRoomCount = CountActiveRoomsLocked();
            shouldCompact = _adaptiveCompact || _autoCompactPanes.Contains(tile.PaneId);
            adaptiveDegraded = _adaptiveQualityDegraded;
            downgradedMaxHeight = _downgradedMaxHeights.TryGetValue(tile.PaneId, out var cap)
                ? cap
                : null;
        }

        // 不得覆盖单窗格因丢帧触发的 15fps 保护态。
        player.SetCompactMode(shouldCompact);
        var target = ChooseQuality(status, ViewHeight(player), activeRoomCount);
        if (target is null)
        {
            return;
        }

        // 全局 GPU 自适应降级或单窗格处于丢帧降级保护期内，不允许 SizeChanged 把清晰度升回高于降级上限的档位。
        var heightCap = ResolveDowngradedHeightCap(downgradedMaxHeight, adaptiveDegraded, player.CurrentQuality);
        if (heightCap is { } maxAllowed && target.Height > maxAllowed)
        {
            target = status.AvailableQualities
                .Where(quality => quality.Height > 0 && quality.Height <= maxAllowed)
                .OrderByDescending(quality => quality.Height)
                .ThenByDescending(quality => quality.Fps)
                .FirstOrDefault();
            if (target is null)
            {
                return;
            }
        }

        if (player.CurrentQuality?.Id == target.Id)
        {
            return;
        }

        try
        {
            await player.SwitchQualityAsync(target);
        }
        catch (Exception)
        {
            // 切档失败保留当前流，下一轮巡检/尺寸变化会再试。
        }
    }

    private static int? ResolveDowngradedHeightCap(
        int? paneCapHeight,
        bool adaptiveQualityDegraded,
        StreamQuality? currentQuality)
    {
        int? cap = paneCapHeight is > 0 ? paneCapHeight : null;
        if (adaptiveQualityDegraded && currentQuality is { Height: > 0 })
        {
            cap = cap is { } existing
                ? Math.Min(existing, currentQuality.Height)
                : currentQuality.Height;
        }

        return cap;
    }

    private void ScheduleOfflinePoll(RoomTileViewModel tile, bool force = false)
    {
        if (_disposed)
        {
            return;
        }

        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_offlinePolls.Remove(tile.PaneId, out var previous))
            {
                previous.Cancel();
                previous.Dispose();
            }

            cts = new CancellationTokenSource();
            _offlinePolls[tile.PaneId] = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(OfflinePollDelay, cts.Token).ConfigureAwait(false);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!_disposed && tile.PlayerView is not null &&
                        (force || tile.Status?.IsLive != true))
                    {
                        _ = StartAsync(tile);
                    }
                });
            }
            catch (OperationCanceledException)
            {
                // 房间被移除或方案切换。
            }
            finally
            {
                lock (_gate)
                {
                    if (_offlinePolls.TryGetValue(tile.PaneId, out var current) && ReferenceEquals(current, cts))
                    {
                        _offlinePolls.Remove(tile.PaneId);
                    }
                }

                cts.Dispose();
            }
        });
    }

    private void InspectDrops()
    {
        if (_disposed)
        {
            return;
        }

        UpdateAdaptiveLoad();

        var now = DateTimeOffset.UtcNow;
        KeyValuePair<string, IWorkspacePlayer>[] players;
        lock (_gate)
        {
            players = _playerByPane.ToArray();
        }

        foreach (var (paneId, player) in players)
        {
            RoomStatus? status;
            lock (_gate)
            {
                if (player.State != PlayerState.Playing || !_statuses.TryGetValue(paneId, out status) || !status.IsLive)
                {
                    _dropBaselines.Remove(paneId);
                    continue;
                }
            }

            var metrics = player.GetHealthMetrics();
            var drops = DropGuardPolicy.TotalDroppedFrames(metrics);
            DropBaseline? baseline;
            lock (_gate)
            {
                if (!_dropBaselines.TryGetValue(paneId, out baseline))
                {
                    _dropBaselines[paneId] = new DropBaseline(drops, now, 0);
                    continue;
                }
            }

            var elapsed = (now - baseline.SampledAt).TotalSeconds;
            if (elapsed <= 0)
            {
                continue;
            }

            var delta = Math.Max(0, drops - baseline.Drops);
            var dropRate = DropGuardPolicy.ResolveDropRate(
                delta,
                DropGuardPolicy.ResolveFramesPerSecond(metrics.FramesPerSecond),
                elapsed);
            var badCycles = DropGuardPolicy.NextBadCycles(
                DropGuardPolicy.IsBadCycle(dropRate),
                baseline.BadCycles);

            if (DropGuardPolicy.ShouldDowngrade(badCycles))
            {
                lock (_gate)
                {
                    _dropBaselines.Remove(paneId);
                }

                _ = DowngradeAsync(paneId, player, status);
                continue;
            }

            lock (_gate)
            {
                _dropBaselines[paneId] = new DropBaseline(drops, now, badCycles);
            }
        }
    }

    private async Task DowngradeAsync(string paneId, IWorkspacePlayer player, RoomStatus status)
    {
        var current = player.CurrentQuality;
        if (current is null)
        {
            return;
        }

        var lower = DropGuardPolicy.ChooseLowerQuality(current, status.AvailableQualities);

        if (lower is not null)
        {
            try
            {
                await player.SwitchQualityAsync(lower);
                if (lower.Height > 0)
                {
                    lock (_gate)
                    {
                        _downgradedMaxHeights[paneId] = _downgradedMaxHeights.TryGetValue(paneId, out var existing)
                            ? Math.Min(existing, lower.Height)
                            : lower.Height;
                    }
                }

                return;
            }
            catch (Exception)
            {
                // 降档失败则退到 15fps 紧凑模式。
            }
        }

        player.SetCompactMode(true);
        lock (_gate)
        {
            _autoCompactPanes.Add(paneId);
            if (current.Height > 0)
            {
                _downgradedMaxHeights[paneId] = _downgradedMaxHeights.TryGetValue(paneId, out var existing)
                    ? Math.Min(existing, current.Height)
                    : current.Height;
            }
        }
    }

    /// <summary>
    /// 按 GPU 负载推进自适应状态：默认不压帧率；持续高压先压帧率，仍高压再降一档画质；
    /// 连续健康约 30 秒后解除压缩并尝试升回策略目标画质。没有 GPU 采样时不做任何自适应调整。
    /// </summary>
    private void UpdateAdaptiveLoad()
    {
        if (_gpuLoad is null)
        {
            return;
        }

        GpuLoadSnapshot gpu;
        try
        {
            gpu = _gpuLoad();
        }
        catch (Exception)
        {
            // 指标读取失败视为无采样，保持当前状态。
            return;
        }

        var level = AdaptiveQualityPolicy.Classify(gpu);
        if (level == AdaptiveQualityPolicy.LoadLevel.Pressure)
        {
            _pressureCycles++;
            _healthyCycles = 0;
        }
        else if (level == AdaptiveQualityPolicy.LoadLevel.Healthy)
        {
            _healthyCycles++;
            _pressureCycles = 0;
        }
        else
        {
            // Unknown（无采样）/Neutral（中间区间）保持现状，避免在阈值附近反复抖动。
            _pressureCycles = 0;
            _healthyCycles = 0;
            return;
        }

        if (_adaptiveCompact)
        {
            if (_pressureCycles > 0 &&
                AdaptiveQualityPolicy.ShouldDowngradeQuality(_pressureCycles) &&
                !_adaptiveQualityDegraded)
            {
                _adaptiveQualityDegraded = true;
                _ = DowngradeAllForLoadAsync();
            }

            if (AdaptiveQualityPolicy.ShouldRecover(_healthyCycles))
            {
                _ = RecoverAdaptiveQualityAsync();
            }

            return;
        }

        if (AdaptiveQualityPolicy.ShouldCompact(_pressureCycles))
        {
            _adaptiveCompact = true;
            _pressureCycles = 0;
            _healthyCycles = 0;
            KeyValuePair<string, IWorkspacePlayer>[] players;
            lock (_gate)
            {
                players = _playerByPane.ToArray();
            }

            foreach (var (paneId, player) in players)
            {
                player.SetCompactMode(true);
                lock (_gate)
                {
                    _autoCompactPanes.Add(paneId);
                }
            }

            return;
        }

        // 紧凑模式已解除（或从未进入）但仍有按丢帧率逐窗格降级留下的紧凑播放器：
        // 连续健康约 30 秒后统一解除，避免个别窗格一直被钉在 15fps。
        if (AdaptiveQualityPolicy.ShouldRecover(_healthyCycles))
        {
            _ = RecoverAdaptiveQualityAsync();
        }
    }

    private async Task DowngradeAllForLoadAsync()
    {
        KeyValuePair<string, IWorkspacePlayer>[] players;
        lock (_gate)
        {
            players = _playerByPane.ToArray();
        }

        foreach (var (paneId, player) in players)
        {
            RoomStatus? status;
            lock (_gate)
            {
                if (player.State != PlayerState.Playing ||
                    !_statuses.TryGetValue(paneId, out status) || !status.IsLive)
                {
                    continue;
                }
            }

            await DowngradeAsync(paneId, player, status).ConfigureAwait(true);
        }
    }

    private async Task RecoverAdaptiveQualityAsync()
    {
        _adaptiveCompact = false;
        _adaptiveQualityDegraded = false;
        _pressureCycles = 0;
        _healthyCycles = 0;

        List<IWorkspacePlayer> compactPlayers;
        KeyValuePair<string, IWorkspacePlayer>[] allPlayers;
        lock (_gate)
        {
            compactPlayers = new List<IWorkspacePlayer>(_autoCompactPanes.Count);
            foreach (var paneId in _autoCompactPanes)
            {
                if (_playerByPane.TryGetValue(paneId, out var player))
                {
                    compactPlayers.Add(player);
                }
            }

            _autoCompactPanes.Clear();
            _downgradedMaxHeights.Clear();
            allPlayers = _playerByPane.ToArray();
        }

        foreach (var player in compactPlayers)
        {
            player.SetCompactMode(false);
        }

        // 解除压缩后把画质升回当前布局尺寸对应的策略目标；切换失败保持现状。
        foreach (var (paneId, player) in allPlayers)
        {
            RoomStatus? status;
            int activeRoomCount;
            lock (_gate)
            {
                if (player.State != PlayerState.Playing ||
                    !_statuses.TryGetValue(paneId, out status) || !status.IsLive)
                {
                    continue;
                }

                activeRoomCount = CountActiveRoomsLocked();
            }

            var target = ChooseQuality(status, ViewHeight(player), activeRoomCount);
            if (target is null || player.CurrentQuality?.Id == target.Id)
            {
                continue;
            }

            try
            {
                await player.SwitchQualityAsync(target).ConfigureAwait(true);
            }
            catch (Exception)
            {
                // 升级失败保留当前档位，下一轮尺寸变化/巡检会再试。
            }
        }
    }

    public void Stop(string paneId)
    {
        lock (_gate)
        {
            _pendingInitialPanes.Remove(paneId);
            _autoCompactPanes.Remove(paneId);
            _downgradedMaxHeights.Remove(paneId);
            if (_starts.Remove(paneId, out var cts))
            {
                cts.Cancel();
                cts.Dispose();
            }

            if (_offlinePolls.Remove(paneId, out var offline))
            {
                offline.Cancel();
                offline.Dispose();
            }

            if (_qualityDebounces.Remove(paneId, out var quality))
            {
                quality.Cancel();
                quality.Dispose();
            }

            if (_retryDelays.Remove(paneId, out var retry))
            {
                retry.Cancel();
                retry.Dispose();
            }

            _statuses.Remove(paneId);
            _roomByPane.Remove(paneId);
            _dropBaselines.Remove(paneId);
            _retryCounts.Remove(paneId);
            _playerByPane.Remove(paneId);
        }
    }

    /// <summary>
    /// 从工作区彻底移除某个窗格的播放器：停止轮询/重试、解除槽位绑定并释放句柄。
    /// 与 <see cref="Stop"/> 的区别是 Stop 只停止播放与跟踪，句柄可能仍要留给上层复用或自行处置。
    /// </summary>
    public void RemovePlayer(RoomTileViewModel tile)
    {
        ArgumentNullException.ThrowIfNull(tile);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var player = tile.PlayerView;
        Stop(tile.PaneId);
        tile.PlayerView = null;
        player?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _dropTimer.Stop();

        IWorkspacePlayer[] trackedPlayers;
        lock (_gate)
        {
            _pendingInitialPanes.Clear();
            _autoCompactPanes.Clear();
            _downgradedMaxHeights.Clear();
            foreach (var cts in _starts.Values
                         .Concat(_offlinePolls.Values)
                         .Concat(_qualityDebounces.Values)
                         .Concat(_retryDelays.Values))
            {
                cts.Cancel();
                cts.Dispose();
            }

            _starts.Clear();
            _offlinePolls.Clear();
            _qualityDebounces.Clear();
            _retryDelays.Clear();
            _statuses.Clear();
            _statusCache.Clear();
            _roomByPane.Clear();
            _dropBaselines.Clear();
            _retryCounts.Clear();
            trackedPlayers = _playerByPane.Values.ToArray();
            _playerByPane.Clear();
        }

        // 句柄生命周期归本类独占：正常移除路径已提前 Dispose，这里对残留句柄兜底释放（Dispose 幂等）。
        foreach (var player in trackedPlayers)
        {
            player.Dispose();
        }

        _parseGate.Dispose();
    }

    /// <summary>刷新指定窗格：清掉退避重试/离线轮询计时器，立即重新解析地址并起播。</summary>
    public async Task RefreshTileAsync(RoomTileViewModel tile, CancellationToken ct = default)
    {
        if (_disposed || !tile.HasRoom)
        {
            return;
        }

        ClearTimersForPane(tile.PaneId);
        InvalidateRoomStatusCache(tile.LiveRoomId);

        try
        {
            await StartAsync(tile, ct);
        }
        catch (OperationCanceledException)
        {
            // 再次进入焦点、切换方案或关闭窗口时的正常取消。
        }
        catch (Exception ex) when (!_disposed)
        {
            tile.StateText = RoomStatusText.PlaybackFailed;
            tile.DetailText = ex.Message;
        }
    }

    /// <summary>
    /// 退出焦点等暂停恢复后快速追回实时边缘：沿用当前清晰度直接重拉最新流（跳过平台接口解析），
    /// 若缓存流地址已过期或拉流失败，自动降级为 <see cref="RefreshTileAsync"/> 重新解析并起播。
    /// </summary>
    public async Task ReloadLiveEdgeAsync(RoomTileViewModel tile, CancellationToken ct = default)
    {
        if (_disposed || !tile.HasRoom)
        {
            return;
        }

        var player = tile.PlayerView;
        var quality = player?.CurrentQuality;
        if (player is null || quality is null)
        {
            await RefreshTileAsync(tile, ct);
            return;
        }

        ClearTimersForPane(tile.PaneId);

        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_starts.Remove(tile.PaneId, out var previous))
            {
                previous.Cancel();
                previous.Dispose();
            }

            cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _starts[tile.PaneId] = cts;
        }

        var shouldFallbackRefresh = false;
        try
        {
            player.ShowLoading(RoomStatusText.Connecting);
            await player.PlayAsync(quality, cts.Token);
            if (!_disposed && player.State == PlayerState.Playing)
            {
                NotifyPlayerBecamePlaying(tile, player);
                await ApplyQualityAsync(tile, player);
            }
        }
        catch (OperationCanceledException)
        {
            // 再次进入焦点、切换方案或移除窗格时的正常取消。
        }
        catch (Exception) when (!_disposed && !cts.IsCancellationRequested)
        {
            // 缓存流签名地址可能已提前失效，降级走完整刷新重新向平台解析地址。
            shouldFallbackRefresh = true;
        }
        finally
        {
            lock (_gate)
            {
                if (_starts.TryGetValue(tile.PaneId, out var current) && ReferenceEquals(current, cts))
                {
                    _starts.Remove(tile.PaneId);
                }
            }

            cts.Dispose();
        }

        if (shouldFallbackRefresh && !_disposed && !ct.IsCancellationRequested)
        {
            await RefreshTileAsync(tile, ct);
        }
    }

    private void ClearTimersForPane(string paneId)
    {
        lock (_gate)
        {
            _retryCounts.Remove(paneId);
            if (_retryDelays.Remove(paneId, out var retryCts))
            {
                retryCts.Cancel();
                retryCts.Dispose();
            }

            if (_offlinePolls.Remove(paneId, out var pollCts))
            {
                pollCts.Cancel();
                pollCts.Dispose();
            }
        }
    }

    private void ScheduleRetry(RoomTileViewModel tile)
    {
        if (_disposed)
        {
            return;
        }

        InvalidateRoomStatusCache(tile.LiveRoomId);

        int attempt;
        CancellationTokenSource? cts = null;
        var exhausted = false;

        lock (_gate)
        {
            if (!_playerByPane.ContainsKey(tile.PaneId) || _retryDelays.ContainsKey(tile.PaneId))
            {
                return;
            }

            _retryCounts.TryGetValue(tile.PaneId, out var previous);
            attempt = previous + 1;
            if (attempt > PlayerReconnectPolicy.MaxAttempts)
            {
                _retryCounts.Remove(tile.PaneId);
                exhausted = true;
            }
            else
            {
                _retryCounts[tile.PaneId] = attempt;
                cts = new CancellationTokenSource();
                _retryDelays[tile.PaneId] = cts;
            }
        }

        if (exhausted)
        {
            ScheduleFailureRecheck(tile);
            return;
        }

        _ = RetryAfterDelayAsync(tile, attempt, cts!);
    }

    private async Task RetryAfterDelayAsync(
        RoomTileViewModel tile,
        int attempt,
        CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(PlayerReconnectPolicy.DelayForAttempt(attempt), cts.Token).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                bool shouldStart;
                lock (_gate)
                {
                    if (!_retryDelays.TryGetValue(tile.PaneId, out var current) ||
                        !ReferenceEquals(current, cts))
                    {
                        return;
                    }

                    _retryDelays.Remove(tile.PaneId);
                    shouldStart = !_disposed && _playerByPane.ContainsKey(tile.PaneId);
                }

                if (shouldStart)
                {
                    _ = StartAsync(tile);
                }
            });
        }
        catch (OperationCanceledException)
        {
            // 窗格被移除、方案切换或已经恢复播放。
        }
        finally
        {
            lock (_gate)
            {
                if (_retryDelays.TryGetValue(tile.PaneId, out var current) &&
                    ReferenceEquals(current, cts))
                {
                    _retryDelays.Remove(tile.PaneId);
                }
            }

            cts.Dispose();
        }
    }

    private void ScheduleFailureRecheck(RoomTileViewModel tile)
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (!_playerByPane.ContainsKey(tile.PaneId))
            {
                return;
            }
        }

        // 连续重连失败后不显示“未开播”（主播可能仍在播，只是本机网络到 CDN 不稳），
        // 保持「直播流中断」语义并每 60 秒自动复检一次主播状态。
        tile.StateText = RoomStatusText.Reconnecting;
        tile.DetailText = RoomStatusText.FailureRecheckDetail(PlayerReconnectPolicy.FailureRecheckDelay);
        ScheduleOfflinePoll(tile, force: true);
    }

    private void CancelRetryDelay(string paneId)
    {
        lock (_gate)
        {
            if (_retryDelays.Remove(paneId, out var cts))
            {
                cts.Cancel();
                cts.Dispose();
            }
        }
    }

    private void CancelOfflinePoll(string paneId)
    {
        lock (_gate)
        {
            if (_offlinePolls.Remove(paneId, out var cts))
            {
                cts.Cancel();
                cts.Dispose();
            }
        }
    }

    private void NotifyPlayerBecamePlaying(RoomTileViewModel tile, IWorkspacePlayer player)
    {
        if (_disposed || PlayerBecamePlaying is not { } handler)
        {
            return;
        }

        if (player is MpvPlayerView && !Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && player.State == PlayerState.Playing)
                {
                    handler(tile, player);
                }
            });
            return;
        }

        handler(tile, player);
    }

    private static void OnPlayerStateChanged(RoomTileViewModel tile, IWorkspacePlayer player)
    {
        void Update()
        {
            tile.StateText = PlayerStateText.Describe(player.State);

            // 断流重连时把「正在自动重连」写进副标题，
            // 避免沿用上一次的「未开播」文案误导用户。
            if (player.State == PlayerState.Reconnecting)
            {
                tile.DetailText = RoomStatusText.AutoReconnectDetail;
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Update();
        }
        else
        {
            Dispatcher.UIThread.Post(Update);
        }
    }
}
