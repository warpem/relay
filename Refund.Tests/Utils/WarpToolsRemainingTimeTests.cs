using Refund.Utils;
using Xunit;

namespace Refund.Tests.Utils;

public class WarpToolsRemainingTimeTests
{
    public static TheoryData<string, TimeSpan> ProgressLines => new()
    {
        // WarpTools item loops and BoxNet training: TimeSpan "mm:ss", "hh:mm:ss", "dd.hh:mm:ss".
        { "4/123, 00:31 remaining", new TimeSpan(0, 0, 31) },
        { "4/123, 2 failed, 59:59 remaining", new TimeSpan(0, 59, 59) },
        { "40/123, 01:45:30 remaining", new TimeSpan(1, 45, 30) },
        { "1/900, 01.02:15:45 remaining", new TimeSpan(1, 2, 15, 45) },
        { "1/9000, 12.00:00:07 remaining", new TimeSpan(12, 0, 0, 7) },
        { "200/5000, loss = 1.23E-02, lr = 1.00E-04, 05:30 remaining", new TimeSpan(0, 5, 30) },
        // Warp's ProgressTracker and Noise2Map: "h:mm:ss" and "N days h:mm:ss".
        { "4500/10000, 0:16:00 remaining, log(loss) = -1.2100, lr = 0.000079, 15000 MB free", new TimeSpan(0, 16, 0) },
        { "3/10, 9:05:01 remaining, TS_01_10.00Apx", new TimeSpan(9, 5, 1) },
        { "3/10, 1 days 2:03:04 remaining, TS_01_10.00Apx", new TimeSpan(1, 2, 3, 4) },
        { "10/100000, 2 days 0:00:00 remaining, log(loss) = -1.0000", new TimeSpan(2, 0, 0, 0) },
    };

    [Theory]
    [MemberData(nameof(ProgressLines))]
    public void ProgressLine_YieldsRemainingTime(string line, TimeSpan expected)
    {
        Assert.True(WarpTools.TryParseProgress(line, out _, out _, out _, out string remaining));
        Assert.Equal(expected, WarpTools.ParseRemainingTimeToCompletion(remaining));
    }

    [Fact]
    public void ProgressLine_KeepsCountsAlongsideRemainingTime()
    {
        Assert.True(WarpTools.TryParseProgress("7/30, 2 failed, 1 days 0:10:00 remaining, TS_07",
                                               out int processed, out int total, out int failed, out string remaining));

        Assert.Equal((7, 30, 2), (processed, total, failed));
        Assert.Equal("1 days 0:10:00", remaining);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("soon")]
    [InlineData("1:2:3:4")]
    [InlineData("99999999999:00")]
    public void UnrecognisedRemainingTime_IsNull(string text)
    {
        Assert.Null(WarpTools.ParseRemainingTimeToCompletion(text));
    }

    [Fact]
    public void ProgressLineWithoutRemainingTime_HasNoRemainingTime()
    {
        Assert.True(WarpTools.TryParseProgress("2/200", out _, out _, out _, out string remaining));
        Assert.Null(remaining);
        Assert.Null(WarpTools.ParseRemainingTimeToCompletion(remaining));
    }
}
