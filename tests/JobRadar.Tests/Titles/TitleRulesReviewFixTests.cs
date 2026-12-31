using System.Globalization;
using JobRadar.Core.Titles;

namespace JobRadar.Tests.Titles;

/// <summary>Culture and whitespace robustness, against the synthetic profile in Fixtures/test-profile.json.</summary>
public class TitleRulesReviewFixTests
{
    private static TitleRules Build() => TestProfiles.FixtureRules();

    private static TitleOutcome Eval(string title) => Build().Evaluate(title, "Acme Widgets").Outcome;

    [Theory]
    [InlineData("WIDGET ENGINEER", TitleOutcome.Remove)]
    [InlineData("GIZMO PLATFORM ENGINEER", TitleOutcome.Borderline)]
    [InlineData("GIZMO ENGINEER", TitleOutcome.Remove)]
    [InlineData("SPROCKET ENGINEER", TitleOutcome.Remove)]
    public void Turkish_culture_gives_the_invariant_outcome(string title, TitleOutcome expected)
    {
        var original = CultureInfo.CurrentCulture;
        TitleOutcome invariant;
        TitleOutcome turkish;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            invariant = Eval(title);
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            turkish = Eval(title);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }

        Assert.Equal(expected, invariant);
        Assert.Equal(invariant, turkish);
    }

    [Fact]
    public void Turkish_culture_rules_built_and_evaluated_under_tr()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            var rules = Build();
            Assert.Equal(TitleOutcome.Remove, rules.Evaluate("WIDGET ENGINEER", "Acme Widgets").Outcome);
            Assert.Equal(TitleOutcome.Borderline, rules.Evaluate("GIZMO PLATFORM ENGINEER", "Acme Widgets").Outcome);
            Assert.Equal(TitleOutcome.Remove, rules.Evaluate("SPROCKET ENGINEER", "Acme Widgets").Outcome);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Theory]
    [InlineData("Sprocket Engineer ")]
    [InlineData("  Sprocket   Engineer")]
    [InlineData("Sprocket\tEngineer\n")]
    public void Whitespace_is_trimmed_and_collapsed_before_matching(string title)
    {
        Assert.Equal(TitleOutcome.Remove, Eval("Sprocket Engineer"));
        Assert.Equal(Eval("Sprocket Engineer"), Eval(title));
    }

    [Theory]
    [InlineData("Sprocket    Platform   Engineer", TitleOutcome.Remove)]
    [InlineData("Cog\tPlatform\nEngineer", TitleOutcome.Borderline)]
    [InlineData("Gizmo   Flux   Capacitor   Engineer", TitleOutcome.Borderline)]
    public void Collapsed_whitespace_keeps_multi_word_tokens_and_patterns_matching(string title, TitleOutcome expected)
        => Assert.Equal(expected, Eval(title));

    [Theory]
    [InlineData("Deluxe  Turbine Engineer", TitleOutcome.Keep)]
    [InlineData("Turbine-Engineer", TitleOutcome.Remove)]
    [InlineData("Sprocket-Engineer", TitleOutcome.Keep)]
    [InlineData("Cog/Engineer", TitleOutcome.Keep)]
    [InlineData("Widget, Engineer", TitleOutcome.Remove)]
    [InlineData("", TitleOutcome.Keep)]
    public void Punctuation_and_empty_titles(string title, TitleOutcome expected)
        => Assert.Equal(expected, Eval(title));
}
