using Refund.Mcp;

namespace Refund.Tests.Mcp;

public class ParseClassListTests
{
    [Theory]
    [InlineData("2", new[] { 2 })]
    [InlineData("1,3", new[] { 1, 3 })]
    [InlineData("3,1,3", new[] { 1, 3 })]
    [InlineData(" 1 , 3 ", new[] { 1, 3 })]
    [InlineData("1 3", new[] { 1, 3 })]
    [InlineData("2-4", new[] { 2, 3, 4 })]
    [InlineData("1, 3-5", new[] { 1, 3, 4, 5 })]
    [InlineData("1-3,2-4", new[] { 1, 2, 3, 4 })]
    [InlineData("4-4", new[] { 4 })]
    public void ParsesListsAndRanges(string text, int[] expected) =>
        Assert.Equal(expected, RelayMcpProjections.ParseClassList(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(",")]
    [InlineData("a")]
    [InlineData("1,b")]
    [InlineData("1-")]
    [InlineData("-3")]
    [InlineData("1-2-3")]
    [InlineData("4-2")]
    [InlineData("1-100000")]
    public void RejectsEmptyMalformedAndBackwardsInput(string? text) =>
        Assert.Throws<ArgumentException>(() => RelayMcpProjections.ParseClassList(text));
}
