using Avalonia.Controls;
using Dock.Model.Controls;
using LiveMonitor.Core.Entities;
using LiveMonitor.Core.Enums;
using LiveMonitor.Core.Interfaces;
using LiveMonitor.Core.Models;
using LiveMonitor.Desktop.Player;
using LiveMonitor.Desktop.Services;
using LiveMonitor.Desktop.ViewModels;
using Xunit;

namespace LiveMonitor.Desktop.Tests.ViewModels;

[Collection(AppServicesDatabaseCollection.Name)]
public sealed class WorkspaceFocusMuteCoordinatorTests
{
    private const string TestClassName = nameof(WorkspaceFocusMuteCoordinatorTests);

    [Fact]
    public async Task ToggleFocusAsync_AndExitFocus_RaisesExpectedPropertyChangesAndCleansUpOverlay()
    {
        LiveRoom room = null!;
        await ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                room = await ViewModelTestHarness.AddRoomAsync(context, 1, "协调器主播", roomId: "cs_coord_1");
                room.RawUrl = string.Empty;
                await context.Services.Rooms.UpdateAsync(room);
            },
            async (_, viewModel) =>
            {
                await viewModel.AddRoomToWorkspaceAsync(room.Id, startPlayback: false);
                var tile = viewModel.WorkspaceTiles.Single(t => t.HasRoom);
                tile.Status = new RoomStatus(
                    room.RoomId,
                    PlatformType.CustomStream,
                    "协调器直播",
                    "协调器主播",
                    true,
                    [new StreamQuality("1080p", "原画", 1080, 60, "https://example.com/1080", new Dictionary<string, string>())]);

                var coordinator = viewModel.FocusMute;
                var overlay = new StubOverlayPlayer();
                coordinator.FocusPlayerFactory = _ => overlay;
                coordinator.FocusStartupDelay = static (_, _) => Task.CompletedTask;

                var changed = new List<string?>();
                coordinator.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

                await coordinator.ToggleFocusAsync(tile);
                Assert.True(coordinator.IsFocused);
                Assert.Same(tile, coordinator.FocusedTile);
                Assert.Contains(nameof(WorkspaceFocusMuteCoordinator.IsFocused), changed);
                Assert.Contains(nameof(WorkspaceFocusMuteCoordinator.FocusedTitle), changed);
                Assert.Equal(1, overlay.PlayCalls);
                Assert.False(overlay.IsDisposed);

                changed.Clear();
                coordinator.ExitFocusIfTile(tile);
                Assert.False(coordinator.IsFocused);
                Assert.Null(coordinator.FocusedTile);
                Assert.True(overlay.IsDisposed);
                Assert.Contains(nameof(WorkspaceFocusMuteCoordinator.IsFocused), changed);
            });
    }

    [Fact]
    public async Task Dispose_WhileFocused_ReleasesOverlayWithoutEmittingStatusToDisposedHost()
    {
        LiveRoom room = null!;
        await ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                room = await ViewModelTestHarness.AddRoomAsync(context, 1, "释放测试主播", roomId: "cs_coord_dispose");
                room.RawUrl = string.Empty;
                await context.Services.Rooms.UpdateAsync(room);
            },
            async (_, viewModel) =>
            {
                await viewModel.AddRoomToWorkspaceAsync(room.Id, startPlayback: false);
                var tile = viewModel.WorkspaceTiles.Single(t => t.HasRoom);
                tile.Status = new RoomStatus(
                    room.RoomId,
                    PlatformType.CustomStream,
                    "标题",
                    "主播",
                    true,
                    [new StreamQuality("720p", "高清", 720, 30, "https://example.com/720", new Dictionary<string, string>())]);

                var overlay = new StubOverlayPlayer();
                viewModel.FocusPlayerFactory = _ => overlay;
                viewModel.FocusStartupDelay = static (_, _) => Task.CompletedTask;

                await viewModel.ToggleFocusAsync(tile);
                var statusBeforeDispose = viewModel.StatusText;

                viewModel.FocusMute.Dispose();
                Assert.True(overlay.IsDisposed);
                Assert.False(viewModel.IsFocused);
                Assert.Equal(statusBeforeDispose, viewModel.StatusText);
            });
    }

    private sealed class StubOverlayPlayer : IWorkspacePlayer
    {
        private readonly Avalonia.Controls.Control _view = new Avalonia.Controls.ContentControl();

        public int PlayCalls { get; private set; }
        public bool IsDisposed { get; private set; }
        public Avalonia.Controls.Control? View => _view;
        public string? RoomTitle { get; set; }
        public bool IsMuted { get; private set; }
        public int Volume { get; private set; } = 100;
        public bool IsPaused { get; private set; }
        public bool DanmakuMasterEnabled { get; set; } = true;
        public bool DanmakuStickersEnabled { get; set; } = true;
        public bool DanmakuEmoteImagesEnabled { get; set; } = true;
        public PlayerState State { get; private set; } = PlayerState.Loading;
        public StreamQuality? CurrentQuality { get; private set; }

#pragma warning disable CS0067
        public event EventHandler? StateChanged;
        public event EventHandler? ReconnectRequested;
        public event EventHandler? RefreshRequested;
#pragma warning restore CS0067

        public Task PlayAsync(StreamQuality quality, CancellationToken ct = default)
        {
            PlayCalls++;
            CurrentQuality = quality;
            State = PlayerState.Playing;
            return Task.CompletedTask;
        }

        public Task SwitchQualityAsync(StreamQuality quality, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void SetMute(bool muted) => IsMuted = muted;
        public void SetVolume(int volume) => Volume = volume;
        public void SetPaused(bool paused) => IsPaused = paused;
        public void SetCompactMode(bool enabled) { }
        public void SetChromeVisible(bool visible) { }
        public void SetDanmakuEnabled(bool enabled) { }
        public void ShowOffline(string? detail = null) => State = PlayerState.Offline;
        public void ShowLoading(string? detail = null) => State = PlayerState.Loading;
        public void ShowFailed(string? detail = null) => State = PlayerState.Failed;
        public void PushDanmaku(IReadOnlyList<DanmakuMessage> messages) { }
        public void ClearDanmaku() { }
        public PlayerHealthMetrics GetHealthMetrics() => PlayerHealthMetrics.Empty;
        public void Dispose() => IsDisposed = true;
    }
}
