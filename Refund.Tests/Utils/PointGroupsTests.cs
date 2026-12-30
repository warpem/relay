using Refund.Utils;

namespace Refund.Tests.Utils;

public sealed class PointGroupsTests
{
    [Theory]
    [InlineData("C1")]
    [InlineData("c7")]
    [InlineData("C99")]
    [InlineData("D2")]
    [InlineData("d12")]
    [InlineData("T")]
    [InlineData("o")]
    [InlineData("I")]
    [InlineData("I1")]
    [InlineData("i4")]
    public void ProperGroupsSuitEveryTool(string name)
    {
        Assert.True(PointGroups.IsPointGroup(name, properOnly: true));
        Assert.True(PointGroups.IsPointGroup(name));
    }

    [Theory]
    [InlineData("Ci")]
    [InlineData("Cs")]
    [InlineData("C2v")]
    [InlineData("C4H")]
    [InlineData("S4")]
    [InlineData("D3h")]
    [InlineData("d5v")]
    [InlineData("Td")]
    [InlineData("Th")]
    [InlineData("Oh")]
    [InlineData("Ih")]
    [InlineData("I2h")]
    public void ImproperGroupsSuitRelionAndWarpButNotBeam(string name)
    {
        Assert.True(PointGroups.IsPointGroup(name));
        Assert.False(PointGroups.IsPointGroup(name, properOnly: true));
    }

    [Theory]
    [InlineData("X7")]
    [InlineData("C0")]
    [InlineData("C01")]
    [InlineData("C100")]
    [InlineData("C")]
    [InlineData("D")]
    [InlineData("I5")]
    [InlineData("O2")]
    [InlineData("C1 ")]
    [InlineData("C1,C2")]
    public void NonsenseIsRejected(string name)
    {
        Assert.False(PointGroups.IsPointGroup(name));
        Assert.NotNull(PointGroups.Error(name));
    }

    [Fact]
    public void EmptyValuesAreLeftToTheField()
    {
        Assert.Null(PointGroups.Error(null));
        Assert.Null(PointGroups.Error(""));
    }

    [Fact]
    public void ListsAreCheckedEntryByEntry()
    {
        Assert.Null(PointGroups.Error("C1, d2,O", properOnly: true, allowList: true));
        Assert.Contains("'D3h'", PointGroups.Error("C1,D3h", properOnly: true, allowList: true));
        Assert.Contains("empty entry", PointGroups.Error("C1,,C2", properOnly: true, allowList: true));
        Assert.NotNull(PointGroups.Error("C1,C2", properOnly: true));
    }
}
