using LiveMonitor.Desktop.ViewModels;
using Xunit;

namespace LiveMonitor.Desktop.Tests.ViewModels;

public sealed class FocusResumePolicyTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(120)]
    public void Decide_UserPausedBeforeFocus_AlwaysKeepsPaused(int focusSeconds)
    {
        var action = FocusResumePolicy.Decide(
            wasPausedBeforeFocus: true,
            focusDuration: TimeSpan.FromSeconds(focusSeconds),
            hasCurrentQuality: true);

        Assert.Equal(FocusResumeAction.KeepPaused, action);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(4.9)]
    public void Decide_ShortFocusStay_ResumesOnly(double focusSeconds)
    {
        var action = FocusResumePolicy.Decide(
            wasPausedBeforeFocus: false,
            focusDuration: TimeSpan.FromSeconds(focusSeconds),
            hasCurrentQuality: true);

        Assert.Equal(FocusResumeAction.ResumeOnly, action);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(20)]
    [InlineData(59.9)]
    public void Decide_MediumFocusStayWithQuality_ReloadsCurrentQuality(double focusSeconds)
    {
        var action = FocusResumePolicy.Decide(
            wasPausedBeforeFocus: false,
            focusDuration: TimeSpan.FromSeconds(focusSeconds),
            hasCurrentQuality: true);

        Assert.Equal(FocusResumeAction.ReloadCurrentQuality, action);
    }

    [Fact]
    public void Decide_MediumFocusStayWithoutCurrentQuality_FallsBackToFullRefresh()
    {
        var action = FocusResumePolicy.Decide(
            wasPausedBeforeFocus: false,
            focusDuration: TimeSpan.FromSeconds(15),
            hasCurrentQuality: false);

        Assert.Equal(FocusResumeAction.FullRefresh, action);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(180)]
    public void Decide_LongFocusStay_FullRefreshes(double focusSeconds)
    {
        var action = FocusResumePolicy.Decide(
            wasPausedBeforeFocus: false,
            focusDuration: TimeSpan.FromSeconds(focusSeconds),
            hasCurrentQuality: true);

        Assert.Equal(FocusResumeAction.FullRefresh, action);
    }
}
