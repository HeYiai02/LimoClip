using System;
using System.Threading;
using System.Threading.Tasks;

namespace LiveMonitor.Desktop.Player;

/// <summary>
/// 播放器加载代际：同一个视图同时只保留一个「等待结果」的加载。
/// 新一次加载会立即把上一次挂起的加载标记为已被取代并取消它：
/// 旧加载迟到的超时、取消与 mpv 事件不得再改写播放器状态，
/// 否则连续切台/切分片时，上一路 20 秒加载超时会把正在播放的新一路改写成失败态。
/// </summary>
internal sealed class PlayerLoadCycle
{
    private long _generation;
    private PlayerLoad? _pending;

    /// <summary>开始新一次加载；上一次未完成的加载会立刻以取消结束。</summary>
    public PlayerLoad Begin(string timeoutMessage)
    {
        var load = new PlayerLoad(this, Interlocked.Increment(ref _generation), timeoutMessage);
        Interlocked.Exchange(ref _pending, load)?.Cancel();
        return load;
    }

    /// <summary>当前等待结果的最新加载；没有则为 null。</summary>
    public PlayerLoad? Pending => Volatile.Read(ref _pending);

    /// <summary>取消当前挂起的加载（停止播放/销毁视图/移交上下文时用），不标记为失败。</summary>
    public void CancelPending() => Interlocked.Exchange(ref _pending, null)?.Cancel();

    /// <summary>判断某次加载是否还是视图的最新一次。旧加载的 catch 必须据此跳过状态更新。</summary>
    public bool IsCurrent(PlayerLoad load) => Volatile.Read(ref _generation) == load.Generation;

    /// <summary>加载完成后清空挂起句柄；只有当前句柄会被清空。</summary>
    internal void ClearIfPending(PlayerLoad load) => Interlocked.CompareExchange(ref _pending, null, load);
}

/// <summary>一次播放器加载的结果等待句柄。</summary>
internal sealed class PlayerLoad
{
    private readonly PlayerLoadCycle _owner;
    private readonly TaskCompletionSource<bool> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal PlayerLoad(PlayerLoadCycle owner, long generation, string timeoutMessage)
    {
        _owner = owner;
        Generation = generation;
        TimeoutMessage = timeoutMessage;
    }

    /// <summary>加载代际号；每次新加载自增。</summary>
    public long Generation { get; }

    /// <summary>超时提示文案，由视图在注册超时回调时使用。</summary>
    public string TimeoutMessage { get; }

    /// <summary>等待 mpv 完成加载的任务。</summary>
    public Task Task => _completion.Task;

    /// <summary>是否仍是视图的最新一次加载；被新加载取代后为 false。</summary>
    public bool IsCurrent => _owner.IsCurrent(this);

    /// <summary>标记加载成功；已被新加载取代时返回 false（不得改写新加载的状态）。</summary>
    public bool TryComplete()
    {
        if (!IsCurrent || !_completion.TrySetResult(true))
        {
            return false;
        }

        _owner.ClearIfPending(this);
        return true;
    }

    /// <summary>标记加载失败；已被新加载取代时返回 false（旧加载的失败必须被忽略）。</summary>
    public bool TryFail(Exception error)
    {
        if (!IsCurrent || !_completion.TrySetException(error))
        {
            return false;
        }

        _owner.ClearIfPending(this);
        return true;
    }

    /// <summary>取消本次加载的等待（被新加载取代、停止播放或销毁视图时调用）。</summary>
    public void Cancel() => _completion.TrySetCanceled();
}
