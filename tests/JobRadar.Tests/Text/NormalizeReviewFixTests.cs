using JobRadar.Core.Text;

namespace JobRadar.Tests.Text;

public class NormalizeReviewFixTests
{
    [Theory]
    [InlineData("Co-op Bank", "co op bank")]
    [InlineData("Coca-Cola", "coca cola")]
    [InlineData("Coca Cola", "coca cola")]
    [InlineData("The Boring Company", "the boring")]
    [InlineData("Inc.", "inc")]
    [InlineData("Company", "company")]
    [InlineData("Acme Incorporated", "acme")]
    [InlineData("Acme Limited", "acme")]
    [InlineData("Acme GmbH", "acme")]
    [InlineData("Acme PLC", "acme")]
    [InlineData("Lowe's", "lowes")]
    [InlineData("Lowe\u2019s", "lowes")]
    [InlineData("AT&T", "at&t")]
    [InlineData("AT & T", "at&t")]
    [InlineData("Zero\u200BWidth", "zerowidth")]
    [InlineData("A.B. Widget Works, Inc.", "ab widget works")]
    public void Company(string raw, string expected)
        => Assert.Equal(expected, Normalize.Company(raw));

    [Fact]
    public void Company_strips_suffixes_only_as_trailing_tokens()
        => Assert.Equal("co op bank", Normalize.Company("Co-op Bank Inc"));

    [Fact]
    public void Company_of_only_punctuation_is_empty()
        => Assert.Equal("", Normalize.Company(" . , "));

    [Theory]
    [InlineData("  Senior\t  Engineer ", "senior engineer")]
    [InlineData("Senior\u200B Engineer", "senior engineer")]
    [InlineData("Engineer\u00AD Lead", "engineer lead")]
    [InlineData("Builder\u2019s Engineer", "builder's engineer")]
    [InlineData("\u2018Quoted\u2019 Engineer", "'quoted' engineer")]
    public void Title(string raw, string expected)
        => Assert.Equal(expected, Normalize.Title(raw));
}
