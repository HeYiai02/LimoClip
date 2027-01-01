using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Dock.Model.Controls;
using LiveMonitor.Core.Enums;
using LiveMonitor.Core.Interfaces;
using LiveMonitor.Core.Models;
using LiveMonitor.Desktop.Player;
using LiveMonitor.Desktop.Services;
using LiveMonitor.Platforms;

namespace LiveMonitor.Desktop.ViewModels;

/// <summary>
/// <see cref="WorkspaceFocusMuteCoordinator"/> 与主窗口工作区之间的窄宿主契约。
/// </summary>
internal interface IWorkspaceFocusMuteHost
{
    IRootDock? Layout { get; }

    bool IsDisposed { get; }

    (bool MasterEnabled, bool StickersEnabled, bool EmoteImagesEnabled) GetDanmakuRenderSettings();

    void SetStatus(string message);

    Task RunSafeAsync(Func<Task> action, string operationLabel);
}

/// <summary>
/// 统一协调工作区焦点全屏浮层（独立 <see cref="MpvPlayerView"/> 生命周期、后台窗格暂停/静音快照、
/// 按停留时长分级追实时恢复）与顶栏全局静音（按 <c>LiveRoomId</c> 快照与焦点态交叉还原）。
/// </summary>
public sealed class WorkspaceFocusMuteCoordinator : ObservableObject, IDisposable
{
    private readonly WorkspacePlayerManager _players;
    private readonly PlatformFactory _platforms;
    private readonly ICredentialStore _credentials;
    private readonly IWorkspaceFocusMuteHost _host;

    private RoomTileViewModel? _focusedTile;
    private MpvPlayerView? _focusPlayer;
    private IWorkspacePlayer? _activeFocusPlayer;
    private CancellationTokenSource? _focusCts;
    private CancellationTokenSource? _focusReloadCts;
    private CancellationTokenSource? _focusResumeCts;
    private EventHandler? _focusReloadHandler;
    private DateTimeOffset? _focusEnteredAt;
    private Dictionary<string, bool>? _focusMuteSnapshot;
    private Dictionary<string, FocusBackgroundSnapshot>? _focusPauseSnapshot;
    private readonly Dictionary<string, PendingFocusResumeState> _pendingFocusResumes = new(StringComparer.Ordinal);
    private Dictionary<Guid, bool>? _masterMuteSnapshot;
    private bool? _masterMuteFocusWasMuted;
    private bool _isMasterMuted;
    private DispatcherTimer? _focusHintTimer;
    private bool _isFocusHintVisible;
    private bool _disposed;

    private sealed record FocusBackgroundSnapshot(bool WasPaused, bool WasPlaying);

    private sealed record PendingFocusResumeState(FocusBackgroundSnapshot Snapshot, DateTimeOffset EnteredAt);

    internal WorkspaceFocusMuteCoordinator(
        WorkspacePlayerManager players,
        PlatformFactory platforms,
        ICredentialStore credentials,
        IWorkspaceFocusMuteHost host)
    {
        _players = players;
        _platforms = platforms;
        _credentials = credentials;
        _host = host;
    }

    public bool IsFocused => _focusedTile is not null;

    internal RoomTileViewModel? FocusedTile => _focusedTile;

    public string FocusedTitle => _focusedTile?.DisplayTitle ?? string.Empty;

    /// <summary>全屏浮层专用播放器；与窗格里的播放器互不复用，退出时释放。</summary>
    public MpvPlayerView? FocusPlayer
    {
        get => _focusPlayer;
        private set => SetProperty(ref _focusPlayer, value);
    }

    /// <summary>当前生效的焦点播放器抽象句柄（含测试桩注入）。</summary>
    internal IWorkspacePlayer? ActiveFocusPlayer
    {
        get => _activeFocusPlayer ?? _focusPlayer;
        set => _activeFocusPlayer = value;
    }

    public bool IsFocusHintVisible
    {
        get => _isFocusHintVisible;
        private set => SetProperty(ref _isFocusHintVisible, value);
    }

    public bool IsMasterMuted
    {
        get => _isMasterMuted;
        private set
        {
            if (SetProperty(ref _isMasterMuted, value))
            {
                OnPropertyChanged(nameof(MasterMuteIcon));
                OnPropertyChanged(nameof(MasterMuteToolTip));
            }
        }
    }

    public string MasterMuteIcon => PlayerChromeLogic.MasterMuteIcon(IsMasterMuted);

