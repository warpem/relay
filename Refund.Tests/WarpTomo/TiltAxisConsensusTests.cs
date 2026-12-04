using Refund.Services.WarpTomo;
using Warp;

namespace Refund.Tests.WarpTomo;

public class TiltAxisConsensusTests : IDisposable
{
    private readonly SyntheticTiltSeries _fixture = new();

    public void Dispose() => _fixture.Dispose();

    static TiltAxisConsensus Estimate(TiltSeries[] members) => TiltAxisConsensus.Estimate(members.Select(TiltAxisConsensus.MemberAxis).ToArray());

    /// <summary>A member whose tilts' axes scatter around <paramref name="axis"/> with a mean of exactly that.</summary>
    private TiltSeries Member(float axis)
    {
        var series = _fixture.Series(SyntheticTiltSeries.Angles(-60, 60, 10));
        series.TiltAxisAngles = series.Angles.Select((_, t) => axis + (t % 2 == 0 ? 0.4f : -0.4f) * (t == series.NTilts - 1 ? 0 : 1)).ToArray();
        return series;
    }

    [Fact]
    public void AnOppositeMemberDisagreesWithoutPullingTheMedian()
    {
        var result = Estimate([Member(84), Member(85), Member(86), Member(85.5f), Member(-95)]);

        Assert.NotNull(result.AxisDegrees);
        Assert.InRange(result.AxisDegrees!.Value, 84.5, 86);
        Assert.Null(result.MissingReason);
        Assert.Equal([false, false, false, false, true], result.Members.Select(m => m.Disagrees));
        var opposite = result.Members[4];
        Assert.Equal(-95, opposite.AxisDegrees!.Value, 3);
        Assert.InRange(Math.Abs(opposite.DeviationDegrees!.Value), 179, 180);
        Assert.Equal(84 - result.AxisDegrees.Value, result.Members[0].DeviationDegrees!.Value, 3);
    }

    [Fact]
    public void ThreeMembersUseTheMeanDirection()
    {
        // For unit vectors at 10°, 20° and 60° the geometric median is the 20° point itself; the mean points near 30°.
        var result = Estimate([Member(10), Member(20), Member(60)]);

        double x = new[] { 10.0, 20, 60 }.Average(a => Math.Cos(a * Math.PI / 180));
        double y = new[] { 10.0, 20, 60 }.Average(a => Math.Sin(a * Math.PI / 180));
        Assert.Equal(Math.Atan2(y, x) * 180 / Math.PI, result.AxisDegrees!.Value, 3);
        Assert.InRange(result.AxisDegrees.Value, 29, 31);
    }

    [Fact]
    public void DeviationsWrapAcrossTheHalfTurn()
    {
        var result = Estimate([Member(178), Member(-178), Member(179)]);

        Assert.InRange(Math.Abs(result.AxisDegrees!.Value), 179, 180);
        Assert.All(result.Members, m => Assert.InRange(Math.Abs(m.DeviationDegrees!.Value), 0, 3));
        Assert.All(result.Members, m => Assert.False(m.Disagrees));
    }

    // A member's axis is the circular mean over the tilts it uses: axes either side of ±180° average to 180°, not 0°, and
    // an unused tilt's axis takes no part.
    [Fact]
    public void AMembersAxisIsTheCircularMeanOfItsUsedTilts()
    {
        var series = _fixture.Series(SyntheticTiltSeries.Angles(-60, 60, 10));
        series.TiltAxisAngles = series.Angles.Select((_, t) => t % 2 == 0 ? 179.9f : -179.9f).ToArray();
        series.TiltAxisAngles[0] = 90;
        series.UseTilt = series.Angles.Select((_, t) => t != 0).ToArray();

        var (axis, reason) = TiltAxisConsensus.MemberAxis(series);
        Assert.Null(reason);
        Assert.InRange(Math.Abs(axis!.Value), 179.95, 180);

        series.UseTilt = series.Angles.Select(_ => false).ToArray();
        Assert.Equal((null, "The tilt series uses no tilt."), TiltAxisConsensus.MemberAxis(series));
    }

    [Fact]
    public void MembersWithoutAUsableAxisAreListedButNotAveraged()
    {
        var nan = Member(85);
        nan.TiltAxisAngles[3] = float.NaN;
        var empty = Member(85);
        empty.TiltAxisAngles = [];

        var result = Estimate([Member(80), nan, Member(90), empty]);

        Assert.Equal(85, result.AxisDegrees!.Value, 3);
        Assert.NotNull(result.Members[1].MissingReason);
        Assert.Null(result.Members[1].AxisDegrees);
        Assert.Null(result.Members[1].DeviationDegrees);
        Assert.False(result.Members[1].Disagrees);
        Assert.NotNull(result.Members[3].MissingReason);
        Assert.Null(result.Members[0].MissingReason);
    }

    [Fact]
    public void NoUsableMemberGivesNoConsensus()
    {
        var none = Estimate([]);
        Assert.Null(none.AxisDegrees);
        Assert.NotNull(none.MissingReason);
        Assert.Empty(none.Members);

        var nan = Member(0);
        nan.TiltAxisAngles[0] = float.PositiveInfinity;
        var allMissing = Estimate([nan]);
        Assert.Null(allMissing.AxisDegrees);
        Assert.NotNull(allMissing.Members[0].MissingReason);

        // An axis of exactly 0° is a consensus, not a missing one.
        var zero = Estimate([Member(0)]);
        Assert.Equal(0, zero.AxisDegrees!.Value, 6);
        Assert.Null(zero.MissingReason);
    }

    [Fact]
    public void OppositeAxesCancelInsteadOfMerging()
    {
        var result = Estimate([Member(85), Member(-95)]);

        Assert.Null(result.AxisDegrees);
        Assert.NotNull(result.MissingReason);
        Assert.All(result.Members, m => Assert.Null(m.DeviationDegrees));
        Assert.All(result.Members, m => Assert.NotNull(m.AxisDegrees));
    }
}
