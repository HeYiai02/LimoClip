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

    [Fact]
    public async Task Focus_exit_after_medium_stay_reloads_live_panes_concurrently_and_keeps_user_paused()
    {
        LiveRoom r1 = null!;
        LiveRoom r2 = null!;
        LiveRoom r3 = null!;
        await ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                r1 = await ViewModelTestHarness.AddRoomAsync(context, 1, "主播1", roomId: "cs_fmed_1");
                r2 = await ViewModelTestHarness.AddRoomAsync(context, 2, "主播2", roomId: "cs_fmed_2");
                r3 = await ViewModelTestHarness.AddRoomAsync(context, 3, "主播3", roomId: "cs_fmed_3");
            },
            async (_, viewModel) =>
            {
                var now = new DateTimeOffset(2026, 12, 3, 21, 0, 0, TimeSpan.Zero);
                viewModel.FocusClock = () => now;

                await viewModel.AddRoomToWorkspaceAsync(r1.Id, startPlayback: false);
                await viewModel.AddRoomToWorkspaceAsync(r2.Id, startPlayback: false);
                await viewModel.AddRoomToWorkspaceAsync(r3.Id, startPlayback: false);

                var tiles = viewModel.WorkspaceTiles.Where(tile => tile.HasRoom).ToArray();
                Assert.Equal(3, tiles.Length);

                var p1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var p1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var q1 = new StreamQuality("720p", "高清", 720, 30, "https://cached.example/1.flv", new Dictionary<string, string>());
                var q2 = new StreamQuality("720p", "高清", 720, 30, "https://cached.example/2.flv", new Dictionary<string, string>());
                var q3 = new StreamQuality("720p", "高清", 720, 30, "https://cached.example/3.flv", new Dictionary<string, string>());

                var p1 = new RecordingWorkspacePlayer();
                var p2 = new RecordingWorkspacePlayer();
                var p3 = new RecordingWorkspacePlayer();
                tiles[0].PlayerView = p1;
                tiles[1].PlayerView = p2;
                tiles[2].PlayerView = p3;
                viewModel.WorkspacePlayers.EnsurePlayer(tiles[0]);
                viewModel.WorkspacePlayers.EnsurePlayer(tiles[1]);
                viewModel.WorkspacePlayers.EnsurePlayer(tiles[2]);

                await p1.PlayAsync(q1);
                await p2.PlayAsync(q2);
                await p3.PlayAsync(q3);
                p1.SetMute(false);
                p2.SetMute(true);
                p3.SetPaused(true);

                p1.PlayHook = async (_, ct) =>
                {
                    p1Entered.TrySetResult();
                    using var reg = ct.Register(() => p1Release.TrySetCanceled(ct));
                    await p1Release.Task.ConfigureAwait(false);
                };

                viewModel.ApplyFocusTileState(tiles[0]);
                viewModel.PrepareFocusBackgroundPanes();
                Assert.True(p1.IsPaused);
                Assert.True(p2.IsPaused);
                Assert.True(p3.IsPaused);

                // 焦点停留 20 秒（中等时长：5s..60s），退出时应并发复拉当前画质，跳过用户原本暂停的第 3 路。
                now = now.AddSeconds(20);
                viewModel.ExitFocus();

                try
                {
                    await p1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await WaitUntilAsync(() => p2.PlayCalls >= 2, "退出焦点并发复拉时第 2 路不应被卡住的第 1 路阻塞。");
                    Assert.Equal("https://cached.example/2.flv", p2.CurrentQuality?.StreamUrl);
                    Assert.Equal(1, p3.PlayCalls);
                    Assert.True(p3.IsPaused);
                }
                finally
                {
                    p1Release.TrySetResult();
                }

                if (viewModel.LastFocusResumeTask is { } resumeTask)
                {
                    await resumeTask.WaitAsync(TimeSpan.FromSeconds(5));
                }

                Assert.Equal(2, p1.PlayCalls);
                Assert.Equal("https://cached.example/1.flv", p1.CurrentQuality?.StreamUrl);
                Assert.False(p1.IsMuted);
                Assert.True(p2.IsMuted);
                Assert.True(p3.IsPaused);
            });
    }

    [Fact]
    public async Task Focus_exit_after_long_stay_full_refreshes_background_panes_with_fresh_urls()
    {
        LiveRoom r1 = null!;
        LiveRoom r2 = null!;
        await ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                r1 = await ViewModelTestHarness.AddRoomAsync(context, 1, "长焦1", roomId: "cs_flong_1");
                r2 = await ViewModelTestHarness.AddRoomAsync(context, 2, "长焦2", roomId: "cs_flong_2");
                r1.RawUrl = "https://fresh.example/1.flv";
                r2.RawUrl = "https://fresh.example/2.flv";
                await context.Services.Rooms.UpdateAsync(r1);
                await context.Services.Rooms.UpdateAsync(r2);
            },
            async (_, viewModel) =>
            {
                var now = new DateTimeOffset(2026, 12, 3, 21, 0, 0, TimeSpan.Zero);
                viewModel.FocusClock = () => now;

                await viewModel.AddRoomToWorkspaceAsync(r1.Id, startPlayback: false);
                await viewModel.AddRoomToWorkspaceAsync(r2.Id, startPlayback: false);

                var tiles = viewModel.WorkspaceTiles.Where(tile => tile.HasRoom).ToArray();
                var p1 = new RecordingWorkspacePlayer();
                var p2 = new RecordingWorkspacePlayer();
                tiles[0].PlayerView = p1;
                tiles[1].PlayerView = p2;
                viewModel.WorkspacePlayers.EnsurePlayer(tiles[0]);
                viewModel.WorkspacePlayers.EnsurePlayer(tiles[1]);

                await p1.PlayAsync(new StreamQuality("720p", "高清", 720, 30, "https://expired.example/1.flv", new Dictionary<string, string>()));
                await p2.PlayAsync(new StreamQuality("720p", "高清", 720, 30, "https://expired.example/2.flv", new Dictionary<string, string>()));

                viewModel.ApplyFocusTileState(tiles[0]);
                viewModel.PrepareFocusBackgroundPanes();

                // 焦点停留 90 秒（>= 60s），退出时应走完整刷新拿到最新流地址。
                now = now.AddSeconds(90);
                viewModel.ExitFocus();

                Assert.NotNull(viewModel.LastFocusResumeTask);
                await viewModel.LastFocusResumeTask!.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Equal("https://fresh.example/1.flv", p1.CurrentQuality?.StreamUrl);
                Assert.Equal("https://fresh.example/2.flv", p2.CurrentQuality?.StreamUrl);
            });
    }

    [Fact]
    public async Task Focus_exit_medium_stay_when_cached_url_fails_falls_back_to_full_refresh()
    {
        LiveRoom r1 = null!;
        await ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                r1 = await ViewModelTestHarness.AddRoomAsync(context, 1, "降级刷新主播", roomId: "cs_ffallback_1");
                r1.RawUrl = "https://fresh.example/fallback.flv";
                await context.Services.Rooms.UpdateAsync(r1);
            },
            async (_, viewModel) =>
            {
                var now = new DateTimeOffset(2026, 12, 3, 21, 0, 0, TimeSpan.Zero);
                viewModel.FocusClock = () => now;

                await viewModel.AddRoomToWorkspaceAsync(r1.Id, startPlayback: false);
                var tile = viewModel.WorkspaceTiles.Single(t => t.HasRoom);
                var player = new RecordingWorkspacePlayer();
                tile.PlayerView = player;
                viewModel.WorkspacePlayers.EnsurePlayer(tile);

                await player.PlayAsync(new StreamQuality("720p", "高清", 720, 30, "https://expired.example/old.flv", new Dictionary<string, string>()));
                player.PlayHook = (quality, _) =>
                {
                    if (quality.StreamUrl == "https://expired.example/old.flv")
                    {
                        throw new InvalidOperationException("403 签名过期");
                    }

                    return Task.CompletedTask;
                };

                viewModel.ApplyFocusTileState(tile);
                viewModel.PrepareFocusBackgroundPanes();

                now = now.AddSeconds(20);
                viewModel.ExitFocus();

                Assert.NotNull(viewModel.LastFocusResumeTask);
                await viewModel.LastFocusResumeTask!.WaitAsync(TimeSpan.FromSeconds(5));

                // 先试缓存地址失败后，应自动回退到重新解析并用新地址起播成功。
                Assert.Equal("https://fresh.example/fallback.flv", player.CurrentQuality?.StreamUrl);
                Assert.Equal(PlayerState.Playing, player.State);
            });
    }

    [Fact]
    public async Task Focus_exit_while_master_muted_keeps_background_panes_muted()
    {
        LiveRoom r1 = null!;
        await ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context => r1 = await ViewModelTestHarness.AddRoomAsync(context, 1, "静音焦点主播", roomId: "cs_fmute_1"),
            async (_, viewModel) =>
            {
                await viewModel.AddRoomToWorkspaceAsync(r1.Id, startPlayback: false);
                var tile = viewModel.WorkspaceTiles.Single(t => t.HasRoom);
                var player = new RecordingWorkspacePlayer();
                tile.PlayerView = player;
                player.SetMute(false);

                viewModel.ApplyFocusTileState(tile);
                viewModel.PrepareFocusBackgroundPanes();

                // 焦点期间用户点击全局静音。
                viewModel.ToggleMasterMute();
                Assert.True(viewModel.IsMasterMuted);

                viewModel.ExitFocus();

                // 退出焦点后因为全局静音仍开启，不得将窗格错误取消静音。
                Assert.True(player.IsMuted);
            });
    }

    [Fact]
    public async Task Focus_reenter_during_exit_resume_cancels_inflight_resume_without_resuming_background()
    {
        LiveRoom r1 = null!;
        await ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context => r1 = await ViewModelTestHarness.AddRoomAsync(context, 1, "快切焦点主播", roomId: "cs_freenter_1"),
            async (_, viewModel) =>
            {
                var now = new DateTimeOffset(2026, 12, 3, 21, 0, 0, TimeSpan.Zero);
                viewModel.FocusClock = () => now;

                await viewModel.AddRoomToWorkspaceAsync(r1.Id, startPlayback: false);
                var tile = viewModel.WorkspaceTiles.Single(t => t.HasRoom);
                var player = new RecordingWorkspacePlayer();
                tile.PlayerView = player;
                viewModel.WorkspacePlayers.EnsurePlayer(tile);

                await player.PlayAsync(new StreamQuality("720p", "高清", 720, 30, "https://cached.example/reenter.flv", new Dictionary<string, string>()));

                var reloadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var reloadCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                player.PlayHook = async (_, ct) =>
                {
                    reloadEntered.TrySetResult();
                    using var reg = ct.Register(() => reloadCanceled.TrySetResult());
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                };

                viewModel.ApplyFocusTileState(tile);
                viewModel.PrepareFocusBackgroundPanes();

                now = now.AddSeconds(20);
                viewModel.ExitFocus();
                await reloadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // 恢复任务仍在拉流中时用户立刻再次进入焦点：旧恢复任务应立即被取消，且窗格继续处于暂停态。
                viewModel.ApplyFocusTileState(tile);
                viewModel.PrepareFocusBackgroundPanes();

                await reloadCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (viewModel.LastFocusResumeTask is { } resumeTask)
                {
                    await resumeTask.WaitAsync(TimeSpan.FromSeconds(5));
                }

                Assert.True(player.IsPaused);
                Assert.True(player.IsMuted);

                // 第二次退出焦点：此前恢复任务虽在中途被取消，但原始快照为播放态，
                // 本次退出焦点必须重新恢复播放并解除暂停（不得误判为用户手动暂停而永久卡死）。
                player.PlayHook = null;
                now = now.AddSeconds(20);
                viewModel.ExitFocus();
                Assert.NotNull(viewModel.LastFocusResumeTask);
                await viewModel.LastFocusResumeTask!.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.False(player.IsPaused, "二次退出焦点后后台窗格不得残留暂停态。");
                Assert.Equal(PlayerState.Playing, player.State);
            });
    }

    [Fact]
    public async Task Focus_enable_master_mute_during_focus_then_exit_and_unmute_restores_original_unmuted_room()
    {
        LiveRoom r1 = null!;
        await ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context => r1 = await ViewModelTestHarness.AddRoomAsync(context, 1, "交叉静音主播1", roomId: "cs_fcross_1"),
            async (_, viewModel) =>
            {
                await viewModel.AddRoomToWorkspaceAsync(r1.Id, startPlayback: false);
                var tile = viewModel.WorkspaceTiles.Single(t => t.HasRoom);
                var player = new RecordingWorkspacePlayer();
                tile.PlayerView = player;
                player.SetMute(false); // 进入焦点前用户已开启该房间声音

                viewModel.ApplyFocusTileState(tile);
                viewModel.PrepareFocusBackgroundPanes();
                Assert.True(player.IsMuted);

                // 焦点期间开启全局静音 → 退出焦点 → 解除全局静音。
                viewModel.ToggleMasterMute();
                Assert.True(viewModel.IsMasterMuted);

                viewModel.ExitFocus();
                Assert.True(player.IsMuted);

                viewModel.ToggleMasterMute();
                Assert.False(viewModel.IsMasterMuted);
                Assert.False(player.IsMuted, "解除全局静音后应恢复进入焦点前的有声状态，而非焦点临时静音态。");
            });
    }

    [Fact]
    public async Task Focus_disable_master_mute_during_focus_unmutes_overlay_keeps_background_muted_and_restores_on_exit()
    {
        LiveRoom r1 = null!;
        await ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context => r1 = await ViewModelTestHarness.AddRoomAsync(context, 1, "交叉静音主播2", roomId: "cs_fcross_2"),
            async (_, viewModel) =>
            {
                await viewModel.AddRoomToWorkspaceAsync(r1.Id, startPlayback: false);
                var tile = viewModel.WorkspaceTiles.Single(t => t.HasRoom);
                tile.Status = new RoomStatus(
                    tile.RoomId,
                    PlatformType.CustomStream,
                    "直播标题",
                    "主播",
                    true,
                    [new StreamQuality("720p", "高清", 720, 30, "https://example.com/live.flv", new Dictionary<string, string>())]);

                var tilePlayer = new RecordingWorkspacePlayer();
                tile.PlayerView = tilePlayer;
                tilePlayer.SetMute(false); // 开启全局静音前原本有声

                RecordingWorkspacePlayer? focusOverlay = null;
                viewModel.FocusPlayerFactory = _ =>
                {
                    focusOverlay = new RecordingWorkspacePlayer();
                    return focusOverlay;
                };
                viewModel.FocusStartupDelay = static (_, _) => Task.CompletedTask;

                // 1. 先开启全局静音
                viewModel.ToggleMasterMute();
                Assert.True(tilePlayer.IsMuted);

                // 2. 全局静音期间进入焦点全屏：浮层初始静音
                await viewModel.ToggleFocusAsync(tile);
                Assert.NotNull(focusOverlay);
                Assert.True(focusOverlay!.IsMuted);

                // 3. 焦点期间关闭全局静音：焦点浮层必须立即开声，而后台隐藏窗格必须继续静音防双声
                viewModel.ToggleMasterMute();
                Assert.False(viewModel.IsMasterMuted);
                Assert.False(focusOverlay.IsMuted, "焦点期间解除全局静音后，焦点浮层应立即恢复出声。");
                Assert.True(tilePlayer.IsMuted, "焦点尚未退出时，隐藏后台窗格不得提前解除静音。");

                // 4. 退出焦点后：后台窗格应恢复全局静音前的原始有声状态
                viewModel.ExitFocus();
                Assert.False(tilePlayer.IsMuted, "退出焦点后后台窗格应恢复全局静音前的有声状态。");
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

        public Func<StreamQuality, CancellationToken, Task>? PlayHook { get; set; }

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

        public async Task PlayAsync(StreamQuality quality, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _playCalls);
            if (PlayHook is not null)
            {
                await PlayHook(quality, ct).ConfigureAwait(false);
            }

            CurrentQuality = quality;
            IsPaused = false;
            State = PlayerState.Playing;
            StateChanged?.Invoke(this, EventArgs.Empty);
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
