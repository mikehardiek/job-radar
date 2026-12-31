using JobRadar.Core.Text;

namespace JobRadar.Tests.Text;

public class NormalizeTests
{
    [Theory]
    [InlineData("Acme Widgets, Inc.", "acme widgets")]
    [InlineData("Acme Widgets LLC", "acme widgets")]
    [InlineData("Acme Widgets Corporation", "acme widgets")]
    [InlineData("Acme Widgets Co.", "acme widgets")]
    [InlineData("  ACME   Widgets  ", "acme widgets")]
    [InlineData("Acme Widgets,Inc", "acme widgets")]
    [InlineData("Acme Co.,Ltd.", "acme")]
    [InlineData(null, "")]
    public void Company_strips_suffixes_punctuation_and_case(string? raw, string expected)
        => Assert.Equal(expected, Normalize.Company(raw));

    [Fact]
    public void Company_deletes_dots_so_initials_stay_together()
        => Assert.Equal("ab gadgets", Normalize.Company("A.B. Gadgets"));

    [Fact]
    public void Title_lowercases_and_collapses_spaces()
        => Assert.Equal("senior software engineer", Normalize.Title("  Senior   Software Engineer "));

    [Fact]
    public void Key_joins_company_and_title()
        => Assert.Equal("acme widgets|senior engineer", Normalize.Key("Acme Widgets Inc", "Senior Engineer"));
}
