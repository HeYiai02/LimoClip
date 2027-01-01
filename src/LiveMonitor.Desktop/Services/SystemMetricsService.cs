using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using LiveMonitor.Media.Recording;

namespace LiveMonitor.Desktop.Services;

/// <summary>
/// 状态栏指标：进程工作集内存 + NVIDIA GPU 利用率/解码/编码。
/// 通过单个驻留的 <c>nvidia-smi --loop-ms=2000</c> 子进程流式读取（受 Job Object 托管）；
/// 非 N 卡或 <c>nvidia-smi</c> 不可用时首次探测后自动熔断停止重试，指标显示为 --，不重复派生子进程。
/// </summary>
public sealed class SystemMetricsService : ObservableObject, IDisposable
{
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan GpuRestartBackoff = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _cts = new();
    private readonly ProcessJobGuard? _jobGuard;
    private readonly Func<CancellationToken, IAsyncEnumerable<GpuMetricsLogic.GpuSample?>> _gpuStreamFactory;
    private readonly Func<long> _memoryProvider;
    private readonly TimeSpan _pollInterval;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Action<Action> _dispatch;

    private long _memoryBytes;
    private double? _gpuUtilization;
    private double? _gpuDecoder;
    private double? _gpuEncoder;
    private double? _gpuMemoryMb;
    private int _started;
    private int _disposed;

    public SystemMetricsService()
    {
        _jobGuard = new ProcessJobGuard();
        _gpuStreamFactory = StreamNvidiaSmiSamplesAsync;
        _memoryProvider = static () => Process.GetCurrentProcess().WorkingSet64;
        _pollInterval = DefaultPollInterval;
        _delay = static (span, ct) => Task.Delay(span, ct);
        _dispatch = DefaultDispatch;
    }

    internal SystemMetricsService(
        Func<CancellationToken, IAsyncEnumerable<GpuMetricsLogic.GpuSample?>>? gpuStreamFactory,
        Func<long>? memoryProvider = null,
        TimeSpan? pollInterval = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Action<Action>? dispatch = null)
    {
        _gpuStreamFactory = gpuStreamFactory ?? StreamNvidiaSmiSamplesAsync;
        if (gpuStreamFactory is null)
        {
            _jobGuard = new ProcessJobGuard();
        }

        _memoryProvider = memoryProvider ?? (static () => Process.GetCurrentProcess().WorkingSet64);
        _pollInterval = pollInterval is { } interval && interval > TimeSpan.Zero ? interval : DefaultPollInterval;
        _delay = delay ?? (static (span, ct) => Task.Delay(span, ct));
        _dispatch = dispatch ?? DefaultDispatch;
    }

    public long MemoryBytes
    {
        get => _memoryBytes;
        private set
        {
            if (SetProperty(ref _memoryBytes, value))
            {
                OnPropertyChanged(nameof(MemoryText));
            }
        }
    }

    public double? GpuUtilization
    {
        get => _gpuUtilization;
        private set
        {
            if (SetProperty(ref _gpuUtilization, value))
            {
                OnPropertyChanged(nameof(GpuUtilizationText));
                OnPropertyChanged(nameof(GpuBarValue));
            }
        }
    }

    public double? GpuDecoder
    {
        get => _gpuDecoder;
        private set
        {
            if (SetProperty(ref _gpuDecoder, value))
            {
                OnPropertyChanged(nameof(GpuDecoderText));
            }
        }
    }

    public double? GpuEncoder
    {
        get => _gpuEncoder;
        private set
        {
            if (SetProperty(ref _gpuEncoder, value))
            {
                OnPropertyChanged(nameof(GpuEncoderText));
            }
        }
    }

    public double? GpuMemoryMb
    {
        get => _gpuMemoryMb;
        private set
        {
            if (SetProperty(ref _gpuMemoryMb, value))
            {
                OnPropertyChanged(nameof(GpuMemoryText));
            }
        }
    }

    public string MemoryText => GpuMetricsLogic.MemoryText(MemoryBytes);

    public string GpuUtilizationText => GpuMetricsLogic.UtilizationText(GpuUtilization);

    public string GpuDecoderText => GpuMetricsLogic.DecoderText(GpuDecoder);

    public string GpuEncoderText => GpuMetricsLogic.EncoderText(GpuEncoder);

    public string GpuMemoryText => GpuMetricsLogic.GpuMemoryText(GpuMemoryMb);

    public double GpuBarValue => GpuMetricsLogic.BarValue(GpuUtilization);

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0 || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _ = Task.Run(() => MemoryLoopAsync(_cts.Token));
        _ = Task.Run(() => GpuLoopAsync(_cts.Token));
    }

    private async Task MemoryLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var memory = _memoryProvider();
                _dispatch(() =>
                {
                    if (Volatile.Read(ref _disposed) == 0)
                    {
                        MemoryBytes = memory;
                    }
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // 指标面板不能影响播放。
            }

            try
            {
                await _delay(_pollInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task GpuLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var hadValidSampleInRun = false;
            try
            {
                await foreach (var sample in _gpuStreamFactory(ct).WithCancellation(ct).ConfigureAwait(false))
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    if (sample is not null)
                    {
                        hadValidSampleInRun = true;
                        ApplyGpuSample(sample);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // nvidia-smi 不存在或驱动异常时在下方统一熔断。
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            ApplyGpuSample(null);

            // 若整轮流连 1 条有效采样都未产出（无 N 卡、无 nvidia-smi、或重置后重启仍失败），立即熔断停止探测。
            if (!hadValidSampleInRun)
            {
                return;
            }

            try
            {
                await _delay(GpuRestartBackoff, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void ApplyGpuSample(GpuMetricsLogic.GpuSample? gpu)
    {
        _dispatch(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (gpu is { } value)
            {
                GpuUtilization = value.Utilization;
                GpuDecoder = value.Decoder;
                GpuEncoder = value.Encoder;
                GpuMemoryMb = value.MemoryMb;
            }
            else
            {
                GpuUtilization = null;
                GpuDecoder = null;
                GpuEncoder = null;
                GpuMemoryMb = null;
            }
        });
    }

    private async IAsyncEnumerable<GpuMetricsLogic.GpuSample?> StreamNvidiaSmiSamplesAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        var loopMs = Math.Max(500, (int)Math.Round(_pollInterval.TotalMilliseconds));
        var startInfo = new ProcessStartInfo
        {
            FileName = "nvidia-smi",
            Arguments = $"--query-gpu=utilization.gpu,utilization.decoder,utilization.encoder,memory.used --format=csv,noheader,nounits --loop-ms={loopMs}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            yield break;
        }

        _jobGuard?.TryAssign(process);
        using var registration = ct.Register(
            static state =>
            {
                try
                {
                    var target = (Process)state!;
                    if (!target.HasExited)
                    {
                        target.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                }
            },
            process);

        // 异步丢弃 stderr，防止驱动告警填满管道缓冲导致 stdout 阻塞。
        _ = process.StandardError.ReadToEndAsync();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                var sample = GpuMetricsLogic.ParseSample(line);
                if (sample is not null)
                {
                    yield return sample;
                }
            }
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        }
    }

    private static void DefaultDispatch(Action action)
    {
        if (Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        Dispatcher.UIThread.Post(action);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch
        {
        }

        try
        {
            _jobGuard?.Dispose();
        }
        catch
        {
        }

        _cts.Dispose();
    }
}
