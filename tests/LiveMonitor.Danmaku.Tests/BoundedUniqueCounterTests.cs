using LiveMonitor.Core.Enums;
using LiveMonitor.Core.Models;
using Xunit;

namespace LiveMonitor.Danmaku.Tests;

public sealed class BoundedUniqueCounterTests
{
    [Fact]
    public void TryAdd_DeduplicatesWithinWindowAndEvictsOldestWhilePreservingMonotonicTotal()
    {
        var counter = new BoundedUniqueCounter<string>(capacity: 3, StringComparer.Ordinal);

        Assert.True(counter.TryAdd("u1", out var c1));
        Assert.Equal(1, c1);
        Assert.True(counter.TryAdd("u2", out var c2));
        Assert.Equal(2, c2);
        Assert.False(counter.TryAdd("u2", out var c2Dup));
        Assert.Equal(2, c2Dup);
        Assert.True(counter.TryAdd("u3", out var c3));
        Assert.Equal(3, c3);
        Assert.Equal(3, counter.TrackedCount);

        // 第 4 个新用户触发 FIFO 驱逐 u1，驻留集合保持 3，累计总数单调增至 4。
        Assert.True(counter.TryAdd("u4", out var c4));
        Assert.Equal(4, c4);
        Assert.Equal(4, counter.Count);
        Assert.Equal(3, counter.TrackedCount);

        // 仍在窗口内的 u3 / u4 继续去重。
        Assert.False(counter.TryAdd("u3", out var c3Dup));
        Assert.Equal(4, c3Dup);
        Assert.Equal(3, counter.TrackedCount);
    }

    [Fact]
    public async Task DanmakuManager_InitializeAsync_PrunesUnboundHighlightsOlderThan30Days()
    {
        await using var harness = new DanmakuManagerHarness();
        var now = harness.Clock.Now;
        await harness.Highlights.AddAsync(new HighlightEvent(
            PlatformType.Bilibili, "1001", now.AddDays(-35), 8.0, 1.0, "stale-unbound"));
        await harness.Highlights.AddAsync(new HighlightEvent(
            PlatformType.Bilibili, "1001", now.AddDays(-45), 9.0, 1.0, "bound")
        {
            RecordingSessionId = Guid.NewGuid(),
            RecordingOffsetMs = 1000
        });

        await harness.InitializeAsync();

        Assert.Equal(now.AddDays(-30), harness.Highlights.LastPrunedCutoff);
        var remaining = await harness.Highlights.GetRecentAsync();
        Assert.Equal("bound", Assert.Single(remaining).TriggerReason);
    }
}