    public string MasterMuteToolTip => PlayerChromeLogic.MasterMuteTip(IsMasterMuted);

    /// <summary>测试接缝：替换焦点停留时长时钟（默认 UTC 当前时间）。</summary>
    internal Func<DateTimeOffset> FocusClock { get; set; } = static () => DateTimeOffset.UtcNow;

    /// <summary>最近一次退出焦点触发的后台并发追实时任务（测试可精准等待，生产不阻塞 UI）。</summary>
    internal Task? LastFocusResumeTask { get; private set; }

    /// <summary>测试接缝：替换焦点全屏浮层播放器工厂（null 时创建真实 MpvPlayerView）。</summary>
    internal Func<RoomTileViewModel, IWorkspacePlayer>? FocusPlayerFactory { get; set; }

    /// <summary>测试接缝：替换焦点浮层启动挂载延时（默认 Task.Delay）。</summary>
    internal Func<TimeSpan, CancellationToken, Task> FocusStartupDelay { get; set; } =
        static (delay, ct) => Task.Delay(delay, ct);

    /// <summary>双击同一窗格在「全屏」和普通平铺之间切换。</summary>
    public void ToggleFocus(RoomTileViewModel tile) =>
        _ = _host.RunSafeAsync(() => ToggleFocusAsync(tile), "切换焦点全屏");

    internal void RemovePendingResume(string paneId) => _pendingFocusResumes.Remove(paneId);

    internal void CancelPendingFocusResume(bool clearPendingStates = false)
    {
        var previous = _focusResumeCts;
        _focusResumeCts = null;
        if (clearPendingStates)
        {
            _pendingFocusResumes.Clear();
        }

        if (previous is not null)
        {
            previous.Cancel();
            previous.Dispose();
        }
    }

    public void ExitFocusIfTile(RoomTileViewModel tile)
    {
        if (ReferenceEquals(_focusedTile, tile))
        {
            ExitFocus();
        }
    }

    /// <summary>
    /// 进入焦点前处理后台窗格：全部静音（只保留浮层声音）、暂停（焦点期间只允许一个
    /// 播放器解码/合成，否则隐藏窗格的 mpv 仍在 60fps 抢 GPU，弹幕会掉到 40 多帧）、
    /// 清空弹幕叠层（让共享帧循环把隐藏窗格移出）。进入前的静音/暂停状态与时间点会记录，退出时按停留时长分级恢复。
    /// </summary>
    internal void PrepareFocusBackgroundPanes()
    {
        CancelPendingFocusResume(clearPendingStates: false);
        var now = FocusClock();
        if (_pendingFocusResumes.Count > 0)
        {
            var earliest = _pendingFocusResumes.Values.Min(static entry => entry.EnteredAt);
            _focusEnteredAt = earliest < now ? earliest : now;
        }
        else
        {
            _focusEnteredAt = now;
        }

        _focusMuteSnapshot = new Dictionary<string, bool>(StringComparer.Ordinal);
        _focusPauseSnapshot = new Dictionary<string, FocusBackgroundSnapshot>(StringComparer.Ordinal);
        var layout = _host.Layout;
        if (layout is null)
        {
            return;
        }

        foreach (var candidate in WorkspaceDockBuilder.EnumerateTiles(layout))
        {
            if (candidate.PlayerView is not { } existing)
            {
                continue;
            }

            bool wasMutedBeforeFocus;
            if (IsMasterMuted && candidate.HasRoom && _masterMuteSnapshot is not null
                && _masterMuteSnapshot.TryGetValue(candidate.LiveRoomId, out var preMasterMuted))
            {
                wasMutedBeforeFocus = preMasterMuted;
            }
            else if (IsMasterMuted)
            {
                wasMutedBeforeFocus = true;
            }
            else
            {
                wasMutedBeforeFocus = existing.IsMuted;
            }

            _focusMuteSnapshot[candidate.PaneId] = wasMutedBeforeFocus;
            existing.SetMute(true);

            FocusBackgroundSnapshot pauseSnapshot;
            if (_pendingFocusResumes.TryGetValue(candidate.PaneId, out var pendingResume))
            {
                // 上一轮退出焦点的后台追实时尚未跑完就被再次进入焦点打断：
                // 沿用首轮进入焦点前的原始快照，防止被中途取消态误记为用户手动暂停或未开播。
                pauseSnapshot = pendingResume.Snapshot;
            }
            else
            {
                pauseSnapshot = new FocusBackgroundSnapshot(existing.IsPaused, existing.State == PlayerState.Playing);
            }

            _focusPauseSnapshot[candidate.PaneId] = pauseSnapshot;
            if (!existing.IsPaused)
            {
                existing.SetPaused(true);
            }

            existing.ClearDanmaku();
        }
    }

