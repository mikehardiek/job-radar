using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

public sealed class PostingSectionsTests
{
    private static string Sec(string evidence, string quote)
    {
        var at = QuoteCheck.Find(quote, evidence);
        Assert.NotEmpty(at);
        return PostingSections.At(evidence, at[0].Start);
    }

    private static bool Pref(string evidence, string quote)
    {
        var at = QuoteCheck.Find(quote, evidence);
        Assert.NotEmpty(at);
        return PostingSections.PreferenceNear(evidence, at[0].Start, at[0].Length);
    }

    [Fact]
    public void Quote_under_nice_to_have_heading_is_preferred() =>
        Assert.Equal("preferred", Sec("## Requirements\n- Ada\n\n## Nice to have\n- 3+ years of Fortran", "3+ years of Fortran"));

    [Theory]
    [InlineData("**Nice to haves**\n- 3+ years of Fortran")]
    [InlineData("## Nice-to-haves\n- 3+ years of Fortran")]
    public void Plural_nice_to_haves_is_preferred(string text) => Assert.Equal("preferred", Sec(text, "3+ years of Fortran"));

    [Fact]
    public void Long_bonus_lead_in_line_is_preferred() =>
        Assert.Equal("preferred", Sec(
            "## Requirements\n- Ada\nIt would be a bonus if you have experience with any of the following technologies:\n- 3+ years of Fortran",
            "3+ years of Fortran"));

    [Fact]
    public void Bare_preferred_line_is_a_heading() =>
        Assert.Equal("preferred", Sec("Nice to Have\n- Fortran experience", "Fortran experience"));

    [Fact]
    public void Desirable_heading_is_preferred() =>
        Assert.Equal("preferred", Sec("## Desirable skills\n- Fortran experience", "Fortran experience"));

    [Fact]
    public void Bold_line_heading_counts() =>
        Assert.Equal("required", Sec("**Requirements**\n- Fortran experience", "Fortran experience"));

    [Fact]
    public void Colon_line_heading_counts() =>
        Assert.Equal("required", Sec("Requirements:\n- Fortran experience", "Fortran experience"));

    [Fact]
    public void Curly_apostrophe_heading_matches() =>
        Assert.Equal("required", Sec("What you’ll bring:\n- Fortran experience", "Fortran experience"));

    [Fact]
    public void Long_sentence_ending_in_colon_is_not_a_heading()
    {
        var text = "## Requirements\nWe are looking for somebody who really enjoys working with a wide range of tools, such as these:\n- Fortran experience";
        Assert.Equal("required", Sec(text, "Fortran experience"));
        Assert.DoesNotContain(PostingSections.Headings(text), h => h.Text.StartsWith("We are looking", StringComparison.Ordinal));
    }

    [Fact]
    public void Preferred_wins_in_mixed_heading() =>
        Assert.Equal("preferred", Sec("## Requirements and nice to have\n- Fortran experience", "Fortran experience"));

    [Fact]
    public void Even_better_if_you_have_is_preferred() =>
        Assert.Equal("preferred", Sec("## Even better if you have\n- Fortran experience", "Fortran experience"));

    [Fact]
    public void Unrecognized_colon_line_under_nice_to_have_stays_preferred() =>
        Assert.Equal("preferred", Sec("## Nice to have\nLanguages:\n- Fortran experience", "Fortran experience"));

    [Fact]
    public void Responsibilities_heading_is_neutral() =>
        Assert.Equal("neutral", Sec("## Responsibilities\n- Fortran experience", "Fortran experience"));

    [Fact]
    public void No_heading_above_is_unknown() =>
        Assert.Equal("unknown", Sec("We need Fortran experience for this role.", "Fortran experience"));

    [Fact]
    public void Nearest_recognized_heading_wins() =>
        Assert.Equal("required", Sec("## Nice to have\n- Ada\n## Requirements\n- Fortran experience", "Fortran experience"));

    [Fact]
    public void Plus_inside_word_is_not_preferred() =>
        Assert.Equal("required", Sec("## Requirements\nSurplus handling:\n- Fortran experience", "Fortran experience"));

    [Fact]
    public void Headings_lists_skipped_lines()
    {
        var h = PostingSections.Headings("## Requirements\n- Ada\nLanguages:\n**Responsibilities**\n- x");
        Assert.Equal([("Requirements", "required"), ("Languages", "skipped"), ("Responsibilities", "neutral")], h);
    }

