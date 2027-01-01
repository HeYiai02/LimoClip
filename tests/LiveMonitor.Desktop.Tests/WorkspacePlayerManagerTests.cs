using Avalonia.Controls;
using LiveMonitor.Core.Enums;
using LiveMonitor.Core.Models;
using LiveMonitor.Desktop.Player;
using LiveMonitor.Desktop.Services;
using LiveMonitor.Desktop.ViewModels;
using Xunit;

namespace LiveMonitor.Desktop.Tests;

/// <summary>
/// WorkspacePlayerManager 的接缝测试：通过 internal 工厂注入假播放器，验证槽位句柄的
/// 复用/迁移/释放与 Dispose 语义，不启动 mpv、不访问网络。
/// </summary>
[Collection(AppServicesDatabaseCollection.Name)]
public sealed class WorkspacePlayerManagerTests
{
    private const string TestClassName = nameof(WorkspacePlayerManagerTests);

    [Fact]
    public async Task EnsurePlayer_SamePane_ReusesSameHandle()
    {
        await ViewModelTestHarness.RunServicesAsync(TestClassName, context =>
        {
            var factory = new FakePlayerFactory();
            using var manager = new WorkspacePlayerManager(context.Services, factory.Create);
            var tile = CreateTile("pane-1");

            var first = manager.EnsurePlayer(tile);
            var second = manager.EnsurePlayer(tile);

            Assert.Same(first, second);
            Assert.Same(first, tile.PlayerView);
            Assert.Equal(1, factory.CreatedCount);
            Assert.True(first.IsMuted, "WirePlayer 应默认静音窗格播放器");
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task EnsurePlayer_DifferentPanes_CreateIndependentHandles()
    {
        await ViewModelTestHarness.RunServicesAsync(TestClassName, context =>
        {
            var factory = new FakePlayerFactory();
            using var manager = new WorkspacePlayerManager(context.Services, factory.Create);
            var first = CreateTile("pane-1");
            var second = CreateTile("pane-2");

            var firstPlayer = manager.EnsurePlayer(first);
            var secondPlayer = manager.EnsurePlayer(second);

            Assert.NotSame(firstPlayer, secondPlayer);
            Assert.Same(firstPlayer, first.PlayerView);
            Assert.Same(secondPlayer, second.PlayerView);
            Assert.Equal(2, factory.CreatedCount);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task EnsurePlayer_ExistingTilePlayer_IsAdoptedWithoutCreatingNew()
    {
        await ViewModelTestHarness.RunServicesAsync(TestClassName, context =>
        {
            var factory = new FakePlayerFactory();
            var manager = new WorkspacePlayerManager(context.Services, factory.Create);
            var tile = CreateTile("pane-1");
            var existing = new FakeWorkspacePlayer();
            tile.PlayerView = existing;

            var player = manager.EnsurePlayer(tile);

            Assert.Same(existing, player);
            Assert.Equal(0, factory.CreatedCount);
            // 已存在的句柄同样纳入跟踪：管理器 Dispose 时兜底释放。
            manager.Dispose();
            Assert.Equal(1, existing.DisposeCount);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ApplyQuality_WhenTwelvePanesTrackedBeforeOthersResolve_SelectsCompactQualityImmediately()
    {
        await ViewModelTestHarness.RunServicesAsync(TestClassName, async context =>
        {
            var factory = new FakePlayerFactory();
            using var manager = new WorkspacePlayerManager(context.Services, factory.Create);

            // 模拟 12 路并发起播：真实 MpvPlayerView 构造时初始态为 Offline（尚未写回 _statuses）。
            var tiles = Enumerable.Range(1, 12).Select(i =>
            {
                var t = CreateTile($"pane-{i}");
                t.LiveRoomId = Guid.NewGuid();
                return t;
            }).ToArray();
            var players = tiles.Select(tile => (FakeWorkspacePlayer)manager.EnsurePlayer(tile)).ToArray();

            var q1080 = new StreamQuality("1080p", "原画", 1080, 60, "https://example.com/1080", new Dictionary<string, string>());
            var q720 = new StreamQuality("720p", "高清", 720, 30, "https://example.com/720", new Dictionary<string, string>());
            var q480 = new StreamQuality("480p", "标清", 480, 30, "https://example.com/480", new Dictionary<string, string>());
            var multiQualityStatus = new RoomStatus("room-1", PlatformType.CustomStream, "标题", "主播", true, [q1080, q720, q480]);

            players[0].CurrentQuality = q720;
            players[0].State = PlayerState.Playing;
            manager.SetRoomStatusForTest(tiles[0].PaneId, multiQualityStatus);

            await manager.ApplyQualityAsync(tiles[0], players[0]);
            Assert.Equal("480p", players[0].CurrentQuality?.Id);
        });
    }

    [Fact]
    public async Task StartAsync_SecondPaneForSameRoomWithinCacheTtl_ReusesCachedStatusUntilExpired()
    {
        await ViewModelTestHarness.RunServicesAsync(TestClassName, async context =>
        {
            var now = new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);
            var provider = new CountingStreamProvider(PlatformType.Bilibili, attempt =>
                new RoomStatus("1001", PlatformType.Bilibili, $"标题{attempt}", "主播", true,
                    [new StreamQuality("720p", "高清", 720, 30, $"https://cdn.example/live-{attempt}.flv", new Dictionary<string, string>())]));
            context.Services.Platforms.ReplaceProvider(provider);

            var room = new LiveMonitor.Core.Entities.LiveRoom
            {
                Id = Guid.NewGuid(),
                DisplayNumber = 1,
                Platform = PlatformType.Bilibili,
                RoomId = "1001",
                RawUrl = "https://live.bilibili.com/1001",
                Alias = "测试B站",
                CreatedAt = DateTime.UtcNow
            };
            await context.Services.Rooms.AddAsync(room);

            var factory = new FakePlayerFactory();
            using var manager = new WorkspacePlayerManager(context.Services, factory.Create, clock: () => now);

            var pane1 = new RoomTileViewModel("pane-1", room);
            await manager.StartAsync(pane1);
            Assert.Equal(1, provider.QueryCount);
            Assert.True(manager.TryGetKnownLiveStatus(room.Id));

            // 模拟切换自由画布/主副屏重建：旧窗格销毁后 5 秒内新窗格起播同一房间，应直接命中缓存不重打平台接口。
            manager.RemovePlayer(pane1);
            now = now.AddSeconds(5);
            var pane2 = new RoomTileViewModel("pane-2", room);
            await manager.StartAsync(pane2);
            Assert.Equal(1, provider.QueryCount);
            Assert.Equal("https://cdn.example/live-1.flv", pane2.PlayerView?.CurrentQuality?.StreamUrl);

            // 超过 TTL 后再次重建起播，应重新向平台解析最新地址。
            manager.RemovePlayer(pane2);
            now = now.Add(WorkspacePlayerManager.RoomStatusCacheTtl).AddSeconds(1);
            var pane3 = new RoomTileViewModel("pane-3", room);
            await manager.StartAsync(pane3);
            Assert.Equal(2, provider.QueryCount);
            Assert.Equal("https://cdn.example/live-2.flv", pane3.PlayerView?.CurrentQuality?.StreamUrl);
        });
    }

    [Fact]
    public async Task StartAsync_WhenCachedStreamPlayFails_InvalidatesCacheAndRetriesFreshProviderUrl()
    {
        await ViewModelTestHarness.RunServicesAsync(TestClassName, async context =>
        {
            var now = new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);
            var provider = new CountingStreamProvider(PlatformType.Bilibili, attempt =>
                new RoomStatus("1002", PlatformType.Bilibili, "标题", "主播", true,
                    [new StreamQuality("720p", "高清", 720, 30, $"https://cdn.example/token-{attempt}.flv", new Dictionary<string, string>())]));
            context.Services.Platforms.ReplaceProvider(provider);

            var room = new LiveMonitor.Core.Entities.LiveRoom
            {
                Id = Guid.NewGuid(),
                DisplayNumber = 2,
                Platform = PlatformType.Bilibili,
                RoomId = "1002",
                RawUrl = "https://live.bilibili.com/1002",
                Alias = "防过期回退测试",
                CreatedAt = DateTime.UtcNow
            };
            await context.Services.Rooms.AddAsync(room);

            var pane2Players = new List<FakeWorkspacePlayer>();
            var rejectFirstTokenOnNextPlayer = false;
            using var manager = new WorkspacePlayerManager(
                context.Services,
                () =>
                {
                    var p = new FakeWorkspacePlayer
                    {
                        FailStreamUrlPredicate = url => rejectFirstTokenOnNextPlayer && url.Contains("token-1", StringComparison.Ordinal)
                    };
                    if (rejectFirstTokenOnNextPlayer)
                    {
                        pane2Players.Add(p);
                    }

                    return p;
                },
                clock: () => now);

            var pane1 = new RoomTileViewModel("pane-1", room);
            await manager.StartAsync(pane1);
            Assert.Equal(1, provider.QueryCount);

            manager.RemovePlayer(pane1);
            rejectFirstTokenOnNextPlayer = true;
            var pane2 = new RoomTileViewModel("pane-2", room);
            await manager.StartAsync(pane2);

            Assert.Equal(2, provider.QueryCount);
            Assert.Equal(PlayerState.Playing, pane2.PlayerView?.State);
            Assert.Equal("https://cdn.example/token-2.flv", pane2.PlayerView?.CurrentQuality?.StreamUrl);
            Assert.Equal(
                ["https://cdn.example/token-1.flv", "https://cdn.example/token-2.flv"],
                Assert.Single(pane2Players).AttemptedUrls);
        });
    }

    [Fact]
    public async Task RefreshTileAsync_InvalidatesCachedStatusAndForcesProviderRequery()
    {
        await ViewModelTestHarness.RunServicesAsync(TestClassName, async context =>
        {
            var now = new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);
            var provider = new CountingStreamProvider(PlatformType.Bilibili, attempt =>
                new RoomStatus("1003", PlatformType.Bilibili, "标题", "主播", true,
                    [new StreamQuality("720p", "高清", 720, 30, $"https://cdn.example/refresh-{attempt}.flv", new Dictionary<string, string>())]));
            context.Services.Platforms.ReplaceProvider(provider);

            var room = new LiveMonitor.Core.Entities.LiveRoom
            {
                Id = Guid.NewGuid(),
                DisplayNumber = 3,
                Platform = PlatformType.Bilibili,
                RoomId = "1003",
                RawUrl = "https://live.bilibili.com/1003",
                Alias = "手动刷新失效缓存",
                CreatedAt = DateTime.UtcNow
            };
            await context.Services.Rooms.AddAsync(room);

            var factory = new FakePlayerFactory();
            using var manager = new WorkspacePlayerManager(context.Services, factory.Create, clock: () => now);
            var tile = new RoomTileViewModel("pane-1", room);
            await manager.StartAsync(tile);
            Assert.Equal(1, provider.QueryCount);

            await manager.RefreshTileAsync(tile);
            Assert.Equal(2, provider.QueryCount);
            Assert.Equal("https://cdn.example/refresh-2.flv", tile.PlayerView?.CurrentQuality?.StreamUrl);
        });
    }

    [Fact]
    public async Task RemovePlayer_DisposesHandleAndClearsSlot_AndIsIdempotent()
    {
        await ViewModelTestHarness.RunServicesAsync(TestClassName, context =>
        {
            var factory = new FakePlayerFactory();
            var manager = new WorkspacePlayerManager(context.Services, factory.Create);
            var tile = CreateTile("pane-1");
            var player = Assert.IsType<FakeWorkspacePlayer>(manager.EnsurePlayer(tile));

            manager.RemovePlayer(tile);

            Assert.Null(tile.PlayerView);
            Assert.Equal(1, player.DisposeCount);

            // 重复移除不应再次释放已释放的句柄。
            manager.RemovePlayer(tile);
            Assert.Equal(1, player.DisposeCount);

            // 移除后再起播会创建新句柄，而不是复活旧句柄。
            var replacement = manager.EnsurePlayer(tile);
            Assert.NotSame(player, replacement);
            Assert.Equal(2, factory.CreatedCount);

            manager.Dispose();
            Assert.Equal(1, player.DisposeCount);
            Assert.Equal(1, factory.Created[1].DisposeCount);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task Dispose_ReleasesAllTrackedHandles_AndIsIdempotent()
    {
        await ViewModelTestHarness.RunServicesAsync(TestClassName, context =>
        {
            var factory = new FakePlayerFactory();
            var manager = new WorkspacePlayerManager(context.Services, factory.Create);
            var first = Assert.IsType<FakeWorkspacePlayer>(manager.EnsurePlayer(CreateTile("pane-1")));
            var second = Assert.IsType<FakeWorkspacePlayer>(manager.EnsurePlayer(CreateTile("pane-2")));

            manager.Dispose();

            Assert.Equal(1, first.DisposeCount);
            Assert.Equal(1, second.DisposeCount);

            manager.Dispose();

            Assert.Equal(1, first.DisposeCount);
            Assert.Equal(1, second.DisposeCount);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task Disposed_OperationsThrowObjectDisposedException()
    {
        await ViewModelTestHarness.RunServicesAsync(TestClassName, context =>
        {
            var factory = new FakePlayerFactory();
            var manager = new WorkspacePlayerManager(context.Services, factory.Create);
            var tile = CreateTile("pane-1");
            var player = Assert.IsType<FakeWorkspacePlayer>(manager.EnsurePlayer(tile));
            manager.Dispose();

            Assert.Throws<ObjectDisposedException>(() => manager.EnsurePlayer(CreateTile("pane-2")));
            Assert.Throws<ObjectDisposedException>(() => manager.RemovePlayer(tile));

            Assert.Equal(1, factory.CreatedCount);
            Assert.Equal(1, player.DisposeCount);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task SizeChanged_WhileAdaptiveDegradedOrDropProtected_DoesNotUpgradeBackToOriginalQuality()
    {
        await ViewModelTestHarness.RunServicesAsync(TestClassName, async context =>
        {
            var highLoad = new GpuLoadSnapshot(95, 90);
            var gpuLoad = GpuLoadSnapshot.Empty;
            var factory = new FakePlayerFactory();
            using var manager = new WorkspacePlayerManager(context.Services, factory.Create, () => gpuLoad);

            var tile = CreateTile("pane-drop");
            var player = Assert.IsType<FakeWorkspacePlayer>(manager.EnsurePlayer(tile));
            // 模拟大窗格（高度 900），策略正常会选 1080P 原画。
            player.View!.Height = 900;
            player.View.Arrange(new Avalonia.Rect(0, 0, 1600, 900));

            var q1080 = new StreamQuality("1080p", "原画", 1080, 60, "https://example.com/1080", new Dictionary<string, string>());
            var q720 = new StreamQuality("720p", "高清", 720, 60, "https://example.com/720", new Dictionary<string, string>());
            var q480 = new StreamQuality("480p", "标清", 480, 30, "https://example.com/480", new Dictionary<string, string>());
            var status = new RoomStatus("1001", PlatformType.Bilibili, "标题", "主播", true, [q1080, q720, q480]);
            manager.SetRoomStatusForTest(tile.PaneId, status);
            await player.PlayAsync(q1080);

            // 1. 单窗格丢帧降档到 720P 后，SizeChanged 触发 ApplyQualityAsync 不得把画质升回 1080P。
            await manager.DowngradeForTestAsync(tile.PaneId, player, status);
            Assert.Equal("720p", player.CurrentQuality?.Id);

            await manager.ApplyQualityAsync(tile, player);
            Assert.Equal("720p", player.CurrentQuality?.Id);

            // 2. 继续降到 480P 再触发一次进入单窗格 15fps 保护态后，ApplyQualityAsync 不得清除 15fps 紧凑模式。
            await manager.DowngradeForTestAsync(tile.PaneId, player, status);
            Assert.Equal("480p", player.CurrentQuality?.Id);
            await manager.DowngradeForTestAsync(tile.PaneId, player, status);
            Assert.True(player.IsCompact);

            await manager.ApplyQualityAsync(tile, player);
            Assert.Equal("480p", player.CurrentQuality?.Id);
            Assert.True(player.IsCompact, "SizeChanged 防抖回调不得清除单窗格丢帧触发的 15fps 保护态。");

            // 3. 全局 GPU 持续高压进入自适应降级后，新窗格即使在大窗高度也不得升回 1080P。
            var adaptiveTile = CreateTile("pane-gpu");
            var adaptivePlayer = Assert.IsType<FakeWorkspacePlayer>(manager.EnsurePlayer(adaptiveTile));
            adaptivePlayer.View!.Height = 900;
            adaptivePlayer.View.Arrange(new Avalonia.Rect(0, 0, 1600, 900));
            manager.SetRoomStatusForTest(adaptiveTile.PaneId, status);
            await adaptivePlayer.PlayAsync(q1080);

            gpuLoad = highLoad;
            for (var i = 0; i < AdaptiveQualityPolicy.PressureCyclesBeforeCompact + AdaptiveQualityPolicy.PressureCyclesBeforeQualityDowngrade; i++)
            {
                manager.InspectDropsNow();
            }

            // 等待异步降档落到 720P。
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (adaptivePlayer.CurrentQuality?.Id != "720p" && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.Equal("720p", adaptivePlayer.CurrentQuality?.Id);

            await manager.ApplyQualityAsync(adaptiveTile, adaptivePlayer);
            Assert.Equal("720p", adaptivePlayer.CurrentQuality?.Id);
        });
    }

    [Fact]
    public async Task StateChanged_FromBackgroundThreads_ConcurrentlyWithEnsureAndStop_DoesNotThrow()
    {
        await ViewModelTestHarness.RunServicesAsync(TestClassName, async context =>
        {
            var factory = new FakePlayerFactory();
            using var manager = new WorkspacePlayerManager(context.Services, factory.Create);
            var tiles = Enumerable.Range(0, 8).Select(i => CreateTile($"pane-mt-{i}")).ToArray();
            var players = tiles.Select(tile => Assert.IsType<FakeWorkspacePlayer>(manager.EnsurePlayer(tile))).ToArray();

            var tasks = Enumerable.Range(0, 8).Select(index => Task.Run(() =>
            {
                var tile = tiles[index];
                var player = players[index];
                for (var round = 0; round < 50; round++)
                {
                    player.State = PlayerState.Playing;
                    player.RaiseStateChanged();
                    manager.Stop(tile.PaneId);
                    manager.EnsurePlayer(tile);
                }
            })).ToArray();

            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        });
    }

    private static RoomTileViewModel CreateTile(string paneId) => new(paneId, null);

    private sealed class FakePlayerFactory
    {
        private readonly List<FakeWorkspacePlayer> _created = [];

        public IReadOnlyList<FakeWorkspacePlayer> Created => _created;

        public int CreatedCount => _created.Count;

        public IWorkspacePlayer Create()
        {
            var player = new FakeWorkspacePlayer();
            _created.Add(player);
            return player;
        }
    }

    /// <summary>假播放器：View 返回普通控件（不启动 mpv），用内存对象模拟可迁移会话。</summary>
    private sealed class FakeWorkspacePlayer : IWorkspacePlayer
    {
        private readonly Avalonia.Controls.ContentControl _view = new();
        private int _disposeCount;
        private int _setMuteCount;

        public object? Session { get; private set; }

        public string? LastAdoptDetail { get; private set; }

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public int SetMuteCount => Volatile.Read(ref _setMuteCount);

        public Avalonia.Controls.Control? View => _view;

        public string? RoomTitle { get; set; }

        public bool IsMuted { get; private set; }

        public int Volume { get; private set; }

        public bool IsPaused { get; private set; }

        public bool IsCompact { get; private set; }

        public bool DanmakuMasterEnabled { get; set; } = true;

        public bool DanmakuStickersEnabled { get; set; } = true;

        public bool DanmakuEmoteImagesEnabled { get; set; } = true;

        // 模拟真实 MpvPlayerView 默认初始态为 Offline（而非 Loading）：
        // 并发起播在批量预置或进入 StartAsync 后必须被计入在启路数下限。
        public PlayerState State { get; set; } = PlayerState.Offline;

        public StreamQuality? CurrentQuality { get; set; }

#pragma warning disable CS0067 // 假播放器不主动触发事件；管理器订阅行为由 WirePlayer 覆盖。
        public event EventHandler? StateChanged;
        public event EventHandler? ReconnectRequested;
        public event EventHandler? RefreshRequested;
#pragma warning restore CS0067

        public void SetSession(object? session) => Session = session;

        public void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

        public List<string> AttemptedUrls { get; } = new();

        public Func<string, bool>? FailStreamUrlPredicate { get; set; }

        public Task PlayAsync(StreamQuality quality, CancellationToken ct = default)
        {
            AttemptedUrls.Add(quality.StreamUrl);
            if (FailStreamUrlPredicate?.Invoke(quality.StreamUrl) == true)
            {
                State = PlayerState.Failed;
                throw new InvalidOperationException("HTTP 403 Forbidden");
            }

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
            StateChanged?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public void SetMute(bool muted)
        {
            IsMuted = muted;
            Interlocked.Increment(ref _setMuteCount);
        }

        public void SetVolume(int volume) => Volume = volume;

        public void SetPaused(bool paused) => IsPaused = paused;

        public void SetCompactMode(bool enabled)
        {
            IsCompact = enabled;
        }

        public PlayerHealthMetrics GetHealthMetrics() => PlayerHealthMetrics.Empty;

        public void PushDanmaku(IReadOnlyList<DanmakuMessage> messages)
        {
        }

        public void ClearDanmaku()
        {
        }

        public void SetChromeVisible(bool visible)
        {
        }

        public void SetDanmakuEnabled(bool enabled)
        {
        }

        public void ShowLoading(string? detail = null) => State = PlayerState.Loading;

        public void ShowOffline(string? detail = null) => State = PlayerState.Offline;

        public void ShowFailed(string? detail = null) => State = PlayerState.Failed;

        public void Dispose() => Interlocked.Increment(ref _disposeCount);
    }

    private sealed class CountingStreamProvider : LiveMonitor.Core.Interfaces.IPlatformProvider
    {
        private readonly Func<int, RoomStatus> _factory;
        private int _queryCount;

        public CountingStreamProvider(PlatformType platform, Func<int, RoomStatus> factory)
        {
            Platform = platform;
            _factory = factory;
        }

        public PlatformType Platform { get; }

        public int QueryCount => Volatile.Read(ref _queryCount);

        public bool CanHandle(string roomUrl) => false;

        public string ExtractRoomId(string roomUrl) => roomUrl;

        public Task<RoomStatus> GetRoomStatusAsync(string roomId, string? cookie = null, CancellationToken ct = default)
        {
            var attempt = Interlocked.Increment(ref _queryCount);
            return Task.FromResult(_factory(attempt));
        }
    }
}
