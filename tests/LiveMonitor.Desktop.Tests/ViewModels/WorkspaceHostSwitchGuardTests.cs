using LiveMonitor.Desktop.Views;
using Xunit;

namespace LiveMonitor.Desktop.Tests.ViewModels;

/// <summary>
/// PR2 2.12：工作区宿主（Dock ↔ 自由画布）切换防重入、画中画等待切换完成与异常复位单测。
/// </summary>
public sealed class WorkspaceHostSwitchGuardTests
{
    [Fact]
    public async Task TryRunExclusiveAsync_WhileSwitchingInFlight_IgnoresReentry()
    {
        var guard = new WorkspaceHostSwitchGuard();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        var firstTask = guard.TryRunExclusiveAsync(async () =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult(true);
            await release.Task;
        });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(guard.IsSwitching);

        var secondRan = await guard.TryRunExclusiveAsync(() =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        });

        Assert.False(secondRan);
        Assert.Equal(1, Volatile.Read(ref calls));

        release.TrySetResult(true);
        Assert.True(await firstTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(guard.IsSwitching);

        var thirdRan = await guard.TryRunExclusiveAsync(() =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        });
        Assert.True(thirdRan);
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task TryRunExclusiveAsync_WhenActionThrows_ResetsSwitchingFlagForNextCall()
    {
        var guard = new WorkspaceHostSwitchGuard();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            guard.TryRunExclusiveAsync(() => throw new InvalidOperationException("切换失败")));

        Assert.False(guard.IsSwitching);

        var ranAfterFailure = await guard.TryRunExclusiveAsync(() => Task.CompletedTask);
        Assert.True(ranAfterFailure);
        Assert.False(guard.IsSwitching);
    }

    [Fact]
    public async Task EnsureFreeformAndApplyPresetAsync_WhenNotFreeform_WaitsForEnterCompletionBeforeApplyingPreset()
    {
        var guard = new WorkspaceHostSwitchGuard();
        var isFreeform = false;
        var presetApplied = false;
        var enterStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseEnter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task EnterFreeformAsync() => guard.TryRunExclusiveAsync(async () =>
        {
            enterStarted.TrySetResult(true);
            await releaseEnter.Task;
            isFreeform = true;
        });

        var pipTask = guard.EnsureFreeformAndApplyPresetAsync(
            () => isFreeform,
            EnterFreeformAsync,
            () => presetApplied = true);

        await enterStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(guard.IsSwitching);
        Assert.False(presetApplied, "自由画布尚未切换完成时不应提前应用画中画预设。");

        // 切换期间重复触发画中画应被忽略。
        var duplicateRan = await guard.EnsureFreeformAndApplyPresetAsync(
            () => isFreeform,
            EnterFreeformAsync,
            () => presetApplied = true);
        Assert.False(duplicateRan);
        Assert.False(presetApplied);

        releaseEnter.TrySetResult(true);
        Assert.True(await pipTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(isFreeform);
        Assert.True(presetApplied);
        Assert.False(guard.IsSwitching);
    }

    [Fact]
    public async Task EnsureFreeformAndApplyPresetAsync_WhenEnterDoesNotEnableFreeform_DoesNotApplyPreset()
    {
        var guard = new WorkspaceHostSwitchGuard();
        var presetApplied = false;

        var applied = await guard.EnsureFreeformAndApplyPresetAsync(
            () => false,
            () => guard.TryRunExclusiveAsync(() => Task.CompletedTask),
            () => presetApplied = true);

        Assert.False(applied);
        Assert.False(presetApplied);
    }

    [Fact]
    public async Task EnsureFreeformAndApplyPresetAsync_WhenAlreadyFreeform_AppliesPresetImmediately()
    {
        var guard = new WorkspaceHostSwitchGuard();
        var enterCalls = 0;
        var presetApplied = false;

        var applied = await guard.EnsureFreeformAndApplyPresetAsync(
            () => true,
            () =>
            {
                enterCalls++;
                return Task.CompletedTask;
            },
            () => presetApplied = true);

        Assert.True(applied);
        Assert.Equal(0, enterCalls);
        Assert.True(presetApplied);
    }

    [Fact]
    public async Task RunSerializedAsync_WhileExclusiveSwitchInFlight_WaitsUntilPreviousFinishesThenRuns()
    {
        var guard = new WorkspaceHostSwitchGuard();
        var firstEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();

        var firstTask = guard.TryRunExclusiveAsync(async () =>
        {
            events.Add("first-start");
            firstEntered.TrySetResult(true);
            await releaseFirst.Task;
            events.Add("first-end");
        });

        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var secondTask = guard.RunSerializedAsync(async () =>
        {
            events.Add("second-start");
            secondStarted.TrySetResult(true);
            await releaseSecond.Task;
            events.Add("second-end");
        });

        // 第一次切换尚未结束，串行回调不应提前开始。
        await Task.Delay(30);
        Assert.False(secondStarted.Task.IsCompleted);

        releaseFirst.TrySetResult(true);
        await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(guard.IsSwitching);

        // 串行回调进行中，用户按钮重入仍被拦截。
        Assert.False(await guard.TryRunExclusiveAsync(() =>
        {
            events.Add("reentry");
            return Task.CompletedTask;
        }));

        releaseSecond.TrySetResult(true);
        await secondTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(guard.IsSwitching);
        Assert.Equal(["first-start", "first-end", "second-start", "second-end"], events);
    }
}
