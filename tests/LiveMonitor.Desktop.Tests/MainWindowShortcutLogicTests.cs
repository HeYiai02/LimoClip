using Avalonia.Input;
using LiveMonitor.Desktop.Views;
using Xunit;

namespace LiveMonitor.Desktop.Tests;

public sealed class MainWindowShortcutLogicTests
{
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public void CanToggleSidebar_BlocksRecordingCenterAndClipStudio(
        bool isRecordingCenterVisible,
        bool isClipStudioVisible,
        bool expected)
    {
        Assert.Equal(expected, MainWindowShortcutLogic.CanToggleSidebar(isRecordingCenterVisible, isClipStudioVisible));
    }

    [Theory]
    [InlineData(Key.Space, KeyModifiers.None, ClipStudioShortcutAction.PlayPause)]
    [InlineData(Key.Left, KeyModifiers.None, ClipStudioShortcutAction.SeekBackwardCoarse)]
    [InlineData(Key.Left, KeyModifiers.Shift, ClipStudioShortcutAction.SeekBackwardFine)]
    [InlineData(Key.Right, KeyModifiers.None, ClipStudioShortcutAction.SeekForwardCoarse)]
    [InlineData(Key.Right, KeyModifiers.Shift, ClipStudioShortcutAction.SeekForwardFine)]
    [InlineData(Key.I, KeyModifiers.None, ClipStudioShortcutAction.SetIn)]
    [InlineData(Key.O, KeyModifiers.None, ClipStudioShortcutAction.SetOut)]
    public void ResolveClipStudioShortcut_MapsBareAndShiftKeys(
        Key key,
        KeyModifiers modifiers,
        ClipStudioShortcutAction expected)
    {
        var action = MainWindowShortcutLogic.ResolveClipStudioShortcut(
            key,
            modifiers,
            isClipStudioVisible: true,
            isInteractiveInputFocused: false);

        Assert.Equal(expected, action);
    }

    [Theory]
    [InlineData(Key.I, KeyModifiers.Control)]
    [InlineData(Key.O, KeyModifiers.Control)]
    [InlineData(Key.Space, KeyModifiers.Control)]
    [InlineData(Key.Left, KeyModifiers.Alt)]
    [InlineData(Key.Right, KeyModifiers.Meta)]
    [InlineData(Key.Right, KeyModifiers.Control | KeyModifiers.Shift)]
    public void ResolveClipStudioShortcut_IgnoresSystemModifierCombos(Key key, KeyModifiers modifiers)
    {
        var action = MainWindowShortcutLogic.ResolveClipStudioShortcut(
            key,
            modifiers,
            isClipStudioVisible: true,
            isInteractiveInputFocused: false);

        Assert.Equal(ClipStudioShortcutAction.None, action);
    }

    [Fact]
    public void ResolveClipStudioShortcut_WhenClipStudioHiddenOrInputFocused_ReturnsNone()
    {
        Assert.Equal(
            ClipStudioShortcutAction.None,
            MainWindowShortcutLogic.ResolveClipStudioShortcut(Key.Space, KeyModifiers.None, false, false));
        Assert.Equal(
            ClipStudioShortcutAction.None,
            MainWindowShortcutLogic.ResolveClipStudioShortcut(Key.Space, KeyModifiers.None, true, true));
    }
}
