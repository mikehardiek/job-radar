using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

public sealed class FactChecksTests
{
    [Fact]
    public void Check_a_keys_every_fact_and_list_item()
    {
        var c = FactChecks.CheckA(FactFixtures.A(), FactFixtures.EvidenceA, truncated: false);
        Assert.Equal(FactChecks.Version, c.Version);
        Assert.False(c.Truncated);
        Assert.Equal(
            ["clearance", "contract_or_w2", "employer_type", "location_options[0]", "ote_not_base", "salary[0]", "seniority_fit", "travel_heavy"],
            c.QuoteOk.Keys.Order(StringComparer.Ordinal));
        Assert.True(c.QuoteOk["employer_type"]);
        Assert.True(c.QuoteOk["contract_or_w2"]);
        Assert.True(c.QuoteOk["travel_heavy"]);
        Assert.True(c.QuoteOk["seniority_fit"]);
        Assert.True(c.QuoteOk["location_options[0]"]);
        Assert.True(c.QuoteOk["salary[0]"]);
        Assert.False(c.QuoteOk["clearance"]); // null quote
        Assert.False(c.QuoteOk["ote_not_base"]);
    }

    [Fact]
    public void Check_b_keys_every_fact_and_list_item()
    {
        var c = FactChecks.CheckB(FactFixtures.B(), FactFixtures.EvidenceB, truncated: true);
        Assert.True(c.Truncated);
        Assert.Equal(
            ["agent_requirement", "agents_are_product", "cloud", "deep_distributed_systems_required", "devrel", "iac_years_required",
             "languages_required[0]", "mostly_mentoring", "security_domain_required", "self_disqualifier", "stack_hits[0]", "stack_hits[1]",
             "staff_scope"],
            c.QuoteOk.Keys.Order(StringComparer.Ordinal));
        Assert.True(c.QuoteOk["stack_hits[1]"]); // one word is enough for a stack hit
        Assert.True(c.QuoteOk["cloud"]);
        Assert.True(c.QuoteOk["staff_scope"]);
        Assert.False(c.QuoteOk["agent_requirement"]);
    }

    [Fact]
    public void One_word_fact_quote_does_not_verify_but_one_word_location_does()
    {
        var a = FactFixtures.A() with
        {
            TravelHeavy = new Fact("yes", "travel", "responsibilities", "high"),
            LocationOptions = [FactFixtures.A().LocationOptions[0] with { Quote = "Remote" }],
        };
        var c = FactChecks.CheckA(a, FactFixtures.EvidenceA, truncated: false);
        Assert.False(c.QuoteOk["travel_heavy"]);
        Assert.True(c.QuoteOk["location_options[0]"]);
    }

