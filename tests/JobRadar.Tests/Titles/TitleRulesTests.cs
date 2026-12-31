using JobRadar.Core.Titles;

namespace JobRadar.Tests.Titles;

/// <summary>
/// Mechanics of <see cref="TitleRules"/>, exercised against the synthetic profile in Fixtures/test-profile.json.
/// The fixture's categories and keywords are invented; they say nothing about real job preferences.
/// </summary>
public class TitleRulesTests
{
    private static TitleRules Build() => TestProfiles.FixtureRules();

    [Theory]
    // Plain removal and keeping.
    [InlineData("Senior Software Engineer", TitleOutcome.Keep)]
    [InlineData("Widget Engineer", TitleOutcome.Remove)]
    [InlineData("Senior Widget Developer II", TitleOutcome.Remove)]
    // Word boundaries: the keyword must be a whole word.
    [InlineData("Widgetry Engineer", TitleOutcome.Keep)]
    [InlineData("Subwidget Engineer", TitleOutcome.Keep)]
    [InlineData("Metagizmo Engineer", TitleOutcome.Keep)]
    // keepPatterns blank their match before any rule runs.
    [InlineData("Member of Technical Staff", TitleOutcome.Keep)]
    [InlineData("Member of Technical Staff, Widget Systems", TitleOutcome.Remove)]
    // Rescue tokens turn a removal into Borderline.
    [InlineData("Gizmo Engineer", TitleOutcome.Remove)]
    [InlineData("Gizmo Platform Engineer", TitleOutcome.Borderline)]
    [InlineData("Senior Software Engineer, Gizmo Platform", TitleOutcome.Borderline)]
    // Multi-word rescue tokens must appear as a consecutive run.
    [InlineData("Gizmo Flux Capacitor Engineer", TitleOutcome.Borderline)]
    [InlineData("Gizmo Flux Engineer, Capacitor", TitleOutcome.Remove)]
    [InlineData("Capacitor Flux Gizmo Engineer", TitleOutcome.Remove)]
    // Trailing periods on tokens are ignored; dotted tokens survive.
    [InlineData("Gizmo Engineer, Platform.", TitleOutcome.Borderline)]
    [InlineData("Gizmo Engineer, Flux Capacitor.", TitleOutcome.Borderline)]
    [InlineData("Gizmo Engineer .NET.", TitleOutcome.Borderline)]
    [InlineData("Gizmo Engineer (.NET)", TitleOutcome.Borderline)]
    [InlineData("Gizmo Engineer, Net", TitleOutcome.Remove)]
    // Lookbehind exclusion.
    [InlineData("Turbine Engineer", TitleOutcome.Remove)]
    [InlineData("Deluxe Turbine Engineer", TitleOutcome.Keep)]
    [InlineData("Turbine Platform Engineer", TitleOutcome.Borderline)]
    // Lookahead-only pattern: only the keyword is blanked, so a rescue word between it and "engineer" stays visible.
    [InlineData("Cog Engineer", TitleOutcome.Remove)]
    [InlineData("Cog Software Engineer", TitleOutcome.Remove)]
    [InlineData("Cog Platform Engineer", TitleOutcome.Borderline)]
    // The lookahead allows at most one word between the keyword and "engineer", so this does not match at all.
    [InlineData("Cog Flux Capacitor Engineer", TitleOutcome.Keep)]
    [InlineData("Cog Engineer, Flux Capacitor", TitleOutcome.Borderline)]
    [InlineData("Cog Engineer, Platform", TitleOutcome.Borderline)]
    [InlineData("Cog Manager", TitleOutcome.Keep)]
    // A consuming pattern blanks the words it spans, so a rescue word inside the match is hidden.
    [InlineData("Sprocket Engineer", TitleOutcome.Remove)]
    [InlineData("Sprocket Platform Engineer", TitleOutcome.Remove)]
    [InlineData("Sprocket Engineer, Platform", TitleOutcome.Borderline)]
    public void Outcomes(string title, TitleOutcome expected)
    {
        Assert.Equal(expected, Build().Evaluate(title, "Acme Widgets").Outcome);
    }

    // An earlier rule that is rescued does not stop a later rule from removing.
    [Theory]
    [InlineData("Gizmo Platform Widget Engineer", TitleOutcome.Remove, "example-plain")]
    [InlineData("Gizmo Platform Turbine Engineer", TitleOutcome.Borderline, "example-rescue")]
    [InlineData("Gizmo Flux Capacitor Widget", TitleOutcome.Remove, "example-plain")]
    [InlineData("Cog Platform Engineer, Gizmo", TitleOutcome.Borderline, "example-rescue")]
    [InlineData("Gizmo Cog Engineer, Platform", TitleOutcome.Borderline, "example-rescue")]
    [InlineData("Cog Engineer, Platform Turbine", TitleOutcome.Borderline, "example-lookahead")]
    public void A_rescued_match_does_not_hide_a_later_removing_match(string title, TitleOutcome expected, string category)
    {
        var v = Build().Evaluate(title, "Acme Widgets");
        Assert.Equal(expected, v.Outcome);
        Assert.Equal(category, v.Category);
    }

    [Fact]
    public void Hardware_company_is_removed()
    {
        var v = Build().Evaluate("Senior Software Engineer", "Example Silicon Corp, Inc.");
        Assert.Equal(TitleOutcome.Remove, v.Outcome);
        Assert.Equal("hardware company", v.Category);
        Assert.Equal("title: hardware company", v.Reason);
    }

    [Fact]
    public void Reasons_name_the_category()
    {
        var rules = Build();
        var remove = rules.Evaluate("Widget Engineer", "Acme Widgets");
        Assert.Equal("example-plain", remove.Category);
        Assert.Equal("title: example-plain", remove.Reason);

        var border = rules.Evaluate("Gizmo Platform Engineer", "Acme Widgets");
        Assert.Equal("example-rescue", border.Category);
        Assert.Equal("title borderline: example-rescue", border.Reason);

        var keep = rules.Evaluate("Senior Software Engineer", "Acme Widgets");
        Assert.Null(keep.Category);
        Assert.Null(keep.Reason);
    }
}
