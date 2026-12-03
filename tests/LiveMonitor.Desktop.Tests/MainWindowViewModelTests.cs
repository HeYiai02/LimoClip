using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using LiveMonitor.Core.Entities;
using LiveMonitor.Core.Enums;
using LiveMonitor.Core.Models;
using LiveMonitor.Danmaku;
using LiveMonitor.Desktop.Player;
using LiveMonitor.Desktop.ViewModels;
using Xunit;

namespace LiveMonitor.Desktop.Tests;

/// <summary>
/// MainWindowViewModel 基线测试：主库增删/筛选、布局脏标记、方案保存与切换、工作区与视图状态流转。
/// 所有测试房间都使用自定义清流平台，避免初始化时的开播状态轮询访问真实网络。
/// </summary>
[Collection(AppServicesDatabaseCollection.Name)]
public sealed class MainWindowViewModelTests
{
    private const string TestClassName = nameof(MainWindowViewModelTests);

    [Fact]
    public Task Initialize_EmptyDatabase_ShowsEmptyStateAndCreatesDefaultProfile() =>
        ViewModelTestHarness.RunMainWindowAsync(TestClassName, async (context, viewModel) =>
        {
            Assert.Empty(viewModel.Rooms);
            Assert.Empty(viewModel.FilteredRooms);
            Assert.Equal(new[] { "全部" }, viewModel.Groups);
            Assert.Single(viewModel.Profiles);
            Assert.Equal("默认方案", viewModel.Profiles[0].Name);
            Assert.Equal("默认方案", viewModel.SelectedProfile?.Name);
            Assert.Equal(2, viewModel.GridRows);
            Assert.Equal(2, viewModel.GridColumns);
            Assert.NotNull(viewModel.Layout);
            Assert.Equal(4, viewModel.WorkspaceTiles.Count);
            Assert.All(viewModel.WorkspaceTiles, tile => Assert.True(tile.IsPlaceholder));
            Assert.True(viewModel.IsWorkspaceEmpty);
            Assert.Equal("主库 0 路 · 工作区 2×2", viewModel.RoomCountText);
            Assert.False(viewModel.IsDirty);
            Assert.Single(await context.Services.Profiles.GetAllAsync());
        });

