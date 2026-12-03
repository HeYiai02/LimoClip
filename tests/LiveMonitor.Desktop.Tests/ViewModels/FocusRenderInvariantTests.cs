using Avalonia.Controls;
using LiveMonitor.Core.Entities;
using LiveMonitor.Core.Enums;
using LiveMonitor.Core.Models;
using LiveMonitor.Desktop.Player;
using LiveMonitor.Desktop.ViewModels;
using Xunit;

namespace LiveMonitor.Desktop.Tests.ViewModels;

/// <summary>
/// 焦点全屏渲染不变式的视图模型级回归测试：焦点进出必须同时改变
/// Dock/自由画布的可见性与「是否继续向后台窗格推弹幕」，防止再次出现
/// 「焦点浮层与后台工作区双重渲染导致弹幕掉帧」的回归。
/// </summary>
[Collection(AppServicesDatabaseCollection.Name)]
public sealed class FocusRenderInvariantTests
{
    private const string TestClassName = nameof(FocusRenderInvariantTests);

    [Fact]
    public async Task Focus_enter_hides_workspace_and_stops_pane_danmaku_push()
    {
        LiveRoom first = null!;
        LiveRoom second = null!;
        await ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                first = await ViewModelTestHarness.AddRoomAsync(context, 1, "主播一");
                second = await ViewModelTestHarness.AddRoomAsync(context, 2, "主播二");
            },
            async (_, viewModel) =>
            {
                await viewModel.AddRoomToWorkspaceAsync(first.Id, startPlayback: false);
                await viewModel.AddRoomToWorkspaceAsync(second.Id, startPlayback: false);

                var tiles = viewModel.WorkspaceTiles.Where(tile => tile.HasRoom).ToArray();
                Assert.Equal(2, tiles.Length);
                var focused = tiles[0];
                var focusedPlayer = new RecordingWorkspacePlayer();
                var otherPlayer = new RecordingWorkspacePlayer();
                focused.PlayerView = focusedPlayer;
                tiles[1].PlayerView = otherPlayer;

                Assert.True(viewModel.ShowDockWorkspace);
                Assert.True(viewModel.ShouldPushDanmakuToTiles);

                viewModel.ApplyFocusTileState(focused);
                try
                {
                    Assert.True(viewModel.IsFocused);
                    Assert.False(viewModel.ShowDockWorkspace);
                    Assert.False(viewModel.ShowFreeformCanvas);
                    Assert.False(viewModel.ShouldPushDanmakuToTiles);

                    viewModel.DispatchDanmaku(focused, [CreateMessage(focused)]);
                    Assert.Empty(focusedPlayer.Danmaku);
                    Assert.Empty(otherPlayer.Danmaku);
                }
                finally
                {
                    viewModel.ExitFocus();
                }

                Assert.False(viewModel.IsFocused);
                Assert.True(viewModel.ShowDockWorkspace);
                Assert.True(viewModel.ShouldPushDanmakuToTiles);

                viewModel.DispatchDanmaku(focused, [CreateMessage(focused)]);
                Assert.Single(focusedPlayer.Danmaku);
                Assert.Empty(otherPlayer.Danmaku);
            });
    }

    [Fact]
    public async Task Focus_enter_in_freeform_mode_hides_canvas_and_restores_on_exit()
    {
        LiveRoom room = null!;
        await ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context => room = await ViewModelTestHarness.AddRoomAsync(context, 1, "自由布局主播"),
            async (_, viewModel) =>
            {
                await viewModel.AddRoomToWorkspaceAsync(room.Id, startPlayback: false);
                viewModel.ToggleFreeformMode();
                var tile = viewModel.WorkspaceTiles.First(tile => tile.HasRoom);

                Assert.True(viewModel.IsFreeformMode);
                Assert.True(viewModel.ShowFreeformCanvas);
                Assert.False(viewModel.ShowDockWorkspace);

                viewModel.ApplyFocusTileState(tile);
                try
                {
                    Assert.False(viewModel.ShowFreeformCanvas);
                    Assert.False(viewModel.ShowDockWorkspace);
                }
                finally
                {
                    viewModel.ExitFocus();
                }

                Assert.True(viewModel.IsFreeformMode);
                Assert.True(viewModel.ShowFreeformCanvas);
                Assert.False(viewModel.ShowDockWorkspace);
            });
    }

    [Fact]
    public async Task Focus_push_gate_only_applies_to_focused_pane()
    {
        LiveRoom room = null!;
        await ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context => room = await ViewModelTestHarness.AddRoomAsync(context, 1, "单窗格主播"),
            async (_, viewModel) =>
            {
                await viewModel.AddRoomToWorkspaceAsync(room.Id, startPlayback: false);
                var tile = viewModel.WorkspaceTiles.First(tile => tile.HasRoom);
                var player = new RecordingWorkspacePlayer();
                tile.PlayerView = player;

                viewModel.ApplyFocusTileState(tile);
                try
                {
                    viewModel.DispatchDanmaku(tile, [CreateMessage(tile)]);
                    Assert.Empty(player.Danmaku);
                }
                finally
                {
                    viewModel.ExitFocus();
                }

                viewModel.DispatchDanmaku(tile, [CreateMessage(tile)]);
                Assert.Single(player.Danmaku);
            });
    }

    [Fact]
    public async Task Focus_enter_pauses_background_panes_and_exit_resumes_them()
    {
        LiveRoom first = null!;
        LiveRoom second = null!;
        await ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                first = await ViewModelTestHarness.AddRoomAsync(context, 1, "主播一");
                second = await ViewModelTestHarness.AddRoomAsync(context, 2, "主播二");
            },
            async (_, viewModel) =>
            {
                await viewModel.AddRoomToWorkspaceAsync(first.Id, startPlayback: false);
                await viewModel.AddRoomToWorkspaceAsync(second.Id, startPlayback: false);

                var tiles = viewModel.WorkspaceTiles.Where(tile => tile.HasRoom).ToArray();
                Assert.Equal(2, tiles.Length);
                var players = new RecordingWorkspacePlayer[tiles.Length];
                for (var i = 0; i < tiles.Length; i++)
                {
                    players[i] = new RecordingWorkspacePlayer();
                    tiles[i].PlayerView = players[i];
                }

                viewModel.ApplyFocusTileState(tiles[0]);
                viewModel.PrepareFocusBackgroundPanes();
                try
                {
                    // 焦点全屏只允许浮层播放器解码：后台窗格全部暂停并静音，否则隐藏窗格的
                    // mpv 仍以 60fps 解码合成，和浮层抢 GPU，弹幕会掉到 40 多帧。
                    Assert.All(players, player => Assert.True(player.IsPaused));
                    Assert.All(players, player => Assert.True(player.IsMuted));
                }
                finally
                {
                    viewModel.ExitFocus();
                }

                Assert.All(players, player => Assert.False(player.IsPaused));
                Assert.All(players, player => Assert.False(player.IsMuted));
            });
    }

    [Fact]
    public async Task Focus_exit_keeps_user_paused_panes_paused()
    {
        LiveRoom room = null!;
        await ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context => room = await ViewModelTestHarness.AddRoomAsync(context, 1, "手动暂停主播"),
            async (_, viewModel) =>
            {
                await viewModel.AddRoomToWorkspaceAsync(room.Id, startPlayback: false);
                var tile = viewModel.WorkspaceTiles.First(tile => tile.HasRoom);
                var player = new RecordingWorkspacePlayer();
                player.SetPaused(true);
                tile.PlayerView = player;

                viewModel.ApplyFocusTileState(tile);
                viewModel.PrepareFocusBackgroundPanes();
                try
                {
                    Assert.True(player.IsPaused);
                }
                finally
                {
                    viewModel.ExitFocus();
                }

                // 用户进入焦点前自己暂停过的窗格，退出后保持暂停，不能被自动恢复播放。
                Assert.True(player.IsPaused);
            });
    }

    [Fact]
    public async Task ExitFocus_WhileFocusStartupDelayInFlight_DoesNotShowFailureStatus()
    {
        LiveRoom room = null!;
        await ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context => room = await ViewModelTestHarness.AddRoomAsync(context, 1, "焦点取消主播"),
            async (_, viewModel) =>
            {
                await viewModel.AddRoomToWorkspaceAsync(room.Id, startPlayback: false);
                var tile = viewModel.WorkspaceTiles.First(candidate => candidate.HasRoom);
                var q1080 = new StreamQuality("1080p", "原画", 1080, 60, "https://example.com/1080", new Dictionary<string, string>());
                tile.Status = new RoomStatus(room.RoomId, room.Platform, "标题", "主播", true, [q1080]);

                var focusPlayer = new RecordingWorkspacePlayer();
                var delayEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseDelay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                viewModel.FocusPlayerFactory = _ => focusPlayer;
                viewModel.FocusStartupDelay = async (_, ct) =>
                {
                    delayEntered.TrySetResult(true);
                    using var reg = ct.Register(() => releaseDelay.TrySetCanceled(ct));
                    await releaseDelay.Task.ConfigureAwait(false);
                };

                var changedProps = new List<string?>();
                viewModel.PropertyChanged += (_, args) => changedProps.Add(args.PropertyName);

                var toggleTask = viewModel.ToggleFocusAsync(tile);
                await delayEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                changedProps.Clear();
                viewModel.ExitFocus();
                Assert.Contains(nameof(MainWindowViewModel.ShouldPushDanmakuToTiles), changedProps);

                releaseDelay.TrySetResult(true);
                await toggleTask.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.False(viewModel.IsFocused);
                Assert.Equal(MainWindowStatusText.FullscreenExited(), viewModel.StatusText);
                Assert.Equal(0, focusPlayer.PlayCalls);
            });
    }

    [Fact]
    public async Task FocusPlayer_RefreshAndReconnectRequested_ReplaysWithFocusQuality()
    {
        LiveRoom room = null!;
        await ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                room = await ViewModelTestHarness.AddRoomAsync(context, 1, "焦点刷新主播");
                room.RawUrl = string.Empty;
                await context.Services.Rooms.UpdateAsync(room);
            },
            async (_, viewModel) =>
            {
                await viewModel.AddRoomToWorkspaceAsync(room.Id, startPlayback: false);
                var tile = viewModel.WorkspaceTiles.First(candidate => candidate.HasRoom);
                var q1080 = new StreamQuality("1080p", "原画", 1080, 60, "https://example.com/1080", new Dictionary<string, string>());
                var q720 = new StreamQuality("720p", "高清", 720, 30, "https://example.com/720", new Dictionary<string, string>());
                tile.Status = new RoomStatus(room.RoomId, room.Platform, "标题", "主播", true, [q720, q1080]);

                var focusPlayer = new RecordingWorkspacePlayer();
                viewModel.FocusPlayerFactory = _ => focusPlayer;
                viewModel.FocusStartupDelay = (_, _) => Task.CompletedTask;

                await viewModel.ToggleFocusAsync(tile);
                Assert.Equal(1, focusPlayer.PlayCalls);
                Assert.Equal("1080p", focusPlayer.CurrentQuality?.Id);

                focusPlayer.RaiseRefreshRequested();
                await WaitUntilAsync(() => focusPlayer.PlayCalls >= 2, "等待焦点浮层响应 RefreshRequested 超时。");
                Assert.Equal("1080p", focusPlayer.CurrentQuality?.Id);

                focusPlayer.RaiseReconnectRequested();
                await WaitUntilAsync(() => focusPlayer.PlayCalls >= 3, "等待焦点浮层响应 ReconnectRequested 超时。");
                Assert.Equal("1080p", focusPlayer.CurrentQuality?.Id);

                viewModel.ExitFocus();
                focusPlayer.RaiseRefreshRequested();
                await Task.Delay(50);
                Assert.Equal(3, focusPlayer.PlayCalls);
            });
    }

    [Fact]
    public async Task BackgroundPane_BecomesPlayingDuringFocus_IsPausedAndMutedAutomatically()
    {
        LiveRoom first = null!;
        LiveRoom second = null!;
        await ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                first = await ViewModelTestHarness.AddRoomAsync(context, 1, "焦点主播");
                second = await ViewModelTestHarness.AddRoomAsync(context, 2, "后台重连主播");
            },
            async (_, viewModel) =>
            {
                await viewModel.AddRoomToWorkspaceAsync(first.Id, startPlayback: false);
                await viewModel.AddRoomToWorkspaceAsync(second.Id, startPlayback: false);
                var tiles = viewModel.WorkspaceTiles.Where(candidate => candidate.HasRoom).ToArray();
                var bgTile = tiles[1];
                var bgPlayer = new RecordingWorkspacePlayer();
                viewModel.WorkspacePlayerFactory = () => bgPlayer;
                // 通过 WorkspacePlayers.EnsurePlayer 走真实 WirePlayer 订阅链路（不预赋值 PlayerView）。
                Assert.Same(bgPlayer, viewModel.WorkspacePlayers.EnsurePlayer(bgTile));

                viewModel.ApplyFocusTileState(tiles[0]);
                viewModel.PrepareFocusBackgroundPanes();
                try
                {
                    // 模拟后台窗格在焦点期间因重连/复检重新起播进入 Playing 且打开声音/取消暂停。
                    bgPlayer.SetPaused(false);
                    bgPlayer.SetMute(false);
                    await bgPlayer.PlayAsync(
                        new StreamQuality("720p", "高清", 720, 30, "https://example.com/720", new Dictionary<string, string>()));

                    Assert.True(bgPlayer.IsPaused, "焦点全屏期间后台窗格重新起播后应自动补调 SetPaused(true)。");
                    Assert.True(bgPlayer.IsMuted, "焦点全屏期间后台窗格重新起播后应自动补调 SetMute(true)。");
                }
                finally
                {
                    viewModel.ExitFocus();
                }

                Assert.False(bgPlayer.IsPaused);
            });
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException(message);
            }

            await Task.Delay(10);
        }
    }

    private static DanmakuMessage CreateMessage(RoomTileViewModel tile) =>
        new(
            PlatformType.CustomStream,
            tile.RoomId,
            "uid",
            "观众",
            "测试弹幕",
            DateTimeOffset.UtcNow);

    /// <summary>只关心弹幕推送记录的假播放器，其余成员按契约返回空实现。</summary>
    private sealed class RecordingWorkspacePlayer : IWorkspacePlayer
    {
        private readonly Avalonia.Controls.Control _view = new ContentControl();

        private int _playCalls;
        private bool _disposed;

        public List<IReadOnlyList<DanmakuMessage>> Danmaku { get; } = [];

        public int PlayCalls => Volatile.Read(ref _playCalls);

        public Avalonia.Controls.Control? View => _view;

        public string? RoomTitle { get; set; }

        public bool IsMuted { get; private set; }

        public int Volume { get; private set; }

        public bool IsPaused { get; private set; }

        public bool DanmakuMasterEnabled { get; set; } = true;

        public bool DanmakuStickersEnabled { get; set; } = true;

        public bool DanmakuEmoteImagesEnabled { get; set; } = true;

        public PlayerState State { get; private set; } = PlayerState.Loading;

        public StreamQuality? CurrentQuality { get; private set; }

#pragma warning disable CS0067 // 假播放器不主动触发事件。
        public event EventHandler? StateChanged;
        public event EventHandler? ReconnectRequested;
        public event EventHandler? RefreshRequested;
#pragma warning restore CS0067

        public void RaiseRefreshRequested() => RefreshRequested?.Invoke(this, EventArgs.Empty);

        public void RaiseReconnectRequested() => ReconnectRequested?.Invoke(this, EventArgs.Empty);

        public Task PlayAsync(StreamQuality quality, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _playCalls);
            CurrentQuality = quality;
            State = PlayerState.Playing;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public Task SwitchQualityAsync(StreamQuality quality, CancellationToken ct = default)
        {
            CurrentQuality = quality;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            State = PlayerState.Offline;
            return Task.CompletedTask;
        }

        public void SetMute(bool muted) => IsMuted = muted;

        public void SetVolume(int volume) => Volume = volume;

        public void SetPaused(bool paused) => IsPaused = paused;

        public void SetCompactMode(bool enabled)
        {
        }

        public PlayerHealthMetrics GetHealthMetrics() => PlayerHealthMetrics.Empty;

        public void PushDanmaku(IReadOnlyList<DanmakuMessage> messages) => Danmaku.Add(messages);

        public void ClearDanmaku() => Danmaku.Clear();

        public void SetChromeVisible(bool visible)
        {
        }

        public void SetDanmakuEnabled(bool enabled)
        {
        }

        public void ShowLoading(string? detail = null)
        {
        }

        public void ShowOffline(string? detail = null)
        {
        }

        public void ShowFailed(string? detail = null)
        {
        }

        public bool TryAdoptSessionFrom(IWorkspacePlayer source, string? detail = null) => false;

        public void Dispose()
        {
            _disposed = true;
        }
    }
}
