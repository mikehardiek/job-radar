using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

public sealed class AlternativesTests
{
    private static bool Lang(string evidence, string quote, string language = "Fortran")
    {
        var (s, l) = QuoteCheck.Find(quote, evidence)[0];
        return Alternatives.LanguageNear(evidence, s, l, language);
    }

    private static bool List(string evidence, string quote)
    {
        var (s, l) = QuoteCheck.Find(quote, evidence)[0];
        return Alternatives.ListNear(evidence, s, l);
    }

    [Fact]
    public void Or_near_quote_is_alternative() =>
        Assert.True(Lang("5+ years of Fortran experience, or an equivalent background", "5+ years of Fortran"));

    [Fact]
    public void Or_inside_quote_is_alternative() =>
        Assert.True(Lang("Needs 5 years of Fortran or COBOL here", "5 years of Fortran or COBOL"));

    [Fact]
    public void Languages_like_list_is_alternative() =>
        Assert.True(Lang("Languages like Fortran and others", "Languages like Fortran"));

    [Fact]
    public void Second_language_on_another_line_is_not_alternative() =>
        Assert.False(Lang("5+ years of Fortran.\n- Strong Python skills", "5+ years of Fortran"));

    [Fact]
    public void Word_inside_other_word_is_not_alternative() =>
        Assert.False(Lang("5+ years of Fortran in container orchestration", "5+ years of Fortran"));

    [Fact]
    public void Language_alone_has_no_alternative() =>
        Assert.False(Lang("Must have 5+ years of Fortran experience.", "5+ years of Fortran"));

    [Fact]
    public void Same_listed_language_twice_is_not_a_second_language() =>
        Assert.False(Lang("5+ years of Python. Python is our main language.", "5+ years of Python"));

    [Theory]
    [InlineData("Deep experience with Fortran on Rails, React with TypeScript, and Postgres or a similar database.")]
    [InlineData("Production work in Fortran, TypeScript and Go.")]
    [InlineData("Strong Fortran skills; Python or similar is a plus.")]
    [InlineData("Strong proficiency in Fortran and experience with one or more additional modern languages such as Java or C#.")]
    [InlineData("Proficiency with Fortran and Shell/Bash for scripting.")]
    public void Or_elsewhere_in_the_line_is_not_alternative(string text) =>
        Assert.False(Lang(text, "Fortran"));

    [Theory]
    [InlineData("Strong Fortran (or equivalent) skills.")]
    [InlineData("Experience in Fortran, or a comparable language.")]
    [InlineData("Experience in Python or Fortran.")]
    [InlineData("Experience in Fortran/COBOL.")]
    [InlineData("Experience in a language such as Fortran.")]
    [InlineData("Experience in one or more programming languages, e.g. Fortran.")]
    [InlineData("Fortran on Rails or similar frameworks.")]
    public void Way_out_beside_the_language_is_alternative(string text) =>
        Assert.True(Lang(text, "Fortran"));

    [Fact]
    public void Language_not_named_falls_back_to_any_word() =>
        Assert.True(Lang("Experience building backends, or something equivalent.", "Experience building backends", "Fortran"));

    [Fact]
    public void Cloud_such_as_is_alternative() =>
        Assert.True(List("Experience with a major cloud platform such as ExampleCloud", "cloud platform such as ExampleCloud"));

    [Fact]
    public void Platform_or_similar_is_alternative() =>
        Assert.True(List("3 years of ExamplePlatform or similar tools", "3 years of ExamplePlatform"));

    [Fact]
    public void Cloud_alone_has_no_alternative() =>
        Assert.False(List("Must have 3 years of ExampleCloud experience.", "3 years of ExampleCloud"));

    [Fact]
    public void Language_list_is_not_used_for_cloud() =>
        Assert.False(List("Must have 3 years of ExampleCloud experience with Python.", "3 years of ExampleCloud"));

    private static readonly JobRadar.Core.Profiles.LanguageLists KnowsScript = new([], [], [])
    {
        Known = [new JobRadar.Core.Profiles.StackItem("ExampleScript", ["ES", "XS"])],
    };

    [Fact]
    public void A_known_short_name_inside_a_dotted_name_is_not_named() =>
        Assert.False(Alternatives.OptionsFit("Build APIs using Server.xs, Fortran, or Swift", KnowsScript, "Fortran"));

    [Theory]
    [InlineData("Build APIs using XS, Fortran, or Swift")]
    [InlineData("Build APIs in Fortran or ExampleScript (XS)")]
    public void A_known_name_on_its_own_is_named(string text) =>
        Assert.True(Alternatives.OptionsFit(text, KnowsScript, "Fortran"));
}
