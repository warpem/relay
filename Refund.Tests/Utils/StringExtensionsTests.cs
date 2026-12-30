using Refund.Utils;

namespace Refund.Tests.Utils;

public sealed class StringExtensionsTests
{
    [Theory]
    [InlineData(0, "0 jobs")]
    [InlineData(1, "1 job")]
    [InlineData(2, "2 jobs")]
    [InlineData(1234, "1,234 jobs")]
    public void PluralAgreesWithTheCount(int count, string expected) =>
        Assert.Equal(expected, StringExtensions.Plural(count, "job"));

    [Fact]
    public void PluralTakesIrregularForms()
    {
        Assert.Equal("1 class", StringExtensions.Plural(1, "class", "classes"));
        Assert.Equal("3 classes", StringExtensions.Plural(3, "class", "classes"));
    }
}
