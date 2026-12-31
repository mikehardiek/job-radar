using System.Text.RegularExpressions;
using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

public sealed class QuoteCheckTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Empty_quote_never_verifies(string? quote) =>
        Assert.False(QuoteCheck.Verifies(quote, "design develop test and ship software"));

    [Theory]
    [InlineData("sales")]
    [InlineData("sales role")]
    public void Short_quote_never_verifies(string quote) =>
        Assert.False(QuoteCheck.Verifies(quote, "This is a sales role in our team"));

    [Fact]
    public void Punctuation_and_case_are_ignored() =>
        Assert.True(QuoteCheck.Verifies("Design, develop, test", "We design develop  test."));

    [Fact]
    public void Quote_never_matches_inside_a_word() =>
        Assert.False(QuoteCheck.Verifies("art of selling software", "The part of selling software we love."));

    [Fact]
    public void Quote_at_the_very_start_or_end_of_the_evidence_verifies()
    {
        Assert.True(QuoteCheck.Verifies("art of selling", "Art of selling software to banks"));
        Assert.True(QuoteCheck.Verifies("software to banks", "Art of selling software to banks"));
        Assert.True(QuoteCheck.Verifies("art of selling software", "art of selling software"));
    }

    [Fact]
    public void Regex_timeout_counts_as_not_verified()
    {
        static string TimesOut(string _) => throw new RegexMatchTimeoutException("x", "y", TimeSpan.FromMilliseconds(100));

        Assert.False(QuoteCheck.Verifies("design develop test", "design develop test", TimesOut));
    }

    [Fact]
    public void Paraphrase_fails() =>
        Assert.False(QuoteCheck.Verifies("build and verify software", "We design, develop and test software."));

    [Fact]
    public void Two_word_fact_quote_verifies()
    {
        Assert.True(QuoteCheck.Verifies("Remote, US", "Location: Remote, US.", 2));
        Assert.False(QuoteCheck.Verifies("Remote", "Location: Remote, US.", 2));
        Assert.False(QuoteCheck.Verifies("Remote, US", "Location: Remote, US."));
    }

    [Fact]
    public void One_word_stack_quote_verifies()
    {
        Assert.True(QuoteCheck.Verifies("Postgres", "Nice to have: Postgres.", 1));
        Assert.False(QuoteCheck.Verifies("Postgre", "Nice to have: Postgres.", 1));
        Assert.False(QuoteCheck.Verifies(null, "Nice to have: Postgres.", 1));
    }

    [Fact]
    public void Verbatim_quote_with_different_whitespace_verifies()
    {
        Assert.True(QuoteCheck.VerifiesVerbatim("5+ years  of\nNode.js", "Requirements:\n5+ years of \t Node.js and SQL.", 1));
        Assert.True(QuoteCheck.VerifiesVerbatim("  Postgres ", "Nice to have: Postgres.", 1));
    }

    [Theory]
    [InlineData("Node.js", "Write a node js script.")]
    [InlineData("F#", "5+ years of F* development.")]
    [InlineData("F", "5+ years of F# development.")]
    [InlineData("Notepad", "Plugins for Notepad++ are a plus.")]
    [InlineData("Go", "as we go to market")]
    [InlineData("Go", "Go-To-Market Engineer")]
    [InlineData("Go", "Join our Go to market team.")]
    [InlineData("Go", "Experience with Google Cloud.")]
    [InlineData("postgres", "Nice to have: Postgres.")]
    [InlineData(" ", "anything")]
    [InlineData(null, "anything")]
    public void Verbatim_quote_keeps_case_punctuation_and_edges(string? quote, string evidence) =>
        Assert.False(QuoteCheck.VerifiesVerbatim(quote, evidence, 1));

    [Fact]
    public void Verbatim_go_quote_verifies_where_the_posting_also_names_go_on_its_own() =>
        Assert.True(QuoteCheck.VerifiesVerbatim("Go", "Go-To-Market Engineer. You will build Go services.", 1));

    [Fact]
    public void Symbol_term_does_not_match_a_different_symbol()
    {
        Assert.False(QuoteCheck.ContainsTerm("5+ years of F* development", "F#"));
        Assert.True(QuoteCheck.ContainsTerm("5+ years of F# development", "F#"));
        Assert.False(QuoteCheck.ContainsTerm("5+ years of F# development", "F"));
        Assert.False(QuoteCheck.ContainsTerm("plugins for Notepad++", "Notepad"));
    }

    [Theory]
    [InlineData("go to market strategy")]
    [InlineData("own the go-to-market plan")]
    [InlineData("going to market")]
    [InlineData("Go-To-Market Engineer")]
    [InlineData("Go-to-market lead")]
    [InlineData("Go to market with partners")]
    [InlineData("Go To Market plan")]
    public void Go_does_not_match_go_to_market(string quote) =>
        Assert.False(QuoteCheck.ContainsTerm(quote, "Go"));

    [Theory]
    [InlineData("Go services and tooling")]
    [InlineData("Go, Rust or Python")]
    [InlineData("Go-based services")]
    [InlineData("Go to build services")]
    public void Go_still_matches_next_to_other_words(string quote) =>
        Assert.True(QuoteCheck.ContainsTerm(quote, "Go"));

    [Fact]
    public void Known_limit_go_at_the_start_of_a_sentence_still_matches() =>
        Assert.True(QuoteCheck.ContainsTerm("Go above and beyond for customers.", "Go"));

    [Fact]
    public void Short_term_is_case_sensitive()
    {
        Assert.False(QuoteCheck.ContainsTerm("r and d budget", "R"));
        Assert.True(QuoteCheck.ContainsTerm("statistics in R and Python", "R"));
        Assert.True(QuoteCheck.ContainsTerm("build Go services", "Go"));
        Assert.False(QuoteCheck.ContainsTerm("build GO services", "Go"));
        Assert.True(QuoteCheck.ContainsTerm("run on K8S clusters", "k8s"));
        Assert.True(QuoteCheck.ContainsTerm("POSTGRES is a plus", "postgres"));
    }

    [Fact]
    public void Dotted_term_matches_and_the_same_words_without_the_dot_do_not()
    {
        Assert.True(QuoteCheck.ContainsTerm("5+ years of Node.js", "Node.js"));
        Assert.True(QuoteCheck.ContainsTerm("5+ years of node.js", "Node.js"));
        Assert.False(QuoteCheck.ContainsTerm("write a node js script", "Node.js"));
    }

    [Theory]
    [InlineData("python3 scripts", "Python", false)]
    [InlineData("cpython internals", "Python", false)]
    [InlineData("Python, Go and SQL", "Python", true)]
    [InlineData("ten  years of\nPython", "years of python", true)]
    [InlineData("some text", "   ", false)]
    [InlineData("some text", "", false)]
    public void Term_edges(string quote, string term, bool expected) =>
        Assert.Equal(expected, QuoteCheck.ContainsTerm(quote, term));

    [Theory]
    [InlineData("Design, develop, test", "We design develop  test.")]
    [InlineData("art of selling software", "The part of selling software we love.")]
    [InlineData("Postgres", "Nice to have: Postgres.")]
    [InlineData("Postgre", "Nice to have: Postgres.")]
    [InlineData("sales", "This is a sales role in our team")]
    [InlineData("software to banks", "Art of selling software to banks")]
    [InlineData("", "anything at all")]
    [InlineData("build and verify software", "We design, develop and test software.")]
    public void Find_agrees_with_Verifies_at_one_word(string quote, string evidence) =>
        Assert.Equal(QuoteCheck.Verifies(quote, evidence, 1), QuoteCheck.Find(quote, evidence).Count > 0);

    [Fact]
    public void Find_maps_to_original_text()
    {
        const string evidence = "Intro.\nWe want 5+  years\nof   Fortran, (COBOL) too.";
        var hit = Assert.Single(QuoteCheck.Find("years of Fortran COBOL", evidence));
        Assert.Equal("years\nof   Fortran, (COBOL", evidence.Substring(hit.Start, hit.Length));
    }

    [Fact]
    public void Find_returns_every_occurrence()
    {
        const string evidence = "Ada skills. More text. ada SKILLS again";
        var hits = QuoteCheck.Find("Ada skills", evidence);
        Assert.Equal(2, hits.Count);
        Assert.Equal("Ada skills", evidence.Substring(hits[0].Start, hits[0].Length));
        Assert.Equal("ada SKILLS", evidence.Substring(hits[1].Start, hits[1].Length));
    }

    [Fact]
    public void Find_never_matches_inside_a_word() =>
        Assert.Empty(QuoteCheck.Find("art of selling", "The part of selling software"));

    [Fact]
    public void Two_word_fact_quote_gets_a_section()
    {
        var a = FactFixtures.A() with { Clearance = new Fact("yes", "Active clearance", "required", "high") };
        var c = FactChecks.CheckA(a, "Requirements:\n- Active clearance needed\n", truncated: false);
        Assert.True(c.QuoteOk["clearance"]);
        Assert.Equal("required", c.Section["clearance"]);
    }

    // ---------------------------------------------------------------- same span

    [Fact]
    public void Overlapping_quotes_are_same_span() =>
        Assert.True(QuoteCheck.SameSpan("five years of Terraform", "Terraform experience", "Needs five years of Terraform experience.\n\nOther text here."));

    [Fact]
    public void Same_bullet_is_same_span() =>
        Assert.True(QuoteCheck.SameSpan("five years", "Terraform", "Requirements:\n- five years of hands on Terraform\n- other bullet\n"));

    [Fact]
    public void Same_sentence_is_same_span() =>
        Assert.True(QuoteCheck.SameSpan("deep knowledge", "Fortran", "You bring deep knowledge of numerical work and Fortran, daily. Next sentence."));

    [Fact]
    public void Next_bullet_is_not_same_span() =>
        Assert.False(QuoteCheck.SameSpan("five years", "Terraform", "Requirements:\n- five years of work\n- Terraform known\n"));

    [Fact]
    public void Next_sentence_is_not_same_span() =>
        Assert.False(QuoteCheck.SameSpan("five years", "Terraform", "You bring five years. Terraform is a plus here."));

    [Theory]
    [InlineData(null, "Terraform")]
    [InlineData("Terraform", null)]
    [InlineData("not in the text", "Terraform")]
    [InlineData("Terraform", "")]
    public void Missing_quote_is_not_same_span(string? a, string? b) =>
        Assert.False(QuoteCheck.SameSpan(a, b, "Needs Terraform and more things."));

    [Fact]
    public void Any_occurrence_pair_counts_for_same_span() =>
        Assert.True(QuoteCheck.SameSpan("alpha", "beta", "alpha one.\n\nbeta two.\n\nSecond alpha and beta together here"));
}