    /// <summary>
    /// 退出焦点时恢复后台窗格：用户原本手动暂停的保持暂停；短时焦点直接取消暂停；
    /// 中等时长并发复拉当前清晰度追实时；长时焦点并发完整刷新重新解析地址。
    /// </summary>
    private Task? RestoreFocusPauseState()
    {
        var snapshots = _focusPauseSnapshot;
        var enteredAt = _focusEnteredAt;
        _focusPauseSnapshot = null;
        _focusEnteredAt = null;
        if (snapshots is null)
        {
            return null;
        }

        var now = FocusClock();
        var effectiveEnteredAt = enteredAt ?? now;
        var focusDuration = now - effectiveEnteredAt;
        if (focusDuration < TimeSpan.Zero)
        {
            focusDuration = TimeSpan.Zero;
        }

        var reloadTiles = new List<RoomTileViewModel>();
        var refreshTiles = new List<RoomTileViewModel>();

        var layout = _host.Layout;
        if (layout is not null)
        {
            foreach (var candidate in WorkspaceDockBuilder.EnumerateTiles(layout))
            {
                if (candidate.PlayerView is not { } player
                    || !snapshots.TryGetValue(candidate.PaneId, out var snapshot)
                    || snapshot.WasPaused)
                {
                    _pendingFocusResumes.Remove(candidate.PaneId);
                    continue;
                }

                // 进入焦点前未处于播放态的窗格不额外刷流，仅解除暂停即可。
                if (!snapshot.WasPlaying || !candidate.HasRoom)
                {
                    _pendingFocusResumes.Remove(candidate.PaneId);
                    player.SetPaused(false);
                    continue;
                }

                var action = FocusResumePolicy.Decide(
                    wasPausedBeforeFocus: false,
                    focusDuration,
                    hasCurrentQuality: player.CurrentQuality is not null);
                switch (action)
                {
                    case FocusResumeAction.ResumeOnly:
                        _pendingFocusResumes.Remove(candidate.PaneId);
                        player.SetPaused(false);
                        break;
                    case FocusResumeAction.ReloadCurrentQuality:
                        _pendingFocusResumes[candidate.PaneId] = new PendingFocusResumeState(snapshot, effectiveEnteredAt);
                        reloadTiles.Add(candidate);
                        break;
                    case FocusResumeAction.FullRefresh:
                        _pendingFocusResumes[candidate.PaneId] = new PendingFocusResumeState(snapshot, effectiveEnteredAt);
                        refreshTiles.Add(candidate);
                        break;
                }
            }
        }

        if (reloadTiles.Count == 0 && refreshTiles.Count == 0)
        {
            return null;
        }

        CancelPendingFocusResume(clearPendingStates: false);
        var resumeCts = new CancellationTokenSource();
        _focusResumeCts = resumeCts;
        var token = resumeCts.Token;

        return _host.RunSafeAsync(async () =>
        {
            async Task ResumeSingleAsync(RoomTileViewModel tile, bool fullRefresh)
            {
                if (fullRefresh)
                {
                    await _players.RefreshTileAsync(tile, token).ConfigureAwait(true);
                }
                else
                {
                    await _players.ReloadLiveEdgeAsync(tile, token).ConfigureAwait(true);
                }

                if (!token.IsCancellationRequested && !_disposed && !_host.IsDisposed)
                {
                    _pendingFocusResumes.Remove(tile.PaneId);
                }
            }

            try
            {
                var tasks = new List<Task>(reloadTiles.Count + refreshTiles.Count);
                foreach (var tile in reloadTiles)
                {
                    tasks.Add(ResumeSingleAsync(tile, fullRefresh: false));
                }

                foreach (var tile in refreshTiles)
                {
                    tasks.Add(ResumeSingleAsync(tile, fullRefresh: true));
                }

                await Task.WhenAll(tasks).ConfigureAwait(true);
            }
            finally
            {
                if (ReferenceEquals(_focusResumeCts, resumeCts))
                {
                    _focusResumeCts = null;
                }

                resumeCts.Dispose();
            }
        }, "恢复工作区实时画面");
    }

