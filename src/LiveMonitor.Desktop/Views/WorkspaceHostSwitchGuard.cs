namespace LiveMonitor.Desktop.Views;

/// <summary>
/// 主窗口工作区宿主（Dock 平铺 ↔ 自由画布）切换防重入与编排守卫。
/// 抽离为纯状态机类以便在无 Avalonia Headless 环境下进行确定性单测。
/// </summary>
internal sealed class WorkspaceHostSwitchGuard
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _switching;

    /// <summary>当前是否正在切换工作区宿主。</summary>
    public bool IsSwitching => Volatile.Read(ref _switching) != 0 || _gate.CurrentCount == 0;

    /// <summary>
    /// 以非重入方式执行宿主切换：若已有切换在进行中则直接忽略并返回 false。
    /// </summary>
    public async Task<bool> TryRunExclusiveAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (!_gate.Wait(0))
        {
            return false;
        }

        Volatile.Write(ref _switching, 1);
        try
        {
            await action();
            return true;
        }
        finally
        {
            Volatile.Write(ref _switching, 0);
            _gate.Release();
        }
    }

    /// <summary>
    /// 供 ViewModel 宿主回调（进入/退出自由画布宿主）串行化执行：
    /// 若已有切换进行中则先等待其结束，再独占运行本次回调。
    /// </summary>
    public async Task RunSerializedAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);

        await _gate.WaitAsync();
        Volatile.Write(ref _switching, 1);
        try
        {
            await action();
        }
        finally
        {
            Volatile.Write(ref _switching, 0);
            _gate.Release();
        }
    }

    /// <summary>
    /// 编排「画中画预设」：若尚未处于自由布局，先完整等待切入自由布局再应用预设；
    /// 切换进行中忽略重复触发。
    /// </summary>
    public async Task<bool> EnsureFreeformAndApplyPresetAsync(
        Func<bool> isFreeformMode,
        Func<Task> enterFreeformAsync,
        Action applyPreset)
    {
        ArgumentNullException.ThrowIfNull(isFreeformMode);
        ArgumentNullException.ThrowIfNull(enterFreeformAsync);
        ArgumentNullException.ThrowIfNull(applyPreset);

        if (IsSwitching)
        {
            return false;
        }

        if (!isFreeformMode())
        {
            await enterFreeformAsync();
            if (IsSwitching || !isFreeformMode())
            {
                return false;
            }
        }

        applyPreset();
        return true;
    }
}
