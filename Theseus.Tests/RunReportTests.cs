using Theseus.Services.Run;


namespace Theseus.Tests;

public class RunReportTests
{
    private static RunEnd End(bool cleared, bool byPlugin = false, string reason = "Duty complete.", TimeSpan? took = null) =>
        new(1036, cleared, reason, took, byPlugin);

    [Fact]
    public void AClearThePlayerStarted_IsReported_WithItsTime() =>
        Assert.Equal("cleared Sastasha in 14m 05s",
            RunReport.Text(End(cleared: true, took: TimeSpan.FromSeconds(845)), "Sastasha"));

    [Fact]
    public void AClearAnotherPluginAskedFor_IsLeftToThatPlugin() =>
        Assert.Null(RunReport.Text(End(cleared: true, byPlugin: true, took: TimeSpan.FromMinutes(14)), "Sastasha"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFault_IsAlwaysReported(bool byPlugin) =>
        Assert.Equal("run stopped in Sastasha: Step 12 failed: no path to the door",
            RunReport.Text(End(cleared: false, byPlugin, "Step 12 failed: no path to the door."), "Sastasha"));

    [Fact]
    public void AnUnknownDuty_IsNamedByItsTerritory() =>
        Assert.Equal("cleared territory 1036", RunReport.Text(End(cleared: true), ""));

    [Theory]
    [InlineData(40, "40s")]
    [InlineData(125, "2m 05s")]
    [InlineData(3725, "1h 02m")]
    public void Durations_ReadShort(int seconds, string expected) =>
        Assert.Equal(expected, RunReport.Duration(TimeSpan.FromSeconds(seconds)));
}
