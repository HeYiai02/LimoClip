using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using LiveMonitor.Desktop.Services;
using Xunit;

namespace LiveMonitor.Desktop.Tests;

public sealed class SystemMetricsServiceTests
{
    [Fact]
    public async Task Start_WhenNvidiaSmiMissing_CircuitBreaksGpuProbeAfterSingleAttemptWhileMemoryContinues()
    {
        var gpuStartCount = 0;
        long currentMemory = 256L * 1024 * 1024;
        var memoryTick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ticks = 0;

        IAsyncEnumerable<GpuMetricsLogic.GpuSample?> ThrowingGpuStream(CancellationToken ct)
        {
            Interlocked.Increment(ref gpuStartCount);
            throw new Win32Exception("系统找不到指定的文件。");
        }

        using var service = new SystemMetricsService(
            gpuStreamFactory: ThrowingGpuStream,
            memoryProvider: () => Interlocked.Read(ref currentMemory),
            pollInterval: TimeSpan.FromMilliseconds(15),
            delay: async (span, ct) =>
            {
                await Task.Delay(span, ct);
                if (Interlocked.Increment(ref ticks) >= 3)
                {
                    Interlocked.Exchange(ref currentMemory, 512L * 1024 * 1024);
                }

                if (ticks >= 5)
                {
                    memoryTick.TrySetResult();
                }
            },
            dispatch: static action => action());

        service.Start();
        await memoryTick.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref gpuStartCount));
        Assert.Null(service.GpuUtilization);
        Assert.Equal("GPU --", service.GpuUtilizationText);
        Assert.Equal(512L * 1024 * 1024, service.MemoryBytes);
        Assert.Equal("512 MB", service.MemoryText);
    }

    [Fact]
    public async Task Start_StreamsMultipleSamplesFromSinglePersistentGpuProcess()
    {
        var gpuStartCount = 0;
        var channel = Channel.CreateUnbounded<GpuMetricsLogic.GpuSample?>();
        var secondSampleApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<GpuMetricsLogic.GpuSample?> StreamSamples([EnumeratorCancellation] CancellationToken ct)
        {
            Interlocked.Increment(ref gpuStartCount);
            await foreach (var item in channel.Reader.ReadAllAsync(ct))
            {
                yield return item;
            }
        }

        using var service = new SystemMetricsService(
            gpuStreamFactory: StreamSamples,
            memoryProvider: static () => 300L * 1024 * 1024,
            pollInterval: TimeSpan.FromSeconds(10),
            dispatch: action =>
            {
                action();
            });

        service.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SystemMetricsService.GpuUtilization) && service.GpuUtilization == 48d)
            {
                secondSampleApplied.TrySetResult();
            }
        };

        service.Start();
        await channel.Writer.WriteAsync(new GpuMetricsLogic.GpuSample(15, 3, 0, 2048));
        await channel.Writer.WriteAsync(new GpuMetricsLogic.GpuSample(48, 14, 6, 3072));

        await secondSampleApplied.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref gpuStartCount));
        Assert.Equal(48d, service.GpuUtilization);
        Assert.Equal(14d, service.GpuDecoder);
        Assert.Equal(6d, service.GpuEncoder);
        Assert.Equal(3072d, service.GpuMemoryMb);
    }

    [Fact]
    public async Task Start_WhenHealthyStreamDropsOnceThenFailsEmpty_RetriesOnceAndCircuitBreaks()
    {
        var gpuStartCount = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<GpuMetricsLogic.GpuSample?> FlakyStream([EnumeratorCancellation] CancellationToken ct)
        {
            var attempt = Interlocked.Increment(ref gpuStartCount);
            await Task.Yield();
            if (attempt == 1)
            {
                // 第一轮曾正常产出过采样，随后异常结束（例如显卡驱动重置），应允许重连一次。
                yield return new GpuMetricsLogic.GpuSample(22, 5, 0, 1500);
                yield break;
            }

            // 第二轮连 1 条有效采样都未产出就退出：应直接熔断并清空残留数值，不再无限重启。
            done.TrySetResult();
            yield break;
        }

        using var service = new SystemMetricsService(
            gpuStreamFactory: FlakyStream,
            memoryProvider: static () => 128L * 1024 * 1024,
            pollInterval: TimeSpan.FromMilliseconds(10),
            delay: static (_, ct) => Task.Delay(10, ct),
            dispatch: static action => action());

        service.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(60);

        Assert.Equal(2, Volatile.Read(ref gpuStartCount));
        Assert.Null(service.GpuUtilization);
    }
}