    /// <summary>
    /// 焦点全屏期间，若后台窗格因断流重连或离线复检重新起播进入 Playing，
    /// 自动补做静音与暂停并记录快照，防止隐藏窗格恢复解码抢占 GPU 或漏声。
    /// </summary>
    internal void OnWorkspacePlayerBecamePlaying(RoomTileViewModel tile, IWorkspacePlayer player)
    {
        if (_disposed || _host.IsDisposed)
        {
            return;
        }

        if (IsMasterMuted)
        {
            player.SetMute(true);
        }

        if (!IsFocused || ReferenceEquals(player, _activeFocusPlayer))
        {
            return;
        }

        _focusMuteSnapshot ??= new Dictionary<string, bool>(StringComparer.Ordinal);
        _focusMuteSnapshot.TryAdd(tile.PaneId, player.IsMuted);

        _focusPauseSnapshot ??= new Dictionary<string, FocusBackgroundSnapshot>(StringComparer.Ordinal);
        if (_focusPauseSnapshot.TryGetValue(tile.PaneId, out var existingSnapshot))
        {
            _focusPauseSnapshot[tile.PaneId] = existingSnapshot with { WasPlaying = true };
        }
        else
        {
            _focusPauseSnapshot[tile.PaneId] = new FocusBackgroundSnapshot(WasPaused: false, WasPlaying: true);
        }

        player.SetMute(true);
        player.SetPaused(true);
        player.ClearDanmaku();
    }

    private static StreamQuality? SelectFocusQuality(RoomStatus status) =>
        QualityPolicy.Choose(status, 1080, 1, true)
        ?? status.AvailableQualities.FirstOrDefault();