    [Fact]
    public void Checks_round_trip_json()
    {
        var c = FactChecks.CheckB(FactFixtures.B(), FactFixtures.EvidenceB, truncated: true);
        var back = CheckedFacts.FromJson(c.ToJson());
        Assert.NotNull(back);
        Assert.Equal(c.Version, back.Version);
        Assert.Equal(c.Truncated, back.Truncated);
        Assert.Equal(c.QuoteOk.OrderBy(p => p.Key, StringComparer.Ordinal), back.QuoteOk.OrderBy(p => p.Key, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"quote_ok":{},"truncated":false}""")]
    [InlineData("""{"version":1,"quote_ok":{"devrel":"yes"},"truncated":false}""")]
    public void Bad_checks_json_reads_as_null(string? json) => Assert.Null(CheckedFacts.FromJson(json));

    [Fact]
    public void From_json_reads_any_version_and_the_caller_checks_it()
    {
        // FromJson reads any version; the caller compares it with FactChecks.Version and treats a mismatch as not checked.
        var c = CheckedFacts.FromJson("""{"version":99,"quote_ok":{"devrel":true},"truncated":false}""");
        Assert.NotNull(c);
        Assert.Equal(99, c.Version);
        Assert.NotEqual(FactChecks.Version, c.Version);
    }

    [Fact]
    public void Stack_hit_quote_is_checked_verbatim_but_fact_quote_is_normalized()
    {
        var b = FactFixtures.B() with
        {
            StackHits = [new StackHitAnswer("postgres", "preferred", "postgres")],
            Devrel = new Fact("yes", "SPEAK AT DEVELOPER CONFERENCES!", "responsibilities", "high"),
        };
        var c = FactChecks.CheckB(b, FactFixtures.EvidenceB, truncated: false);
        Assert.False(c.QuoteOk["stack_hits[0]"]); // the posting says "Postgres"
        Assert.True(c.QuoteOk["devrel"]);
    }

    private const string SectionedEvidence =
        "Requirements:\n- 5+ years of Python\n- Kubernetes experience (3+ years preferred)\n\nNice to have:\n- Postgres\n- 3 years of Terraform\n"
        + "- a major cloud platform such as ExampleCloud\n";

    private static ScreenBAnswer SectionedB() => FactFixtures.B() with
    {
        LanguagesRequired = [FactFixtures.B().LanguagesRequired[0] with { Quote = "5+ years of Python" }],
        IacYearsRequired = FactFixtures.B().IacYearsRequired with { Quote = "3 years of Terraform" },
        Cloud = FactFixtures.B().Cloud with { Quote = "a major cloud platform such as ExampleCloud" },
        StackHits = [new StackHitAnswer("postgres", "preferred", "Postgres")],
    };

    [Fact]
    public void CheckB_stores_section_preference_and_alternatives()
    {
        var c = FactChecks.CheckB(SectionedB(), SectionedEvidence, truncated: false);
        Assert.Equal("required", c.Section["languages_required[0]"]);
        Assert.Equal("preferred", c.Section["iac_years_required"]);
        Assert.Equal("preferred", c.Section["cloud"]);
        Assert.True(c.InDescription["iac_years_required"]);
        Assert.False(c.PreferenceNear["languages_required[0]"]);
        Assert.False(c.Alternatives["languages_required[0]"]);
        Assert.True(c.Alternatives["cloud"]);
        Assert.DoesNotContain("iac_years_required", c.Alternatives.Keys);
        Assert.DoesNotContain("devrel", c.Section.Keys);
    }

    [Fact]
    public void CheckB_stores_section_for_stack_hits()
    {
        var c = FactChecks.CheckB(SectionedB(), SectionedEvidence, truncated: false);
        Assert.Equal("preferred", c.Section["stack_hits[0]"]);
        Assert.True(c.InDescription["stack_hits[0]"]);
        Assert.False(c.PreferenceNear["stack_hits[0]"]);
        Assert.DoesNotContain("stack_hits[0]", c.Alternatives.Keys);
    }

    [Fact]
    public void CheckA_stores_section_for_clearance_and_seniority()
    {
        var a = FactFixtures.A() with
        {
            Clearance = new Fact("yes", "Active security clearance", "required", "high"),
            SeniorityFit = new Fact("staff_plus", "staff level engineer", "responsibilities", "high"),
        };
        var c = FactChecks.CheckA(a, "Requirements:\n- Active security clearance needed\n\nResponsibilities:\n- Act as a staff level engineer\n", false);
        Assert.Equal("required", c.Section["clearance"]);
        Assert.Equal("neutral", c.Section["seniority_fit"]);
        Assert.False(c.PreferenceNear["clearance"]);
        Assert.DoesNotContain("employer_type", c.Section.Keys);
    }

    [Fact]
    public void Unverified_quote_has_no_section_entry()
    {
        var c = FactChecks.CheckB(SectionedB() with { Cloud = FactFixtures.B().Cloud with { Quote = "made up words here" } }, SectionedEvidence, false);
        Assert.False(c.QuoteOk["cloud"]);
        Assert.DoesNotContain("cloud", c.Section.Keys);
        Assert.DoesNotContain("cloud", c.InDescription.Keys);
        Assert.DoesNotContain("cloud", c.PreferenceNear.Keys);
        Assert.DoesNotContain("cloud", c.Alternatives.Keys);
    }

    [Fact]
    public void Quote_only_in_title_line_is_not_in_description()
    {
        var fields = new PostingFields("Haskell Engineer", "Acme", "Remote", [], [], null, null, null, null, null, null, null, "Body text");
        var b = FactFixtures.B() with { StackHits = [new StackHitAnswer("haskell", "required", "Haskell Engineer")] };
        var c = FactChecks.CheckB(b, PostingBlock.Build(fields), truncated: false);
        Assert.True(c.QuoteOk["stack_hits[0]"]);
        Assert.False(c.InDescription["stack_hits[0]"]);
    }

    [Fact]
    public void Checks_round_trip_json_with_the_new_maps()
    {
        var c = FactChecks.CheckB(SectionedB(), SectionedEvidence, truncated: false);
        var back = CheckedFacts.FromJson(c.ToJson());
        Assert.NotNull(back);
        Assert.Equal(c.Section.OrderBy(p => p.Key, StringComparer.Ordinal), back.Section.OrderBy(p => p.Key, StringComparer.Ordinal));
        Assert.Equal(c.InDescription.OrderBy(p => p.Key, StringComparer.Ordinal), back.InDescription.OrderBy(p => p.Key, StringComparer.Ordinal));
        Assert.Equal(c.PreferenceNear.OrderBy(p => p.Key, StringComparer.Ordinal), back.PreferenceNear.OrderBy(p => p.Key, StringComparer.Ordinal));
        Assert.Equal(c.Alternatives.OrderBy(p => p.Key, StringComparer.Ordinal), back.Alternatives.OrderBy(p => p.Key, StringComparer.Ordinal));
        Assert.Contains("\"section\":{", c.ToJson());
        Assert.Contains("\"in_description\":{", c.ToJson());
        Assert.Contains("\"preference_near\":{", c.ToJson());
        Assert.Contains("\"alternatives\":{", c.ToJson());
    }

    [Fact]
    public void Quote_found_twice_takes_the_preferred_section()
    {
        const string evidence = "Requirements:\n- 3 years of Terraform\n\nNice to have:\n- 3 years of Terraform\n";
        var b = FactFixtures.B() with { IacYearsRequired = FactFixtures.B().IacYearsRequired with { Quote = "3 years of Terraform" } };
        var c = FactChecks.CheckB(b, evidence, truncated: false);
        Assert.Equal("preferred", c.Section["iac_years_required"]);
    }

    [Fact]
    public void Version_2_checks_parse_with_empty_maps()
    {
        var c = CheckedFacts.FromJson("""{"version":2,"quote_ok":{"devrel":true},"truncated":false}""");
        Assert.NotNull(c);
        Assert.Empty(c.Section);
        Assert.Empty(c.InDescription);
        Assert.Empty(c.PreferenceNear);
        Assert.Empty(c.Alternatives);
    }

    [Fact]
    public void Regex_timeout_omits_section_and_sets_preference_and_alternative_true()
    {
        var probe = TextProbe.Default with { At = (_, _) => throw new System.Text.RegularExpressions.RegexMatchTimeoutException("x", "y", TimeSpan.FromMilliseconds(100)) };
        var c = FactChecks.CheckB(SectionedB(), SectionedEvidence, truncated: false, probe);
        Assert.DoesNotContain("languages_required[0]", c.Section.Keys);
        Assert.True(c.PreferenceNear["languages_required[0]"]);
        Assert.True(c.Alternatives["languages_required[0]"]);
        Assert.True(c.Alternatives["cloud"]);
        Assert.True(c.PreferenceNear["stack_hits[0]"]);
        Assert.DoesNotContain("stack_hits[0]", c.Alternatives.Keys);
        Assert.True(c.QuoteOk["languages_required[0]"]);
    }

    [Fact]
    public void Sentence_flags_are_stored_for_iac_and_clearance()
    {
        var a = FactFixtures.NeutralA() with { Clearance = new Fact("active_required", "Active Secret clearance", "required", "high") };
        var ca = FactChecks.CheckA(a, "Active Secret clearance, or the ability to obtain one.\nOther line.\n", false);
        Assert.True(ca.SentenceFlags["clearance"]);
        Assert.False(FactChecks.CheckA(a, "Active Secret clearance. Ability to relocate.\n", false).SentenceFlags["clearance"]);

        var b = FactFixtures.NeutralB() with { IacYearsRequired = new IacFact("years_required", ["Terraform"], 5, "5+ years of Terraform", "required", "high") };
        Assert.True(FactChecks.CheckB(b, "5+ years of Terraform, e.g. modules.\n", false).SentenceFlags["iac_years_required"]);
        Assert.False(FactChecks.CheckB(b, "5+ years of Terraform in production.\nLike us on social media.\n", false).SentenceFlags["iac_years_required"]);
        var round = CheckedFacts.FromJson(ca.ToJson());
        Assert.Equal(ca.SentenceFlags, round!.SentenceFlags);
        Assert.Empty(CheckedFacts.FromJson("""{"version":3,"quote_ok":{"devrel":true},"truncated":false}""")!.SentenceFlags);
    }

    [Fact]
    public void Sentence_check_timeout_sets_true()
    {
        var probe = TextProbe.Default with
        {
            SentenceHas = (_, _, _, _) => throw new System.Text.RegularExpressions.RegexMatchTimeoutException("x", "y", TimeSpan.FromMilliseconds(100)),
        };
        var a = FactFixtures.NeutralA() with { Clearance = new Fact("active_required", "Active Secret clearance", "required", "high") };
        Assert.True(FactChecks.CheckA(a, "Active Secret clearance.\n", false, probe).SentenceFlags["clearance"]);
    }
}
