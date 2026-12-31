using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

public sealed class StackMatchTests
{
    private static readonly StackSettings Stack = new(
    [
        new StackItem("Python", []),
        new StackItem("PostgreSQL", ["postgres"]),
        new StackItem("Kubernetes", ["k8s"]),
        new StackItem("Go", ["golang"]),
    ]);

    private static IReadOnlyList<StackHit> HitsFor(params StackHitAnswer[] hits)
    {
        var b = FactFixtures.B() with { StackHits = hits };
        var cb = FactChecks.CheckB(b, FactFixtures.EvidenceB, truncated: false);
        return StackMatch.Hits(b, cb, Stack);
    }

    [Fact]
    public void Fixture_hits_use_canonical_names_in_profile_order()
    {
        var b = FactFixtures.B();
        var cb = FactChecks.CheckB(b, FactFixtures.EvidenceB, truncated: false);
        Assert.Equal([new StackHit("Python", "required"), new StackHit("PostgreSQL", "preferred")], StackMatch.Hits(b, cb, Stack));
    }

    [Fact]
    public void Hit_not_on_list_is_dropped() =>
        Assert.Empty(HitsFor(new StackHitAnswer("Terraform", "preferred", "Experience with Terraform")));

    [Fact]
    public void Hit_whose_quote_does_not_name_item_is_dropped() =>
        Assert.Empty(HitsFor(new StackHitAnswer("Kubernetes", "preferred", "container orchestration")));

    [Fact]
    public void Alias_counts_as_canonical_name() =>
        Assert.Equal([new StackHit("Go", "preferred")], HitsFor(new StackHitAnswer("golang", "preferred", "Golang services")));

    [Fact]
    public void Unverified_quote_drops_hit() =>
        Assert.Empty(HitsFor(new StackHitAnswer("Python", "required", "10 years of Python")));

    [Fact]
    public void Hits_are_distinct_with_first_section_and_profile_order()
    {
        var hits = HitsFor(
            new StackHitAnswer("postgres", "preferred", "Postgres"),
            new StackHitAnswer("PYTHON", "responsibilities", "Python"),
            new StackHitAnswer("Python", "required", "5+ years of Python"));
        Assert.Equal([new StackHit("Python", "responsibilities"), new StackHit("PostgreSQL", "preferred")], hits);
    }

    /// <summary>Generic items for the edges: a dot (Node.js), a symbol (F#) and a short term (Go).</summary>
    private static readonly StackSettings TestItems = new([new StackItem("Node.js", []), new StackItem("F#", []), new StackItem("Go", [])]);

    /// <summary>End to end: the quote is checked by CheckB against the posting, then matched by Hits.</summary>
    private static IReadOnlyList<StackHit> EndToEnd(string evidence, params StackHitAnswer[] hits)
    {
        var b = FactFixtures.B() with { StackHits = hits };
        return StackMatch.Hits(b, FactChecks.CheckB(b, evidence, truncated: false), TestItems);
    }

    [Fact]
    public void Hallucinated_dotted_quote_against_the_same_words_without_the_dot_is_rejected()
    {
        Assert.Empty(EndToEnd("Write a node js script every day.", new StackHitAnswer("Node.js", "required", "Node.js")));
        Assert.Equal([new StackHit("Node.js", "required")],
            EndToEnd("Requirements: 5+ years of Node.js and SQL.", new StackHitAnswer("Node.js", "required", "5+ years of Node.js")));
    }

    [Fact]
    public void Hallucinated_symbol_quote_against_another_symbol_is_rejected()
    {
        Assert.Empty(EndToEnd("Requirements: 5+ years of F* development.", new StackHitAnswer("F#", "required", "F#")));
        Assert.Empty(EndToEnd("Requirements: 5+ years of F* development.", new StackHitAnswer("F#", "required", "F*")));
        Assert.Equal([new StackHit("F#", "required")],
            EndToEnd("Requirements: 5+ years of F# development.", new StackHitAnswer("F#", "required", "5+ years of F#")));
    }

    [Fact]
    public void Hallucinated_go_quote_against_go_to_market_is_rejected()
    {
        Assert.Empty(EndToEnd("Help us as we go to market this year.", new StackHitAnswer("Go", "other", "Go")));
        Assert.Empty(EndToEnd("Help us as we go to market this year.", new StackHitAnswer("Go", "other", "go to market")));
        Assert.Empty(EndToEnd("Go-To-Market Engineer", new StackHitAnswer("Go", "other", "Go")));
        Assert.Empty(EndToEnd("Go-To-Market Engineer", new StackHitAnswer("Go", "other", "Go-To-Market Engineer")));
        Assert.Empty(EndToEnd("Our go-to-market team grows.", new StackHitAnswer("Go", "other", "go-to-market")));
        Assert.Empty(EndToEnd("Go to market with partners.", new StackHitAnswer("Go", "other", "Go to market")));
        Assert.Empty(EndToEnd("Experience with Google Cloud.", new StackHitAnswer("Go", "other", "Go")));
        Assert.Equal([new StackHit("Go", "required")],
            EndToEnd("You will build Go services.", new StackHitAnswer("Go", "required", "Go services")));
    }

    [Fact]
    public void Known_limit_go_at_the_start_of_a_sentence_is_still_a_hit() =>
        Assert.Equal([new StackHit("Go", "other")],
            EndToEnd("Go above and beyond for customers.", new StackHitAnswer("Go", "other", "Go above and beyond")));

    [Fact]
    public void Missing_check_key_drops_hit()
    {
        var b = FactFixtures.B();
        var cb = new CheckedFacts(FactChecks.Version, new Dictionary<string, bool>(), false);
        Assert.Empty(StackMatch.Hits(b, cb, Stack));
    }

    [Fact]
    public void Empty_stack_gives_no_hits()
    {
        var b = FactFixtures.B();
        var cb = FactChecks.CheckB(b, FactFixtures.EvidenceB, truncated: false);
        Assert.Empty(StackMatch.Hits(b, cb, StackSettings.Default));
    }
}
