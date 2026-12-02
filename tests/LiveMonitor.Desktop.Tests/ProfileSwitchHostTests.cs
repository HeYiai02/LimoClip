using Dock.Model.Controls;
using Dock.Model.Mvvm.Controls;
using Dock.Serializer.SystemTextJson;
using LiveMonitor.Core.Entities;
using LiveMonitor.Desktop.Services;
using LiveMonitor.Desktop.ViewModels;
using Xunit;

namespace LiveMonitor.Desktop.Tests;

/// <summary>
/// 方案切换的宿主时序回归：目标是自由布局且宿主结构会变化时，必须先通过视图回调把宿主从 Dock 切到画布，
/// 再翻转模式并重建/填充窗格；否则同一个 MpvPlayerView 会被 Dock 与画布两个 ContentPresenter 争用，
/// 下一次布局测量抛 already has a visual parent 并闪退（堆栈落在 FreeformWorkspaceCanvas.MeasureOverride）。
/// 平铺 → 自由、自由 → 平铺、平铺 → 平铺三条路径的宿主回调调用次数都在这里固定住。
/// </summary>
[Collection(AppServicesDatabaseCollection.Name)]
public sealed class ProfileSwitchHostTests
{
    private const string TestClassName = nameof(ProfileSwitchHostTests);

