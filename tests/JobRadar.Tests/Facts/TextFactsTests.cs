using System.Text.RegularExpressions;
using JobRadar.Core.Facts;

namespace JobRadar.Tests.Facts;

public sealed class TextFactsTests
{
    [Fact]
    public void From_runs_both_extractors()
    {
        var facts = TextFacts.From("Base salary: $120,000 - $150,000. We can only hire remote employees in Texas.");
        Assert.Equal(JobFacts.CurrentVersion, facts.Version);
        Assert.Equal(FactsSource.Text, facts.Source);
        Assert.Single(facts.Pay);
        Assert.NotNull(facts.Remote);
    }

    [Fact]
    public void Empty_text_gives_empty_facts()
    {
        var facts = TextFacts.From("");
        Assert.Empty(facts.Pay);
        Assert.Null(facts.Remote);
    }

    [Fact]
    public void TextFacts_timeout_gives_empty_facts()
    {
        var facts = TextFacts.From(
            "anything",
            _ => throw new RegexMatchTimeoutException(),
            _ => throw new RegexMatchTimeoutException());
        Assert.Empty(facts.Pay);
        Assert.Null(facts.Remote);
    }

    [Fact]
    public void One_failing_extractor_leaves_the_other_part_intact()
    {
        var facts = TextFacts.From(
            "Base salary: $120,000 - $150,000",
            PayTextExtractor.Extract,
            _ => throw new InvalidOperationException("boom"));
        Assert.Single(facts.Pay);
        Assert.Null(facts.Remote);
    }
    [Fact]
    public void From_counts_failed_extractors()
    {
        TextFacts.From("Base salary: $120,000 - $150,000", out var none);
        Assert.Equal(0, none);

        TextFacts.From("anything", _ => throw new RegexMatchTimeoutException(), RemoteScopeParser.FromDescription, out var one);
        Assert.Equal(1, one);

        TextFacts.From("anything", _ => throw new RegexMatchTimeoutException(), _ => throw new InvalidOperationException(), out var two);
        Assert.Equal(2, two);
    }
}
