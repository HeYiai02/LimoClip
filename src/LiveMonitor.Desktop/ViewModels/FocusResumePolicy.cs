namespace LiveMonitor.Desktop.ViewModels;

/// <summary>退出焦点全屏时，对后台窗格采取的恢复动作。</summary>
public enum FocusResumeAction
{
    /// <summary>进入焦点前由用户手动暂停，退出后继续保持暂停。</summary>
    KeepPaused = 0,

    /// <summary>短时焦点：直接解除暂停恢复播放。</summary>
    ResumeOnly,

    /// <summary>中等时长焦点：沿用当前清晰度直接重拉最新实时流，跳过平台接口解析。</summary>
    ReloadCurrentQuality,

    /// <summary>长时间焦点：流签名 URL 可能已过期，重新解析房间状态并起播。</summary>
    FullRefresh,
}

/// <summary>
/// 退出焦点全屏时的后台窗格分级恢复策略：
/// 焦点期间后台窗格暂停以释放 GPU 解码与带宽；退出时按停留时长分级追回实时画面，
/// 避免解除暂停后继续播完旧缓存导致画面停在进入焦点时的历史时刻。
/// </summary>
public static class FocusResumePolicy
{
    /// <summary>达到该停留时长后，恢复时改用当前清晰度重拉最新实时流。</summary>
    public static readonly TimeSpan ReloadThreshold = TimeSpan.FromSeconds(5);

    /// <summary>达到该停留时长后，签名流地址可能已过期，改为完整刷新重解析。</summary>
    public static readonly TimeSpan FullRefreshThreshold = TimeSpan.FromSeconds(60);

    public static FocusResumeAction Decide(
        bool wasPausedBeforeFocus,
        TimeSpan focusDuration,
        bool hasCurrentQuality)
    {
        if (wasPausedBeforeFocus)
        {
            return FocusResumeAction.KeepPaused;
        }

        if (focusDuration < ReloadThreshold)
        {
            return FocusResumeAction.ResumeOnly;
        }

        if (focusDuration >= FullRefreshThreshold || !hasCurrentQuality)
        {
            return FocusResumeAction.FullRefresh;
        }

        return FocusResumeAction.ReloadCurrentQuality;
    }
}