    [Fact]
    public Task LoadFreeformProfile_PreparesHostBeforeModeFlips() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            ArrangeRoomsAsync,
            async (_, viewModel) =>
            {
                await AddRoomsToWorkspaceAsync(viewModel, "cs_host_1", "cs_host_2");
                await viewModel.SaveAsAsync("平铺双路");

                viewModel.ToggleFreeformMode();
                Assert.True(viewModel.IsFreeformMode);
                await viewModel.SaveAsAsync("自由双路");

                var host = (IWorkspaceLayoutProfileHost)viewModel;
                await host.LoadProfileAsync(Profile(viewModel, "平铺双路"));
                Assert.False(viewModel.IsFreeformMode);

                var prepareCalls = 0;
                bool? freeformModeDuringPrepare = null;
                var tilesChanged = 0;
                viewModel.WorkspaceTilesChanged += (_, _) => tilesChanged++;
                viewModel.PrepareFreeformHostAsync = () =>
                {
                    prepareCalls++;
                    // 回调必须在模式翻转之前：视图此时仍按平铺状态拆 Dock、解绑播放器。
                    freeformModeDuringPrepare = viewModel.IsFreeformMode;
                    return Task.CompletedTask;
                };

                await host.LoadProfileAsync(Profile(viewModel, "自由双路"));

                Assert.Equal(1, prepareCalls);
                Assert.False(freeformModeDuringPrepare);
                Assert.True(viewModel.IsFreeformMode);
                Assert.NotNull(viewModel.FreeformDocument);
                Assert.True(tilesChanged >= 1, "进入自由布局后必须通知视图填充画布窗格");
            });

    [Fact]
    public Task LoadFreeformProfile_WithDifferentStructure_RepreparesHost() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            ArrangeRoomsAsync,
            async (_, viewModel) =>
            {
                await AddRoomsToWorkspaceAsync(viewModel, "cs_host_1", "cs_host_2");
                await viewModel.SaveAsAsync("平铺双路");

                viewModel.ToggleFreeformMode();
                await viewModel.SaveAsAsync("自由双路");
                await ((IWorkspaceLayoutProfileHost)viewModel).LoadProfileAsync(Profile(viewModel, "平铺双路"));

                await AddRoomsToWorkspaceAsync(viewModel, "cs_host_3");
                viewModel.ToggleFreeformMode();
                Assert.True(viewModel.IsFreeformMode);
                await viewModel.SaveAsAsync("自由三路");

                var prepareCalls = 0;
                bool? freeformModeDuringPrepare = null;
                viewModel.PrepareFreeformHostAsync = () =>
                {
                    prepareCalls++;
                    freeformModeDuringPrepare = viewModel.IsFreeformMode;
                    return Task.CompletedTask;
                };

                await ((IWorkspaceLayoutProfileHost)viewModel).LoadProfileAsync(Profile(viewModel, "自由双路"));

                // 自由方案结构不一致：画布要重建，必须先清空宿主上的播放器再换窗格。
                Assert.Equal(1, prepareCalls);
                Assert.True(freeformModeDuringPrepare);
                Assert.True(viewModel.IsFreeformMode);
            });

    [Fact]
    public Task LoadTiledProfileFromFreeform_LeavesHostBeforeModeFlips() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            ArrangeRoomsAsync,
            async (_, viewModel) =>
            {
                await AddRoomsToWorkspaceAsync(viewModel, "cs_host_1", "cs_host_2");
                await viewModel.SaveAsAsync("平铺双路");

                viewModel.ToggleFreeformMode();
                Assert.True(viewModel.IsFreeformMode);
                await viewModel.SaveAsAsync("自由双路");

                var leaveCalls = 0;
                var prepareCalls = 0;
                viewModel.LeaveFreeformHostAsync = () =>
                {
                    leaveCalls++;
                    // 回调必须在模式翻转之前：视图此时仍能按自由布局状态清理画布宿主。
                    Assert.True(viewModel.IsFreeformMode);
                    viewModel.DetachWorkspacePlayers();
                    return Task.CompletedTask;
                };
                viewModel.PrepareFreeformHostAsync = () =>
                {
                    prepareCalls++;
                    return Task.CompletedTask;
                };

                await ((IWorkspaceLayoutProfileHost)viewModel).LoadProfileAsync(Profile(viewModel, "平铺双路"));

                Assert.Equal(1, leaveCalls);
                Assert.Equal(0, prepareCalls);
                Assert.False(viewModel.IsFreeformMode);
            });

    [Fact]
    public Task LoadTiledProfileFromTiled_DoesNotTouchFreeformHost() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            ArrangeRoomsAsync,
            async (_, viewModel) =>
            {
                await AddRoomsToWorkspaceAsync(viewModel, "cs_host_1", "cs_host_2");
                await viewModel.SaveAsAsync("平铺双路");
                await AddRoomsToWorkspaceAsync(viewModel, "cs_host_3");
                await viewModel.SaveAsAsync("平铺三路");

                var leaveCalls = 0;
                var prepareCalls = 0;
                viewModel.LeaveFreeformHostAsync = () =>
                {
                    leaveCalls++;
                    return Task.CompletedTask;
                };
                viewModel.PrepareFreeformHostAsync = () =>
                {
                    prepareCalls++;
                    return Task.CompletedTask;
                };

                await ((IWorkspaceLayoutProfileHost)viewModel).LoadProfileAsync(Profile(viewModel, "平铺双路"));

                Assert.Equal(0, leaveCalls);
                Assert.Equal(0, prepareCalls);
                Assert.False(viewModel.IsFreeformMode);
                Assert.Equal(2, viewModel.WorkspaceTiles.Count(tile => tile.HasRoom));
            });

    [Fact]
    public Task LoadProfileAsync_SameFourPanesGridToHero_RebuildsHeroTopology() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            ArrangeFourRoomsAsync,
            async (_, viewModel) =>
            {
                var host = (IWorkspaceLayoutProfileHost)viewModel;
                var grid = BuildProfile(
                    "四格均分",
                    new WorkspaceDockBuilder().CreateGrid(2, 2, Tile),
                    Slots(viewModel, "cs_host_1", "cs_host_2", "cs_host_3", "cs_host_4"));
                var hero = BuildProfile(
                    "主副屏",
                    new WorkspaceDockBuilder().CreateHeroAndSideColumn(4, Tile),
                    Slots(viewModel, "cs_host_1", "cs_host_2", "cs_host_3", "cs_host_4"));

                await host.LoadProfileAsync(grid);
                Assert.False(viewModel.IsHeroLayout);

                await host.LoadProfileAsync(hero);

                // 同样的 4 个 PaneId、不同 Dock 拓扑：必须完整重建，否则主副屏方案会静默套在旧网格上。
                Assert.True(viewModel.IsHeroLayout);
                Assert.True(WorkspaceDockBuilder.ContainsDockId(viewModel.Layout, "workspace-hero"));
                Assert.Equal(4, viewModel.WorkspaceTiles.Count(tile => tile.HasRoom));
            });

    [Fact]
    public Task LoadProfileAsync_SameFourPanesDifferentProportions_AppliesNewProportionsAndRaisesRestored() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            ArrangeFourRoomsAsync,
            async (_, viewModel) =>
            {
                var host = (IWorkspaceLayoutProfileHost)viewModel;
                var uniform = BuildProfile(
                    "均匀四格",
                    new WorkspaceDockBuilder().CreateGrid(2, 2, Tile),
                    Slots(viewModel, "cs_host_1", "cs_host_2", "cs_host_3", "cs_host_4"));
                var custom = BuildProfile(
                    "自定义比例",
                    CreateCustomRatioGrid(),
                    Slots(viewModel, "cs_host_1", "cs_host_2", "cs_host_3", "cs_host_4"));

                await host.LoadProfileAsync(uniform);
                var restored = 0;
                viewModel.ProportionsRestored += (_, _) => restored++;

                await host.LoadProfileAsync(custom);

                // 同一批 PaneId 只换比例：不重建 Dock 树，但必须把新比例套回现有树并让视图同步分割条。
                Assert.True(restored > 0, "原地复用分支套用新比例后必须触发 ProportionsRestored");
                var rows = Rows(viewModel.Layout!);
                Assert.Equal(2, rows.Count);
                Assert.Equal(0.65, rows[0].Proportion, 3);
                Assert.Equal(0.35, rows[1].Proportion, 3);
                var panes = ToolDocks(viewModel.Layout!);
                Assert.Equal(4, panes.Count);
                Assert.Equal(0.7, panes[0].Proportion, 3);
                Assert.Equal(0.3, panes[1].Proportion, 3);
            });

    [Fact]
    public Task LoadProfileAsync_DifferentPaneCount_NotifiesLayoutProfilesLoaded() =>
        ViewModelTestHarness.RunMainWindowAsync(
            TestClassName,
            ArrangeTwoRoomsAsync,
            async (_, viewModel) =>
            {
                var host = (IWorkspaceLayoutProfileHost)viewModel;
                var twoPane = BuildProfile(
                    "双路",
                    new WorkspaceDockBuilder().CreateGrid(1, 2, Tile),
                    Slots(viewModel, "cs_host_1", "cs_host_2"));

                // 4 格 → 2 格：窗格集合变化，走完整重建分支。
                await host.LoadProfileAsync(twoPane);

                // 重建分支也要把「已加载方案」基准同步成刚载入的方案；否则脏状态下取消切换时
                // 会回滚到上一个方案（这里是初始化时的默认方案），而不是用户实际正在看的方案。
                viewModel.LayoutProfiles.MarkDirty();
                viewModel.ConfirmProfileSwitchAsync = () => Task.FromResult(ProfileSwitchChoice.Cancel);
                var alternative = new LayoutProfile { Name = "另一个方案" };
                viewModel.Profiles.Add(alternative);
                viewModel.SelectedProfile = alternative;

                await ViewModelTestHarness.WaitUntilAsync(
                    () => ReferenceEquals(viewModel.SelectedProfile, twoPane),
                    "取消切换后应回滚到宿主刚加载的方案，说明重建分支同步过「已加载方案」");
            });

    private static async Task ArrangeFourRoomsAsync(ViewModelTestHarness.ViewModelTestContext context)
    {
        await ArrangeRoomsWithoutStreamAsync(
            context,
            (1, "甲", "cs_host_1"),
            (2, "乙", "cs_host_2"),
            (3, "丙", "cs_host_3"),
            (4, "丁", "cs_host_4"));
    }

    private static async Task ArrangeTwoRoomsAsync(ViewModelTestHarness.ViewModelTestContext context)
    {
        await ArrangeRoomsWithoutStreamAsync(context, (1, "甲", "cs_host_1"), (2, "乙", "cs_host_2"));
    }

    /// <summary>
    /// 布局切换用例只需要窗格与 Dock 树，不需要真实拉流：清掉清流地址后
    /// 清流 Provider 会立刻报错，重建分支里的 await _players.StartAsync 快速失败，
    /// 避免每一路都等约 5 秒的播放探测超时。
    /// </summary>
    private static async Task ArrangeRoomsWithoutStreamAsync(
        ViewModelTestHarness.ViewModelTestContext context,
        params (int DisplayNumber, string Alias, string RoomId)[] rooms)
    {
        foreach (var (displayNumber, alias, roomId) in rooms)
        {
            var room = await ViewModelTestHarness.AddRoomAsync(context, displayNumber, alias, roomId: roomId);
            room.RawUrl = string.Empty;
            await context.Services.Rooms.UpdateAsync(room);
        }
    }

    private static RoomTileViewModel Tile(string paneId) => new(paneId, null);

    private static IRootDock CreateCustomRatioGrid()
    {
        var layout = new WorkspaceDockBuilder().CreateGrid(2, 2, Tile);
        var rows = Rows(layout);
        rows[0].Proportion = 0.65;
        rows[1].Proportion = 0.35;
        var panes = ToolDocks(layout);
        panes[0].Proportion = 0.7;
        panes[1].Proportion = 0.3;
        return layout;
    }

    private static List<ProportionalDock> Rows(IRootDock layout) =>
        WorkspaceLayoutCoordinator.EnumerateDockables(layout)
            .OfType<ProportionalDock>()
            .Where(dock => dock.Id.StartsWith("workspace-row-", StringComparison.Ordinal))
            .OrderBy(dock => dock.Id, StringComparer.Ordinal)
            .ToList();

    private static List<ToolDock> ToolDocks(IRootDock layout) =>
        WorkspaceLayoutCoordinator.EnumerateDockables(layout)
            .OfType<ToolDock>()
            .OrderBy(dock => dock.ActiveDockable?.Id, StringComparer.Ordinal)
            .ToList();

    /// <summary>按 PaneId 绑定直播间，构造一个和「保存方案」落库结果等价的方案对象。</summary>
    private static LayoutProfile BuildProfile(
        string name,
        IRootDock layout,
        IReadOnlyList<(string PaneId, Guid LiveRoomId)> slots)
    {
        var profile = new LayoutProfile
        {
            Name = name,
            DockLayoutJson = new DockSerializer().Serialize(layout)
        };
        foreach (var (paneId, liveRoomId) in slots)
        {
            profile.Slots.Add(new LayoutSlot
            {
                LayoutProfileId = profile.Id,
                PaneId = paneId,
                LiveRoomId = liveRoomId
            });
        }

        return profile;
    }

    private static (string PaneId, Guid LiveRoomId)[] Slots(MainWindowViewModel viewModel, params string[] roomIds) =>
        roomIds
            .Select((roomId, index) => ($"pane-{index + 1}", viewModel.Rooms.Single(room => room.Room.RoomId == roomId).Id))
            .ToArray();

    private static async Task ArrangeRoomsAsync(ViewModelTestHarness.ViewModelTestContext context)
    {
        await ViewModelTestHarness.AddRoomAsync(context, 1, "甲", roomId: "cs_host_1");
        await ViewModelTestHarness.AddRoomAsync(context, 2, "乙", roomId: "cs_host_2");
        await ViewModelTestHarness.AddRoomAsync(context, 3, "丙", roomId: "cs_host_3");
    }

    private static async Task AddRoomsToWorkspaceAsync(MainWindowViewModel viewModel, params string[] roomIds)
    {
        foreach (var roomId in roomIds)
        {
            var room = viewModel.Rooms.Single(item => item.Room.RoomId == roomId);
            await viewModel.AddRoomToWorkspaceAsync(room.Id, startPlayback: false);
        }
    }

    private static LiveMonitor.Core.Entities.LayoutProfile Profile(MainWindowViewModel viewModel, string name) =>
        viewModel.Profiles.Single(profile => profile.Name == name);
}
