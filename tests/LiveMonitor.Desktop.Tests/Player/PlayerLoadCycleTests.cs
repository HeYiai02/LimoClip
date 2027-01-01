using System;
using System.Threading.Tasks;
using LiveMonitor.Desktop.Player;
using Xunit;

namespace LiveMonitor.Desktop.Tests.Player;

/// <summary>
/// PR1-1.7：播放器加载代际。新一次加载取代上一次后，旧加载迟到的超时、取消与 mpv 回调
/// 都不得再改写新一次加载的状态——旧实现里第一次加载 20 秒超时会把正在播放的第二次加载改写成失败态。
/// </summary>
public sealed class PlayerLoadCycleTests
{
    [Fact]
    public async Task Begin_WhenAnotherLoadPending_SupersedesAndCancelsIt()
    {
        var cycle = new PlayerLoadCycle();

        var first = cycle.Begin("第一次加载超时");
        var second = cycle.Begin("第二次加载超时");

        Assert.False(first.IsCurrent);
        Assert.True(second.IsCurrent);
        Assert.Same(second, cycle.Pending);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.Task);
    }

    [Fact]
    public async Task StaleLoad_Timeout_DoesNotFailNewestLoad()
    {
        var cycle = new PlayerLoadCycle();
        var first = cycle.Begin("第一次加载超时");
        var second = cycle.Begin("第二次加载超时");

        // 旧加载的 20 秒超时迟到了：必须被忽略，不得把新加载改成失败。
        Assert.False(first.TryFail(new TimeoutException("第一次加载超时")));

        Assert.False(second.Task.IsCompleted);
        Assert.True(second.TryComplete());
        await second.Task.ConfigureAwait(true);
        Assert.True(second.Task.IsCompletedSuccessfully);
        Assert.Null(cycle.Pending);
    }

    [Fact]
    public void StaleLoad_MpvCompletion_IsIgnored()
    {
        var cycle = new PlayerLoadCycle();
        var first = cycle.Begin("第一次加载超时");
        var second = cycle.Begin("第二次加载超时");

        // 旧加载迟到的 FileLoaded 回调不得提前完成新加载。
        Assert.False(first.TryComplete());
        Assert.False(second.Task.IsCompleted);
        Assert.True(second.IsCurrent);
    }

    [Fact]
    public async Task CancelPending_CancelsLatestLoadAndClearsIt()
    {
        var cycle = new PlayerLoadCycle();
        var load = cycle.Begin("加载超时");

        cycle.CancelPending();

        Assert.Null(cycle.Pending);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load.Task);
        Assert.False(load.TryComplete());
    }

    [Fact]
    public async Task Timeout_OnCurrentLoad_FaultsWithTimeoutException()
    {
        var cycle = new PlayerLoadCycle();
        var load = cycle.Begin("起播超时");

        Assert.True(load.TryFail(new TimeoutException(load.TimeoutMessage)));

        var error = await Assert.ThrowsAsync<TimeoutException>(() => load.Task);
        Assert.Equal("起播超时", error.Message);
        Assert.Null(cycle.Pending);
    }

    [Fact]
    public async Task SupersededLoad_CompletesAsCanceledWithinOneSecond()
    {
        var cycle = new PlayerLoadCycle();
        var first = cycle.Begin("第一次加载超时");
        var second = cycle.Begin("第二次加载超时");

        // 旧实现里被取代的加载不会结束等待：它要挂满 20 秒超时，再经 catch 把播放器写成失败。
        // 新行为必须立刻以取消结束，让旧请求的 catch 走"忽略状态更新"分支。
        var completed = await Task.WhenAny(first.Task, Task.Delay(TimeSpan.FromSeconds(1)))
            .ConfigureAwait(true);

        Assert.Same(first.Task, completed);
        Assert.True(first.Task.IsCanceled);
        Assert.True(second.IsCurrent);
    }

    [Fact]
    public async Task Begin_AfterPreviousCanceled_BecomesCurrent()
    {
        var cycle = new PlayerLoadCycle();
        var first = cycle.Begin("第一次加载超时");
        first.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.Task);

        var second = cycle.Begin("第二次加载超时");

        Assert.True(second.IsCurrent);
        Assert.Same(second, cycle.Pending);
    }

    [Fact]
    public void CancelPending_AdvancesGenerationSoOldLoadIsNoLongerCurrent()
    {
        var cycle = new PlayerLoadCycle();
        var load = cycle.Begin("加载超时");

        cycle.CancelPending();

        Assert.False(load.IsCurrent, "停止播放或摘除上下文调用 CancelPending 后，旧加载的 catch 分支不得再被视为当前代际。");
    }

    [Fact]
    public void PendingDispatched_BeforeMarkDispatched_DoesNotExposeUndispatchedLoadToStaleEvents()
    {
        var cycle = new PlayerLoadCycle();
        var load = cycle.Begin("起播超时");

        Assert.Null(cycle.PendingDispatched);

        load.MarkDispatched();
        Assert.Same(load, cycle.PendingDispatched);
    }
}