    [Fact]
    public Task Initialize_LoadsRoomsAndBuildsGroups() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                await ViewModelTestHarness.AddRoomAsync(context, 3, "丙", roomId: "cs_room_c");
                await ViewModelTestHarness.AddRoomAsync(context, 1, "甲", groupTag: "游戏", roomId: "cs_room_a");
                await ViewModelTestHarness.AddRoomAsync(context, 2, "乙", groupTag: "娱乐", roomId: "cs_room_b");
            },
            (context, viewModel) =>
            {
                Assert.Equal(3, viewModel.Rooms.Count);
                Assert.Equal(3, viewModel.FilteredRooms.Count);
                Assert.Equal(new[] { "cs_room_a", "cs_room_b", "cs_room_c" }, viewModel.FilteredRooms.Select(item => item.Room.RoomId).OrderBy(id => id));
                Assert.Equal(3, viewModel.Groups.Count);
                Assert.Equal("全部", viewModel.Groups[0]);
                Assert.Contains("娱乐", viewModel.Groups);
                Assert.Contains("游戏", viewModel.Groups);
                Assert.Equal("主库 3 路 · 工作区 2×2", viewModel.RoomCountText);
                return Task.CompletedTask;
            });

    [Fact]
    public Task SearchText_FiltersByKeyword() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                await ViewModelTestHarness.AddRoomAsync(context, 1, "一号", roomId: "cs_alpha");
                await ViewModelTestHarness.AddRoomAsync(context, 2, "二号", roomId: "cs_beta");
            },
            (context, viewModel) =>
            {
                viewModel.SearchText = "cs_alpha";
                Assert.Single(viewModel.FilteredRooms);
                Assert.Equal("cs_alpha", viewModel.FilteredRooms[0].Room.RoomId);

                viewModel.SearchText = "二号";
                Assert.Single(viewModel.FilteredRooms);
                Assert.Equal("cs_beta", viewModel.FilteredRooms[0].Room.RoomId);

                viewModel.SearchText = "不存在的关键词";
                Assert.Empty(viewModel.FilteredRooms);

                viewModel.SearchText = string.Empty;
                Assert.Equal(2, viewModel.FilteredRooms.Count);
                return Task.CompletedTask;
            });

    [Fact]
    public Task GroupFilter_FiltersByTagAndCombinesWithSearchText() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                await ViewModelTestHarness.AddRoomAsync(context, 1, "甲", groupTag: "游戏", roomId: "cs_game_1");
                await ViewModelTestHarness.AddRoomAsync(context, 2, "乙", groupTag: "娱乐", roomId: "cs_fun_1");
                await ViewModelTestHarness.AddRoomAsync(context, 3, "丙", groupTag: "游戏", roomId: "cs_game_2");
            },
            (context, viewModel) =>
            {
                Assert.Equal(3, viewModel.FilteredRooms.Count);

                viewModel.GroupFilter = "游戏";
                Assert.Equal(2, viewModel.FilteredRooms.Count);
                Assert.All(viewModel.FilteredRooms, item => Assert.Equal("游戏", item.GroupTag));

                viewModel.SearchText = "cs_game_1";
                Assert.Single(viewModel.FilteredRooms);
                Assert.Equal("cs_game_1", viewModel.FilteredRooms[0].Room.RoomId);

                viewModel.GroupFilter = "娱乐";
                Assert.Empty(viewModel.FilteredRooms);

                viewModel.GroupFilter = "全部";
                viewModel.SearchText = string.Empty;
                Assert.Equal(3, viewModel.FilteredRooms.Count);
                return Task.CompletedTask;
            });

    [Fact]
    public Task AddRoomAsync_CustomStream_AddsRoomAndRebuildsCollections() =>
        ViewModelTestHarness.RunMainWindowAsync(TestClassName, async (context, viewModel) =>
        {
            var added = await viewModel.AddRoomAsync("https://example.com/live/stream-1.flv", groupTag: " 游戏 ");

            Assert.Single(viewModel.Rooms);
            Assert.Single(viewModel.FilteredRooms);
            Assert.Equal(PlatformType.CustomStream, added.Room.Platform);
            Assert.StartsWith("cs_", added.Room.RoomId, StringComparison.Ordinal);
            Assert.Equal(1, added.Room.DisplayNumber);
            Assert.StartsWith("#1 ", added.DisplayTitle, StringComparison.Ordinal);
            Assert.Equal("游戏", added.GroupTag);
            Assert.Equal($"已添加 {added.Room.Alias}", viewModel.StatusText);
            Assert.Contains("游戏", viewModel.Groups);
            Assert.Single(await context.Services.Rooms.GetAllAsync());

            var second = await viewModel.AddRoomAsync("https://example.com/live/stream-2.flv");

            Assert.Equal(2, viewModel.Rooms.Count);
            Assert.Equal(2, second.Room.DisplayNumber);
            Assert.Equal(string.Empty, second.GroupTag);
            Assert.Equal(2, (await context.Services.Rooms.GetAllAsync()).Count);
        });

    [Fact]
    public Task AddRoomAsync_InvalidInput_ThrowsAndKeepsCollectionsEmpty() =>
        ViewModelTestHarness.RunMainWindowAsync(TestClassName, async (context, viewModel) =>
        {
            var statusBefore = viewModel.StatusText;

            var blankError = await Assert.ThrowsAsync<ArgumentException>(
                () => viewModel.AddRoomAsync("   "));
            Assert.Contains("请粘贴直播间链接或房间号。", blankError.Message);

            var urlError = await Assert.ThrowsAsync<ArgumentException>(
                () => viewModel.AddRoomAsync("not-a-stream", groupTag: null, customStream: true, referer: null, userAgent: null));
            Assert.Contains("自定义清流需要", urlError.Message);

            Assert.Empty(viewModel.Rooms);
            Assert.Empty(viewModel.FilteredRooms);
            Assert.Empty(await context.Services.Rooms.GetAllAsync());
            Assert.Equal(statusBefore, viewModel.StatusText);
        });

    [Fact]
    public Task DeleteRoomAsync_RemovesRoomAndRefreshesFilteredLists() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                await ViewModelTestHarness.AddRoomAsync(context, 1, "删除目标", roomId: "cs_delete_me");
                await ViewModelTestHarness.AddRoomAsync(context, 2, "保留目标", roomId: "cs_keep_me");
            },
            async (context, viewModel) =>
            {
                var target = viewModel.Rooms.Single(item => item.Room.RoomId == "cs_delete_me");

                await viewModel.DeleteRoomAsync(target.Id);

                Assert.Single(viewModel.Rooms);
                Assert.Single(viewModel.FilteredRooms);
                Assert.Equal("cs_keep_me", viewModel.FilteredRooms[0].Room.RoomId);
                Assert.Equal($"已从主库删除 {target.Room.Alias}", viewModel.StatusText);
                Assert.True(viewModel.IsDirty);
                Assert.Single(await context.Services.Rooms.GetAllAsync());

                await viewModel.DeleteRoomAsync(Guid.NewGuid());
                Assert.Single(viewModel.Rooms);
            });

    [Fact]
    public Task SaveAndSaveAs_PersistWorkspaceAndResetDirtyFlag() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                await ViewModelTestHarness.AddRoomAsync(context, 1, "甲", roomId: "cs_save_1");
                await ViewModelTestHarness.AddRoomAsync(context, 2, "乙", roomId: "cs_save_2");
            },
            async (context, viewModel) =>
            {
                var first = viewModel.Rooms.Single(item => item.Room.RoomId == "cs_save_1");
                var second = viewModel.Rooms.Single(item => item.Room.RoomId == "cs_save_2");
                Assert.False(viewModel.IsDirty);

                await viewModel.AddRoomToWorkspaceAsync(first.Id, startPlayback: false);

                Assert.True(viewModel.IsDirty);
                Assert.Equal($"已添加 {first.Room.Alias}", viewModel.StatusText);
                Assert.Contains(viewModel.WorkspaceTiles, tile => tile.LiveRoomId == first.Id);

                await viewModel.SaveAsync();

                Assert.False(viewModel.IsDirty);
                Assert.Equal("已保存方案「默认方案」", viewModel.StatusText);
                Assert.Single(viewModel.Profiles);

                await viewModel.AddRoomToWorkspaceAsync(second.Id, startPlayback: false);

                Assert.True(viewModel.IsDirty);
                Assert.Equal(2, viewModel.WorkspaceTiles.Count(tile => !tile.IsPlaceholder));

                await viewModel.SaveAsAsync("双路方案");

                Assert.False(viewModel.IsDirty);
                Assert.Equal(2, viewModel.Profiles.Count);
                Assert.Equal("双路方案", viewModel.SelectedProfile?.Name);
                Assert.Equal("已另存方案「双路方案」", viewModel.StatusText);
                var persisted = await context.Services.Profiles.GetAllAsync();
                Assert.Equal(2, persisted.Count);
                Assert.Contains(persisted, profile => profile.Name == "双路方案");
            });

    [Fact]
    public Task ApplyHeroLayout_WithThreeRooms_SetsHeroModeAndDirty() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                await ViewModelTestHarness.AddRoomAsync(context, 1, "甲", roomId: "cs_hero_1");
                await ViewModelTestHarness.AddRoomAsync(context, 2, "乙", roomId: "cs_hero_2");
                await ViewModelTestHarness.AddRoomAsync(context, 3, "丙", roomId: "cs_hero_3");
            },
            async (context, viewModel) =>
            {
                foreach (var room in viewModel.Rooms.ToList())
                {
                    await viewModel.AddRoomToWorkspaceAsync(room.Id, startPlayback: false);
                }

                await viewModel.ApplyHeroLayoutAsync(startPlayback: false);

                Assert.True(viewModel.IsHeroLayout);
                Assert.False(viewModel.IsCustomLayout);
                Assert.Equal("主副屏", viewModel.LayoutModeText);
                Assert.True(viewModel.IsDirty);
                Assert.Equal("已切换为主副屏布局（3 路）", viewModel.StatusText);
                Assert.Equal(3, viewModel.WorkspaceTiles.Count(tile => tile.HasRoom));
                Assert.Equal("主库 3 路 · 工作区 主副屏（3 路）", viewModel.RoomCountText);
            });

    [Fact]
    public Task RemoveRoomFromWorkspace_ClearsWorkspaceAndMarksDirty() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                await ViewModelTestHarness.AddRoomAsync(context, 1, "移出目标", roomId: "cs_remove_1");
                await ViewModelTestHarness.AddRoomAsync(context, 2, "保留房间", roomId: "cs_remove_2");
            },
            async (context, viewModel) =>
            {
                foreach (var room in viewModel.Rooms.ToList())
                {
                    await viewModel.AddRoomToWorkspaceAsync(room.Id, startPlayback: false);
                }

                var tile = viewModel.WorkspaceTiles.Single(candidate => candidate.RoomId == "cs_remove_1");
                var removedTitle = tile.DisplayTitle;

                await viewModel.RemoveRoomFromWorkspaceAsync(tile);

                Assert.DoesNotContain(viewModel.WorkspaceTiles, candidate => candidate.RoomId == "cs_remove_1");
                Assert.Equal(1, viewModel.WorkspaceTiles.Count(candidate => candidate.HasRoom));
                Assert.Equal($"已移出 {removedTitle}", viewModel.StatusText);
                Assert.True(viewModel.IsDirty);
                Assert.False(viewModel.IsWorkspaceEmpty);
            });

    [Fact]
    public Task ToggleFreeformMode_UpdatesModeTextAndDirtyFlag() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                await ViewModelTestHarness.AddRoomAsync(context, 1, "自由布局房间", roomId: "cs_free_1");
            },
            async (context, viewModel) =>
            {
                Assert.False(viewModel.IsFreeformMode);

                viewModel.ToggleFreeformMode();

                Assert.True(viewModel.IsFreeformMode);
                Assert.Equal("自由布局", viewModel.LayoutModeText);
                Assert.True(viewModel.IsDirty);
                Assert.Contains("已进入自由布局", viewModel.StatusText);
                Assert.False(viewModel.ShowDockWorkspace);

                viewModel.ToggleFreeformMode();

                Assert.False(viewModel.IsFreeformMode);
                Assert.Equal("已退出自由布局：恢复平铺布局。", viewModel.StatusText);
                Assert.Equal("自动适配", viewModel.LayoutModeText);

                var room = viewModel.Rooms.Single();
                await viewModel.AddRoomToWorkspaceAsync(room.Id, startPlayback: false);
                await viewModel.SaveAsync();
                Assert.False(viewModel.IsDirty);

                viewModel.ToggleFreeformMode();

                Assert.True(viewModel.IsFreeformMode);
                Assert.True(viewModel.IsDirty);
                Assert.Contains("已进入自由布局", viewModel.StatusText);
            });

    [Fact]
    public Task SwitchViews_TogglesVisibilityAndLoadsRecordingCenter() =>
        ViewModelTestHarness.RunMainWindowAsync(TestClassName, async (context, viewModel) =>
        {
            Assert.False(viewModel.IsRecordingCenterVisible);
            Assert.False(viewModel.IsClipStudioVisible);

            await viewModel.SwitchToRecordingCenterCommand.ExecuteAsync(null);

            Assert.True(viewModel.IsRecordingCenterVisible);
            Assert.False(viewModel.IsClipStudioVisible);
            Assert.True(viewModel.RecordingCenter.IsTargetsEmpty);
            Assert.True(viewModel.RecordingCenter.IsHistoryEmpty);
            Assert.Equal("已刷新：0 个直播间 · 0 条历史录像", viewModel.RecordingCenter.StatusText);

            viewModel.SwitchToWorkspaceCommand.Execute(null);

            Assert.False(viewModel.IsRecordingCenterVisible);
            Assert.False(viewModel.IsClipStudioVisible);
        });

    [Fact]
    public Task ProfileSwitch_WhenDirtyAndCancelled_RollsBackSelection() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                await ViewModelTestHarness.AddRoomAsync(context, 1, "甲", roomId: "cs_switch_1");
                await ViewModelTestHarness.AddRoomAsync(context, 2, "乙", roomId: "cs_switch_2");
            },
            async (context, viewModel) =>
            {
                var first = viewModel.Rooms.Single(item => item.Room.RoomId == "cs_switch_1");
                var second = viewModel.Rooms.Single(item => item.Room.RoomId == "cs_switch_2");
                await viewModel.AddRoomToWorkspaceAsync(first.Id, startPlayback: false);
                await viewModel.SaveAsAsync("方案B");

                Assert.Equal("方案B", viewModel.SelectedProfile?.Name);
                await viewModel.AddRoomToWorkspaceAsync(second.Id, startPlayback: false);
                Assert.True(viewModel.IsDirty);

                var selectedBefore = viewModel.SelectedProfile;
                var defaultProfile = viewModel.Profiles.Single(profile => profile.Name == "默认方案");
                var confirmCount = 0;
                viewModel.ConfirmProfileSwitchAsync = () =>
                {
                    confirmCount++;
                    return Task.FromResult(ProfileSwitchChoice.Cancel);
                };

                viewModel.SelectedProfile = defaultProfile;

                await ViewModelTestHarness.WaitUntilAsync(
                    () => ReferenceEquals(viewModel.SelectedProfile, selectedBefore),
                    "取消切换方案后选中项应回滚");
                Assert.Equal(1, confirmCount);
                Assert.Equal("方案B", viewModel.SelectedProfile?.Name);
                Assert.True(viewModel.IsDirty);
            });

    [Fact]
    public Task ProfileSwitch_WhenDirtyAndDiscarded_LoadsProfileAndClearsDirty() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                await ViewModelTestHarness.AddRoomAsync(context, 1, "甲", roomId: "cs_discard_1");
                await ViewModelTestHarness.AddRoomAsync(context, 2, "乙", roomId: "cs_discard_2");
            },
            async (context, viewModel) =>
            {
                var first = viewModel.Rooms.Single(item => item.Room.RoomId == "cs_discard_1");
                var second = viewModel.Rooms.Single(item => item.Room.RoomId == "cs_discard_2");
                await viewModel.AddRoomToWorkspaceAsync(first.Id, startPlayback: false);
                await viewModel.SaveAsAsync("方案C");
                await viewModel.AddRoomToWorkspaceAsync(second.Id, startPlayback: false);
                Assert.True(viewModel.IsDirty);

                var defaultProfile = viewModel.Profiles.Single(profile => profile.Name == "默认方案");
                viewModel.ConfirmProfileSwitchAsync = () => Task.FromResult(ProfileSwitchChoice.Discard);

                viewModel.SelectedProfile = defaultProfile;

                await ViewModelTestHarness.WaitUntilAsync(
                    () => viewModel.SelectedProfile?.Name == "默认方案" && !viewModel.IsDirty,
                    "丢弃改动后应载入默认方案并清除脏标记");
                Assert.Equal("默认方案", viewModel.SelectedProfile?.Name);
                Assert.False(viewModel.IsDirty);
                Assert.StartsWith("已载入方案「默认方案」", viewModel.StatusText, StringComparison.Ordinal);
            });

    [Fact]
    public Task RebuildAndRemoveRoom_UnwiresOldTilesAndClearsWiredTilesSet() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                await ViewModelTestHarness.AddRoomAsync(context, 1, "甲", roomId: "cs_wire_1");
                await ViewModelTestHarness.AddRoomAsync(context, 2, "乙", roomId: "cs_wire_2");
                await ViewModelTestHarness.AddRoomAsync(context, 3, "丙", roomId: "cs_wire_3");
            },
            async (context, viewModel) =>
            {
                var r1 = viewModel.Rooms.Single(item => item.Room.RoomId == "cs_wire_1");
                var r2 = viewModel.Rooms.Single(item => item.Room.RoomId == "cs_wire_2");
                var r3 = viewModel.Rooms.Single(item => item.Room.RoomId == "cs_wire_3");

                await viewModel.AddRoomToWorkspaceAsync(r1.Id, startPlayback: false);
                await viewModel.AddRoomToWorkspaceAsync(r2.Id, startPlayback: false);
                var wiredSet = GetWiredTiles(viewModel);
                var beforeRebuild = viewModel.WorkspaceTiles.ToList();
                Assert.Equal(beforeRebuild.Count, wiredSet.Count);

                // 添加第 3 路触发自动适配重建布局，旧窗格应全部退订并移出 _wiredTiles。
                await viewModel.AddRoomToWorkspaceAsync(r3.Id, startPlayback: false);
                var afterRebuild = viewModel.WorkspaceTiles.ToList();
                Assert.Equal(afterRebuild.Count, wiredSet.Count);
                foreach (var oldTile in beforeRebuild)
                {
                    Assert.DoesNotContain(oldTile, wiredSet);
                    AssertTileEventsCleared(oldTile);
                }

                // 自由布局分支移除单个窗格时，也应退订该窗格并移出 _wiredTiles。
                viewModel.ToggleFreeformMode();
                Assert.True(viewModel.IsFreeformMode);
                var target = afterRebuild.First(tile => tile.HasRoom);
                await viewModel.RemoveRoomFromWorkspaceAsync(target);
                Assert.DoesNotContain(target, wiredSet);
                AssertTileEventsCleared(target);

                // Dispose 后 _wiredTiles 必须全部清空，剩余窗格全部退订。
                var remaining = viewModel.WorkspaceTiles.ToList();
                viewModel.Dispose();
                Assert.Empty(wiredSet);
                foreach (var tile in remaining)
                {
                    AssertTileEventsCleared(tile);
                }
            });

    private static HashSet<RoomTileViewModel> GetWiredTiles(MainWindowViewModel viewModel)
    {
        var field = typeof(MainWindowViewModel).GetField("_wiredTiles", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsType<HashSet<RoomTileViewModel>>(field!.GetValue(viewModel));
    }

    private static void AssertTileEventsCleared(RoomTileViewModel tile)
    {
        foreach (var eventName in new[]
        {
            nameof(RoomTileViewModel.FocusRequested),
            nameof(RoomTileViewModel.RemoveRequested),
            nameof(RoomTileViewModel.SwapRequested),
        })
        {
            var field = typeof(RoomTileViewModel).GetField(eventName, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            Assert.Null(field!.GetValue(tile));
        }
    }

    [Fact]
    public Task ToggleMasterMute_AfterSwappingPanesWhileMuted_RestoresMuteStateByLiveRoomId() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                var roomA = await ViewModelTestHarness.AddRoomAsync(context, 1, "主播A", roomId: "cs_mute_a");
                var roomB = await ViewModelTestHarness.AddRoomAsync(context, 2, "主播B", roomId: "cs_mute_b");
                roomA.RawUrl = string.Empty;
                roomB.RawUrl = string.Empty;
                await context.Services.Rooms.UpdateAsync(roomA);
                await context.Services.Rooms.UpdateAsync(roomB);
            },
            async (_, viewModel) =>
            {
                viewModel.WorkspacePlayerFactory = () => new StubWorkspacePlayer();
                var roomA = viewModel.Rooms.Single(item => item.Room.RoomId == "cs_mute_a");
                var roomB = viewModel.Rooms.Single(item => item.Room.RoomId == "cs_mute_b");

                await viewModel.AddRoomToWorkspaceAsync(roomA.Id, startPlayback: false);
                await viewModel.AddRoomToWorkspaceAsync(roomB.Id, startPlayback: false);

                var tileA = viewModel.WorkspaceTiles.Single(tile => tile.LiveRoomId == roomA.Id);
                var tileB = viewModel.WorkspaceTiles.Single(tile => tile.LiveRoomId == roomB.Id);
                var playerA = new StubWorkspacePlayer { IsMuted = false };
                var playerB = new StubWorkspacePlayer { IsMuted = true };
                tileA.PlayerView = playerA;
                tileB.PlayerView = playerB;

                // 1. 开启全局静音：全部静音。
                viewModel.ToggleMasterMute();
                Assert.True(viewModel.IsMasterMuted);
                Assert.True(playerA.IsMuted);
                Assert.True(playerB.IsMuted);

                // 2. 全局静音期间互换两个窗格的房间。
                tileA.RequestSwap(tileB);
                await ViewModelTestHarness.WaitUntilAsync(
                    () => tileA.LiveRoomId == roomB.Id && tileB.LiveRoomId == roomA.Id
                        && tileA.PlayerView is not null && tileB.PlayerView is not null,
                    "等待窗格互换房间并创建播放器超时");

                // 互换后的两个窗格在全局静音开启期间均保持静音。
                Assert.True(tileA.PlayerView!.IsMuted);
                Assert.True(tileB.PlayerView!.IsMuted);

                // 3. 解除全局静音：按 LiveRoomId 恢复——房间 A 恢复有声，房间 B 保持静音。
                viewModel.ToggleMasterMute();
                Assert.False(viewModel.IsMasterMuted);
                var currentRoomATile = viewModel.WorkspaceTiles.Single(tile => tile.LiveRoomId == roomA.Id);
                var currentRoomBTile = viewModel.WorkspaceTiles.Single(tile => tile.LiveRoomId == roomB.Id);
                Assert.False(currentRoomATile.PlayerView!.IsMuted);
                Assert.True(currentRoomBTile.PlayerView!.IsMuted);
            });

    [Fact]
    public Task ToggleMasterMute_RoomAddedWhileMutedAndFocusPlayer_KeepsNewRoomMutedAndRestoresFocus() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                var roomA = await ViewModelTestHarness.AddRoomAsync(context, 1, "主播A", roomId: "cs_mute_add_a");
                var roomC = await ViewModelTestHarness.AddRoomAsync(context, 2, "主播C", roomId: "cs_mute_add_c");
                roomA.RawUrl = string.Empty;
                roomC.RawUrl = string.Empty;
                await context.Services.Rooms.UpdateAsync(roomA);
                await context.Services.Rooms.UpdateAsync(roomC);
            },
            async (_, viewModel) =>
            {
                viewModel.WorkspacePlayerFactory = () => new StubWorkspacePlayer { IsMuted = false };
                var roomA = viewModel.Rooms.Single(item => item.Room.RoomId == "cs_mute_add_a");
                var roomC = viewModel.Rooms.Single(item => item.Room.RoomId == "cs_mute_add_c");

                await viewModel.AddRoomToWorkspaceAsync(roomA.Id, startPlayback: false);
                var tileA = viewModel.WorkspaceTiles.Single(tile => tile.LiveRoomId == roomA.Id);
                tileA.PlayerView = new StubWorkspacePlayer { IsMuted = false };

                // 模拟焦点浮层处于有声态。
                var focusPlayer = new StubWorkspacePlayer { IsMuted = false };
                var activeFocusField = typeof(MainWindowViewModel).GetField("_activeFocusPlayer", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(activeFocusField);
                activeFocusField!.SetValue(viewModel, focusPlayer);

                viewModel.ToggleMasterMute();
                Assert.True(viewModel.IsMasterMuted);
                Assert.True(tileA.PlayerView.IsMuted);
                Assert.True(focusPlayer.IsMuted);

                // 全局静音期间新加入房间 C（并触发起播）：房间 C 应保持静音。
                await viewModel.AddRoomToWorkspaceAsync(roomC.Id, startPlayback: true);
                var tileC = viewModel.WorkspaceTiles.Single(tile => tile.LiveRoomId == roomC.Id);
                Assert.NotNull(tileC.PlayerView);
                Assert.True(tileC.PlayerView!.IsMuted);

                // 静音期间重连/起播进入 Playing 时也不得解除静音。
                var stubC = Assert.IsType<StubWorkspacePlayer>(tileC.PlayerView);
                stubC.SetMute(false);
                stubC.SimulatePlaying();
                Assert.True(stubC.IsMuted);

                // 解除全局静音：房间 A 与焦点浮层恢复有声，静音期间新加入的房间 C 保持静音。
                activeFocusField.SetValue(viewModel, focusPlayer);
                viewModel.ToggleMasterMute();
                var restoredA = viewModel.WorkspaceTiles.Single(tile => tile.LiveRoomId == roomA.Id);
                Assert.False(restoredA.PlayerView!.IsMuted);
                Assert.False(focusPlayer.IsMuted);
                Assert.True(tileC.PlayerView!.IsMuted);
            });

    [Fact]
    public Task Dispose_UnsubscribesDanmakuManagerEvents() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            (context, viewModel) =>
            {
                var highlightField = typeof(DanmakuManager).GetField(
                    nameof(DanmakuManager.HighlightTriggered),
                    BindingFlags.Instance | BindingFlags.NonPublic);
                var unicycleField = typeof(DanmakuManager).GetField(
                    nameof(DanmakuManager.UnicycleBlockedUserCountChanged),
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(highlightField);
                Assert.NotNull(unicycleField);

                Assert.NotNull(highlightField!.GetValue(context.Services.Danmaku));
                Assert.NotNull(unicycleField!.GetValue(context.Services.Danmaku));

                viewModel.Dispose();

                Assert.Null(highlightField.GetValue(context.Services.Danmaku));
                Assert.Null(unicycleField.GetValue(context.Services.Danmaku));
                return Task.CompletedTask;
            });

    [Fact]
    public Task StartRoomStatusMonitor_TickHandler_IsNotAsyncVoid() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            (_, viewModel) =>
            {
                var timerField = typeof(MainWindowViewModel).GetField(
                    "_roomStatusTimer",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(timerField);
                var timer = Assert.IsType<DispatcherTimer>(timerField!.GetValue(viewModel));

                var tickField = typeof(DispatcherTimer).GetField(
                    nameof(DispatcherTimer.Tick),
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(tickField);
                var tickDelegate = Assert.IsAssignableFrom<Delegate>(tickField!.GetValue(timer));

                foreach (var handler in tickDelegate.GetInvocationList())
                {
                    Assert.Null(handler.Method.GetCustomAttribute<AsyncStateMachineAttribute>());
                }

                return Task.CompletedTask;
            });

    [Fact]
    public Task RunSafeAsync_WhenActionThrows_CatchesExceptionAndReportsStatus() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async (_, viewModel) =>
            {
                await viewModel.RunSafeAsync(
                    () => Task.FromException(new InvalidOperationException("模拟异常")),
                    "测试操作");

                Assert.Equal("测试操作失败：模拟异常", viewModel.StatusText);

                // OperationCanceledException 静默忽略，不覆盖既有状态文案。
                await viewModel.RunSafeAsync(
                    () => Task.FromException(new OperationCanceledException()),
                    "取消操作");

                Assert.Equal("测试操作失败：模拟异常", viewModel.StatusText);
            });

    [Fact]
    public Task StartWorkspacePlayersAsync_StartsAllRoomsConcurrentlyWithoutBlockingOnSlowPane() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                await ViewModelTestHarness.AddRoomAsync(context, 1, "并发主播1", roomId: "cs_conc_1");
                await ViewModelTestHarness.AddRoomAsync(context, 2, "并发主播2", roomId: "cs_conc_2");
                await ViewModelTestHarness.AddRoomAsync(context, 3, "并发主播3", roomId: "cs_conc_3");
            },
            async (_, viewModel) =>
            {
                var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var playCalls = 0;
                var created = 0;
                viewModel.WorkspacePlayerFactory = () =>
                {
                    var index = Interlocked.Increment(ref created);
                    return new StubWorkspacePlayer
                    {
                        PlayHook = async ct =>
                        {
                            Interlocked.Increment(ref playCalls);
                            if (index == 1)
                            {
                                firstEntered.TrySetResult();
                                using var reg = ct.Register(() => releaseFirst.TrySetCanceled(ct));
                                await releaseFirst.Task.ConfigureAwait(false);
                            }
                        }
                    };
                };

                foreach (var roomId in new[] { "cs_conc_1", "cs_conc_2", "cs_conc_3" })
                {
                    var item = viewModel.Rooms.Single(r => r.Room.RoomId == roomId);
                    await viewModel.AddRoomToWorkspaceAsync(item.Id, startPlayback: false);
                }

                var startTask = viewModel.StartWorkspacePlayersAsync();
                await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // 第 1 路仍卡在 PlayAsync 时，第 2、3 路必须已并发进入 PlayAsync（不应串行等待第 1 路）。
                await ViewModelTestHarness.WaitUntilAsync(
                    () => Volatile.Read(ref playCalls) >= 3,
                    "并发起播时第 2、3 路不应被卡住的第 1 路阻塞");

                releaseFirst.TrySetResult();
                await startTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(3, Volatile.Read(ref playCalls));
            });

    [Fact]
    public Task LoadProfileAsync_Rebuild_StartsAllNewTilesConcurrently() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            async context =>
            {
                await ViewModelTestHarness.AddRoomAsync(context, 1, "方案并发1", roomId: "cs_prof_c1");
                await ViewModelTestHarness.AddRoomAsync(context, 2, "方案并发2", roomId: "cs_prof_c2");
                await ViewModelTestHarness.AddRoomAsync(context, 3, "方案并发3", roomId: "cs_prof_c3");
            },
            async (_, viewModel) =>
            {
                foreach (var roomId in new[] { "cs_prof_c1", "cs_prof_c2", "cs_prof_c3" })
                {
                    var item = viewModel.Rooms.Single(r => r.Room.RoomId == roomId);
                    await viewModel.AddRoomToWorkspaceAsync(item.Id, startPlayback: false);
                }

                await viewModel.SaveAsAsync("三路并发方案");
                var threeRoomProfile = viewModel.Profiles.Single(p => p.Name == "三路并发方案");
                var defaultProfile = viewModel.Profiles.Single(p => p.Name == "默认方案");

                viewModel.SelectedProfile = defaultProfile;
                await ViewModelTestHarness.WaitUntilAsync(
                    () => viewModel.SelectedProfile?.Name == "默认方案" && viewModel.WorkspaceTiles.All(t => t.IsPlaceholder),
                    "切回默认空方案超时");

                var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var playCalls = 0;
                var created = 0;
                viewModel.WorkspacePlayerFactory = () =>
                {
                    var index = Interlocked.Increment(ref created);
                    return new StubWorkspacePlayer
                    {
                        PlayHook = async ct =>
                        {
                            Interlocked.Increment(ref playCalls);
                            if (index == 1)
                            {
                                firstEntered.TrySetResult();
                                using var reg = ct.Register(() => releaseFirst.TrySetCanceled(ct));
                                await releaseFirst.Task.ConfigureAwait(false);
                            }
                        }
                    };
                };

                viewModel.SelectedProfile = threeRoomProfile;
                await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                try
                {
                    await ViewModelTestHarness.WaitUntilAsync(
                        () => Volatile.Read(ref playCalls) >= 3,
                        "方案重建分支起播时第 2、3 路不应被卡住的第 1 路阻塞");
                }
                finally
                {
                    releaseFirst.TrySetResult();
                }
            });

    private sealed class StubWorkspacePlayer : IWorkspacePlayer
    {
        public Func<CancellationToken, Task>? PlayHook { get; set; }
        public Avalonia.Controls.Control? View => null;
        public string? RoomTitle { get; set; }
        public PlayerState State { get; private set; } = PlayerState.Offline;
        public bool IsMuted { get; set; }
        public int Volume { get; private set; } = 80;
        public bool DanmakuMasterEnabled { get; set; }
        public bool DanmakuStickersEnabled { get; set; }
        public bool DanmakuEmoteImagesEnabled { get; set; }
        public bool IsPaused { get; private set; }
        public StreamQuality? CurrentQuality { get; private set; }

#pragma warning disable CS0067
        public event EventHandler? StateChanged;
        public event EventHandler? ReconnectRequested;
        public event EventHandler? RefreshRequested;
#pragma warning restore CS0067

        public void SimulatePlaying()
        {
            State = PlayerState.Playing;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public async Task PlayAsync(StreamQuality quality, CancellationToken ct = default)
        {
            CurrentQuality = quality;
            if (PlayHook is not null)
            {
                await PlayHook(ct).ConfigureAwait(false);
            }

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
        public void SetCompactMode(bool enabled) { }
        public PlayerHealthMetrics GetHealthMetrics() => PlayerHealthMetrics.Empty;
        public void PushDanmaku(IReadOnlyList<DanmakuMessage> messages) { }
        public void ClearDanmaku() { }
        public void SetChromeVisible(bool visible) { }
        public void SetDanmakuEnabled(bool enabled) { }
        public void ShowLoading(string? detail = null) { }
        public void ShowOffline(string? detail = null) { }
        public void ShowFailed(string? detail = null) { }
        public bool TryAdoptSessionFrom(IWorkspacePlayer source, string? detail = null) => false;
        public void Dispose() { }
    }
}