    [Theory]
    [InlineData("Preferred Qualifications")]
    [InlineData("Bonus Points")]
    [InlineData("Preferred Skills")]
    [InlineData("Nice to Have Skills")]
    public void Plain_short_preferred_line_is_a_heading(string heading)
    {
        var text = $"Requirements:\n- Ada\n\n{heading}\n- 3+ years of Fortran";
        Assert.Equal("preferred", Sec(text, "3+ years of Fortran"));
        Assert.Contains((heading, "preferred"), PostingSections.Headings(text));
    }

    [Theory]
    [InlineData("- Python preferred")]
    [InlineData("* Python preferred")]
    [InlineData("+ Python preferred")]
    [InlineData("• Python preferred")]
    [InlineData("1. Python preferred")]
    [InlineData("2) Python preferred")]
    public void Preferred_list_item_is_not_a_heading(string item)
    {
        var text = $"Requirements:\n{item}\n- 3+ years of Fortran";
        Assert.Equal("required", Sec(text, "3+ years of Fortran"));
        Assert.DoesNotContain(PostingSections.Headings(text), h => h.Text.Contains("Python", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Python experience is preferred.")]
    [InlineData("Would you like a bonus?")]
    [InlineData("A preferred line that is much too long to be any kind of heading at all")]
    public void Plain_preferred_sentence_is_not_a_heading(string line) =>
        Assert.Equal("required", Sec($"Requirements:\n{line}\n- 3+ years of Fortran", "3+ years of Fortran"));

    [Fact]
    public void Plain_required_line_keeps_the_strict_forms() =>
        Assert.Equal("preferred", Sec("## Nice to have\nRequirements\n- 3+ years of Fortran", "3+ years of Fortran"));

    [Fact]
    public void Headings_lists_plain_short_lines_that_match_nothing()
    {
        var h = PostingSections.Headings("## Requirements\n- Ada\nWhat we'd like to see\nTools and Languages\nOur stack is wide.\nRequirements\n- x");
        Assert.Equal([("Requirements", "required"), ("What we'd like to see", "skipped"), ("Tools and Languages", "skipped")], h);
    }

    [Fact]
    public void Inline_years_preferred_is_preference_near() =>
        Assert.True(Pref("## Requirements\n- Kubernetes experience (3+ years preferred)", "Kubernetes experience"));

    [Fact]
    public void Same_line_preferred_label_is_preference_near() =>
        Assert.True(Pref("## Requirements\n- **Preferred:** 3 years of Terraform", "3 years of Terraform"));

    [Fact]
    public void Plain_requirement_is_not_preference_near() =>
        Assert.False(Pref("## Requirements\n- 3 years of Terraform\n- Ada (nice to have)", "3 years of Terraform"));

    [Fact]
    public void Long_line_uses_the_sentence()
    {
        var filler = string.Concat(Enumerable.Repeat("We build many things for many people. ", 9));
        var line = $"You need 3 years of Terraform. {filler}Haskell is preferred.";
        Assert.True(line.Length > 300);
        Assert.False(Pref(line, "3 years of Terraform"));
        Assert.True(Pref(line, "Haskell is preferred"));
    }

    [Fact]
    public void Preference_in_the_next_sentence_is_not_near() =>
        Assert.False(Pref("## Requirements\n- 7+ years of backend work, with Fortran as a main language. Ada is a plus.", "7+ years of backend work, with Fortran"));

    [Fact]
    public void A_lead_in_ending_in_plus_is_not_a_preferred_heading()
    {
        const string text = "As our next engineer you should have 4+ years of total software engineering experience, plus:\n- 1+ years of Fortran.\n- Ada preferred.";
        Assert.NotEqual(PostingSections.Preferred, PostingSections.At(text, text.IndexOf("1+ years", StringComparison.Ordinal)));
        const string plus = "Experience with these is a plus:\n- 1+ years of Fortran.";
        Assert.Equal(PostingSections.Preferred, PostingSections.At(plus, plus.IndexOf("1+ years", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("Proficiency with Fortran and Fortran frameworks (Spring Boot preferred).", "Proficiency with Fortran")]
    [InlineData("Experience with SQL (PostgreSQL preferred), Fortran, and Haskell", "Fortran")]
    public void A_preference_in_an_aside_naming_something_else_is_not_near(string text, string quote) =>
        Assert.False(Pref(text, quote));

    [Theory]
    [InlineData("Fortran experience (preferred)", "Fortran experience")]
    [InlineData("Fortran experience (strongly preferred)", "Fortran experience")]
    [InlineData("Fortran experience (is a plus)", "Fortran experience")]
    public void A_bare_preference_aside_is_still_near(string text, string quote) => Assert.True(Pref(text, quote));
}
