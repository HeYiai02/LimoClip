using Avalonia;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace LiveMonitor.Desktop.Views;

/// <summary>剪辑台窗口级快捷键动作。</summary>
public enum ClipStudioShortcutAction
{
    None = 0,
    PlayPause,
    SeekBackwardCoarse,
    SeekBackwardFine,
    SeekForwardCoarse,
    SeekForwardFine,
    SetIn,
    SetOut,
}

/// <summary>
/// 主窗口侧栏切换拦截与剪辑台快捷键解析纯逻辑，供 <see cref="MainWindow"/> 调用并支持脱离视觉树单测。
/// </summary>
public static class MainWindowShortcutLogic
{
    private const KeyModifiers DisallowedClipModifiers =
        KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta;

    /// <summary>录制中心与剪辑台全宽视图下不允许切换左侧直播间栏。</summary>
    public static bool CanToggleSidebar(bool isRecordingCenterVisible, bool isClipStudioVisible)
        => !isRecordingCenterVisible && !isClipStudioVisible;

    /// <summary>
    /// 解析剪辑台快捷键：存在 Ctrl / Alt / Meta 修饰键或焦点位于文本/下拉/滑块控件时放行，
    /// 避免截断系统/编辑组合键或干扰滑块拖动。
    /// </summary>
    public static ClipStudioShortcutAction ResolveClipStudioShortcut(
        Key key,
        KeyModifiers modifiers,
        bool isClipStudioVisible,
        bool isInteractiveInputFocused)
    {
        if (!isClipStudioVisible || isInteractiveInputFocused)
        {
            return ClipStudioShortcutAction.None;
        }

        if ((modifiers & DisallowedClipModifiers) != KeyModifiers.None)
        {
            return ClipStudioShortcutAction.None;
        }

        var fine = (modifiers & KeyModifiers.Shift) != 0;
        return key switch
        {
            Key.Space => ClipStudioShortcutAction.PlayPause,
            Key.Left => fine ? ClipStudioShortcutAction.SeekBackwardFine : ClipStudioShortcutAction.SeekBackwardCoarse,
            Key.Right => fine ? ClipStudioShortcutAction.SeekForwardFine : ClipStudioShortcutAction.SeekForwardCoarse,
            Key.I => ClipStudioShortcutAction.SetIn,
            Key.O => ClipStudioShortcutAction.SetOut,
            _ => ClipStudioShortcutAction.None,
        };
    }

    /// <summary>判断目标元素或其可视祖先是否属于需要让出剪辑台快捷键的输入控件（TextBox / ComboBox / Slider）。</summary>
    public static bool IsInteractiveInputElement(object? target)
    {
        for (var visual = target as Visual; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is Avalonia.Controls.TextBox
                or Avalonia.Controls.ComboBox
                or Avalonia.Controls.Slider)
            {
                return true;
            }
        }

        return target is Avalonia.Controls.TextBox
            or Avalonia.Controls.ComboBox
            or Avalonia.Controls.Slider;
    }
}