    /// <summary>
    /// 全屏用独立 MpvPlayerView 浮层播放，避免移动原窗格的 OpenGL 控件。
    /// 原窗格播放器全部静音，只保留浮层声音。
    /// </summary>
    public async Task ToggleFocusAsync(RoomTileViewModel tile)
    {
        if (_host.Layout is null || tile.IsPlaceholder || tile.Status is null)
        {
            return;
        }

        if (ReferenceEquals(_focusedTile, tile))
        {
            ExitFocus();
            return;
        }

        ExitFocus();

        var quality = SelectFocusQuality(tile.Status);
        if (quality is null)
        {
            _host.SetStatus(MainWindowStatusText.FullscreenNoQuality());
            return;
        }

        PrepareFocusBackgroundPanes();
        ApplyFocusTileState(tile);
        ShowFocusHint();

        // DataContext 指向原窗格 tile：弹幕开关、标题等绑定在浮层里同样生效。
        IWorkspacePlayer player;
        if (FocusPlayerFactory is not null)
        {
            player = FocusPlayerFactory(tile);
            FocusPlayer = player as MpvPlayerView;
        }
        else
        {
            var mpvPlayer = new MpvPlayerView { RoomTitle = tile.DisplayTitle, DataContext = tile };
            player = mpvPlayer;
            FocusPlayer = mpvPlayer;
        }

        var danmakuSettings = _host.GetDanmakuRenderSettings();
        player.DanmakuMasterEnabled = danmakuSettings.MasterEnabled;
        player.DanmakuStickersEnabled = danmakuSettings.StickersEnabled;
        player.DanmakuEmoteImagesEnabled = danmakuSettings.EmoteImagesEnabled;
        if (IsMasterMuted)
        {
            player.SetMute(true);
        }

        var focusCts = new CancellationTokenSource();
        var token = focusCts.Token;
        EventHandler reloadHandler = (_, _) =>
            _ = _host.RunSafeAsync(() => ReloadFocusPlayerAsync(tile, player, token), "重连焦点播放器");
        player.RefreshRequested += reloadHandler;
        player.ReconnectRequested += reloadHandler;

        _focusCts = focusCts;
        _focusReloadHandler = reloadHandler;
        _activeFocusPlayer = player;
        _host.SetStatus(MainWindowStatusText.FullscreenEntered(tile.DisplayTitle));

        try
        {
            // 让浮层先完成挂载/GL 初始化，再 loadfile。
            await FocusStartupDelay(TimeSpan.FromMilliseconds(150), token);
            if (token.IsCancellationRequested || !ReferenceEquals(_activeFocusPlayer, player))
            {
                return;
            }

            await player.PlayAsync(quality, token);
        }
        catch (OperationCanceledException)
        {
            // 退出焦点或切换焦点房间时的正常取消，静默返回。
        }
        catch (ObjectDisposedException)
        {
            // 焦点浮层在起播完成前已被 ExitFocus 释放，静默返回。
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && ReferenceEquals(_activeFocusPlayer, player))
            {
                _host.SetStatus(MainWindowStatusText.FullscreenPlayFailed(ex.Message));
            }
        }
    }

    private async Task ReloadFocusPlayerAsync(
        RoomTileViewModel tile,
        IWorkspacePlayer player,
        CancellationToken focusToken)
    {
        if (_disposed || _host.IsDisposed || focusToken.IsCancellationRequested || !ReferenceEquals(_activeFocusPlayer, player))
        {
            return;
        }

        var previousReload = _focusReloadCts;
        var reloadCts = CancellationTokenSource.CreateLinkedTokenSource(focusToken);
        _focusReloadCts = reloadCts;
        previousReload?.Cancel();

        var token = reloadCts.Token;
        try
        {
            var status = tile.Status;
            if (tile.HasRoom)
            {
                try
                {
                    var provider = _platforms.GetProvider(tile.Platform);
                    var cookie = await _credentials.GetCookieAsync(tile.Platform, token);
                    var fresh = await provider.GetRoomStatusAsync(tile.RoomId, cookie, token);
                    if (fresh.IsLive && fresh.AvailableQualities.Count > 0)
                    {
                        tile.Status = fresh;
                        status = fresh;
                    }
                    else if (!fresh.IsLive)
                    {
                        if (!token.IsCancellationRequested && ReferenceEquals(_activeFocusPlayer, player))
                        {
                            player.ShowOffline("主播未开播");
                        }

                        return;
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception)
                {
                    // 平台刷新失败时回退使用当前已知房间状态按焦点策略重连。
                }
            }

            if (token.IsCancellationRequested || !ReferenceEquals(_activeFocusPlayer, player))
            {
                return;
            }

            var quality = status is null ? null : SelectFocusQuality(status);
            if (quality is null)
            {
                _host.SetStatus(MainWindowStatusText.FullscreenNoQuality());
                return;
            }

            await player.PlayAsync(quality, token);
        }
        catch (OperationCanceledException)
        {
            // 退出焦点或被新一轮刷新/重连取代。
        }
        catch (ObjectDisposedException)
        {
            // 焦点浮层已释放。
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && ReferenceEquals(_activeFocusPlayer, player))
            {
                player.ShowFailed(ex.Message);
                _host.SetStatus(MainWindowStatusText.FullscreenPlayFailed(ex.Message));
            }
        }
        finally
        {
            if (ReferenceEquals(_focusReloadCts, reloadCts))
            {
                _focusReloadCts = null;
            }

            reloadCts.Dispose();
        }
    }

    public void ExitFocus()
    {
        if (_focusedTile is null)
        {
            return;
        }

        var focusReloadCts = _focusReloadCts;
        _focusReloadCts = null;
        focusReloadCts?.Cancel();

        var focusCts = _focusCts;
        _focusCts = null;
        if (focusCts is not null)
        {
            focusCts.Cancel();
            focusCts.Dispose();
        }

        var player = _activeFocusPlayer ?? FocusPlayer;
        var reloadHandler = _focusReloadHandler;
        _focusReloadHandler = null;
        _activeFocusPlayer = null;
        FocusPlayer = null;
        if (player is not null)
        {
            if (reloadHandler is not null)
            {
                player.RefreshRequested -= reloadHandler;
                player.ReconnectRequested -= reloadHandler;
            }

            player.Dispose();
        }

        // 先清 _focusedTile（使 IsFocused 变为 false），避免后续并发追实时立即进入 Playing 时
        // 被 OnWorkspacePlayerBecamePlaying 误判仍在焦点中而重新暂停静音。
        _focusedTile = null;

        var layout = _host.Layout;
        if (_focusMuteSnapshot is not null && layout is not null)
        {
            foreach (var candidate in WorkspaceDockBuilder.EnumerateTiles(layout))
            {
                if (IsMasterMuted)
                {
                    candidate.PlayerView?.SetMute(true);
                }
                else if (_focusMuteSnapshot.TryGetValue(candidate.PaneId, out var muted))
                {
                    candidate.PlayerView?.SetMute(muted);
                }
            }
        }

        _focusMuteSnapshot = null;
        if (!_disposed && !_host.IsDisposed)
        {
            LastFocusResumeTask = RestoreFocusPauseState();
        }
        else
        {
            _focusPauseSnapshot = null;
            _focusEnteredAt = null;
        }

        HideFocusHint();
        OnPropertyChanged(nameof(IsFocused));
        OnPropertyChanged(nameof(FocusedTitle));
        if (!_disposed && !_host.IsDisposed)
        {
            _host.SetStatus(MainWindowStatusText.FullscreenExited());
        }
    }

    /// <summary>把焦点态落到窗格上并广播渲染相关的可见性变化（供全屏入口与回归测试复用）。</summary>
    internal void ApplyFocusTileState(RoomTileViewModel tile)
    {
        _focusedTile = tile;
        OnPropertyChanged(nameof(IsFocused));
        OnPropertyChanged(nameof(FocusedTitle));
    }

    private void ShowFocusHint()
    {
        IsFocusHintVisible = true;
        _focusHintTimer?.Stop();
        _focusHintTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _focusHintTimer.Tick += (_, _) =>
        {
            _focusHintTimer?.Stop();
            IsFocusHintVisible = false;
        };
        _focusHintTimer.Start();
    }

    private void HideFocusHint()
    {
        _focusHintTimer?.Stop();
        _focusHintTimer = null;
        IsFocusHintVisible = false;
    }

    /// <summary>顶部全部静音：首次按 LiveRoomId 记录每路静音状态，恢复时按房间还原，避免互换/重排后错位。</summary>
    public void ToggleMasterMute()
    {
        var layout = _host.Layout;
        var activeFocusPlayer = ActiveFocusPlayer;
        if (layout is null && activeFocusPlayer is null)
        {
            return;
        }

        if (!IsMasterMuted)
        {
            _masterMuteSnapshot = new Dictionary<Guid, bool>();
            foreach (var tile in WorkspaceDockBuilder.EnumerateTiles(layout))
            {
                var player = tile.PlayerView;
                if (player is null)
                {
                    continue;
                }

                if (tile.HasRoom)
                {
                    var originalMuted = IsFocused
                        && _focusMuteSnapshot is not null
                        && _focusMuteSnapshot.TryGetValue(tile.PaneId, out var preFocusMuted)
                        ? preFocusMuted
                        : player.IsMuted;
                    _masterMuteSnapshot[tile.LiveRoomId] = originalMuted;
                }

                player.SetMute(true);
            }

            if (activeFocusPlayer is { } focusPlayer)
            {
                _masterMuteFocusWasMuted = focusPlayer.IsMuted;
                focusPlayer.SetMute(true);
            }
            else
            {
                _masterMuteFocusWasMuted = null;
            }

            IsMasterMuted = true;
            _host.SetStatus(MainWindowStatusText.AllMuted());
            return;
        }

        if (_masterMuteSnapshot is not null)
        {
            foreach (var tile in WorkspaceDockBuilder.EnumerateTiles(layout))
            {
                if (IsFocused)
                {
                    // 焦点尚未退出时保持后台隐藏窗格静音，把恢复后的真实静音态回写到 _focusMuteSnapshot 留待退出焦点时应用。
                    _focusMuteSnapshot ??= new Dictionary<string, bool>(StringComparer.Ordinal);
                    var restoredMuted = tile.HasRoom && _masterMuteSnapshot.TryGetValue(tile.LiveRoomId, out var savedMuted)
                        ? savedMuted
                        : true;
                    _focusMuteSnapshot[tile.PaneId] = restoredMuted;
                    tile.PlayerView?.SetMute(true);
                }
                else if (tile.HasRoom && _masterMuteSnapshot.TryGetValue(tile.LiveRoomId, out var muted))
                {
                    tile.PlayerView?.SetMute(muted);
                }
            }
        }

        if (activeFocusPlayer is { } restoredFocusPlayer)
        {
            restoredFocusPlayer.SetMute(_masterMuteFocusWasMuted ?? false);
        }

        _masterMuteSnapshot = null;
        _masterMuteFocusWasMuted = null;
        IsMasterMuted = false;
        _host.SetStatus(MainWindowStatusText.MuteRestored());
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        HideFocusHint();
        CancelPendingFocusResume(clearPendingStates: true);
        ExitFocus();
    }
}
