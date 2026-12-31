using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

public sealed class VerifyChecksTests
{
    private static VerifyChecks Sample() => new(
        VerifyChecks.CurrentVersion, FactChecks.Version, 42, "languages_required[1]", "must know fortran", "Fortran", "primary",
        false, 0, true, true, "required", false, null, true);

    [Fact]
    public void Checks_round_trip_through_json()
    {
        var s = Sample();
        Assert.Equal(s, VerifyChecks.FromJson(s.ToJson()));

        var withNulls = s with { Branch = null, Item = null, Section = null, ProductQuoteOk = true };
        Assert.Equal(withNulls, VerifyChecks.FromJson(withNulls.ToJson()));
    }

    [Fact]
    public void Json_has_the_stored_field_names()
    {
        var json = Sample().ToJson();
        foreach (var name in new[]
        {
            "version", "text_version", "against_id", "candidate_key", "candidate_quote", "subject", "branch", "checks_failed",
            "item", "quote_ok", "same_span", "section", "preference_near", "product_quote_ok", "alternatives", "keep_cloud_named",
        })
        {
            Assert.Contains($"\"{name}\":", json);
        }
        Assert.Equal(2, VerifyChecks.CurrentVersion);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"version":1,"text_version":3}""")]
    public void Unreadable_verify_checks_parse_as_null(string json) => Assert.Null(VerifyChecks.FromJson(json));

    [Fact]
    public void Null_text_and_a_missing_field_parse_as_null()
    {
        Assert.Null(VerifyChecks.FromJson(null));
        var node = System.Text.Json.Nodes.JsonNode.Parse(Sample().ToJson())!.AsObject();
        node.Remove("alternatives");
        Assert.Null(VerifyChecks.FromJson(node.ToJsonString()));
    }

    // ---------------------------------------------------------------- Compute

    private const string Evidence =
        "Requirements:\n- Five years of Terraform experience required\n- Must know Fortran well\n- Active security clearance required\n"
        + "- Experience with ExampleCloud or other clouds\n- Agent framework ExampleKit knowledge\n- Security specialist background required\n"
        + "- Three years of ExamplePlatform administration\n- This is a people manager role\n- Active clearance, ability to obtain one\n"
        + "Nice to have:\n- Python is a plus\n";

    private static readonly PruneSettings Prune = new(
        PruneRules.All,
        new LanguageLists([new StackItem("Fortran", ["FORTRAN 90"])], [new StackItem("COBOL", [])], [new StackItem("Ada", [])]),
        [new StackItem("ExampleCloud", ["ExCloud"])],
        [new StackItem("ExamplePlatform", ["ExPlat"])]);

    private static RuleCandidate Cand(string rule, string quote, string subject = "", string? branch = null) =>
        new(rule, "reason", "screen_b", "key[3]", QuoteCheck.Normalize(quote), subject, branch);

    private static VerifyChecks Compute(string rule, PruneVerifierAnswer? a, RuleCandidate c) =>
        VerifyChecks.Compute(rule, a, c, 77, Evidence, Prune);

    private static void AssertCandidatePart(VerifyChecks k, RuleCandidate c)
    {
        Assert.Equal((VerifyChecks.CurrentVersion, FactChecks.Version, 77L), (k.Version, k.TextVersion, k.AgainstId));
        Assert.Equal((c.CandidateKey, c.Quote, c.Subject, c.Branch), (k.CandidateKey, k.CandidateQuote, k.Subject, k.Branch));
    }

    [Fact]
    public void Compute_fills_every_field_for_language()
    {
        var c = Cand("language", "Must know Fortran well", "Fortran", "required");
        var a = new LanguageVerifierAnswer([
            new LanguageVerifierItem("Python", true, false, "no", "Python is a plus"),
            new LanguageVerifierItem("fortran", true, false, "yes", "Must know Fortran well")]);
        var k = Compute("language", a, c);
        AssertCandidatePart(k, c);
        Assert.False(k.ChecksFailed);
        Assert.Equal(1, k.Item);
        Assert.True(k.QuoteOk);
        Assert.True(k.SameSpan);
        Assert.Equal("required", k.Section);
        Assert.False(k.PreferenceNear);
        Assert.Null(k.ProductQuoteOk);
        Assert.False(k.Alternatives);
    }

    [Fact]
    public void Language_with_no_item_naming_the_subject_has_no_item_and_fails_quote_and_span()
    {
        var c = Cand("language", "Must know Fortran well", "Fortran", "required");
        var a = new LanguageVerifierAnswer([new LanguageVerifierItem("Python", true, false, "no", "Python is a plus")]);
        var k = Compute("language", a, c);
        Assert.Null(k.Item);
        Assert.False(k.QuoteOk);
        Assert.False(k.SameSpan);
        Assert.Null(k.Section);
    }

    [Fact]
    public void Primary_branch_language_is_matched_against_the_primary_list()
    {
        var c = Cand("language", "Must know Fortran well", "COBOL", "primary");
        var a = new LanguageVerifierAnswer([new LanguageVerifierItem("COBOL", true, false, "yes", "Must know Fortran well")]);
        Assert.Equal(0, Compute("language", a, c).Item);
        var other = Cand("language", "Must know Fortran well", "Fortran", "primary");
        Assert.Null(Compute("language", new LanguageVerifierAnswer([new LanguageVerifierItem("Fortran", true, false, "yes", "Must know Fortran well")]), other).Item);
    }

    [Fact]
    public void Compute_fills_every_field_for_iac_years()
    {
        var c = Cand("iac_years", "Five years of Terraform experience required");
        var k = Compute("iac_years", new IacVerifierAnswer("Terraform", 5, "yes", true, "Five years of Terraform experience"), c);
        AssertCandidatePart(k, c);
        Assert.Equal((null, true, true, "required", false, null, false), (k.Item, k.QuoteOk, k.SameSpan, k.Section, k.PreferenceNear, k.ProductQuoteOk, k.Alternatives));
    }

    [Fact]
    public void Compute_fills_every_field_for_cloud_and_sets_alternatives()
    {
        var c = Cand("cloud", "Experience with ExampleCloud or other clouds", "ExampleCloud");
        var k = Compute("cloud", new CloudVerifierAnswer(["ExampleCloud"], false, CloudVerifierAnswer.Core, "Experience with ExampleCloud or other clouds"), c);
        AssertCandidatePart(k, c);
        Assert.True(k.QuoteOk);
        Assert.True(k.SameSpan);
        Assert.Equal("required", k.Section);
        Assert.True(k.Alternatives);
    }

    [Fact]
    public void Platform_alternatives_are_false_without_alternative_words()
    {
        var c = Cand("enterprise_platform", "Three years of ExamplePlatform administration", "ExamplePlatform");
        var k = Compute("enterprise_platform", new PlatformVerifierAnswer("ExamplePlatform", 3, true, "Three years of ExamplePlatform"), c);
        AssertCandidatePart(k, c);
        Assert.Equal((true, true, "required", false), (k.QuoteOk, k.SameSpan, k.Section, k.Alternatives));
    }

    [Fact]
    public void Clearance_alternatives_mean_an_obtain_word_in_the_quote_sentence()
    {
        var c = Cand("clearance", "Active security clearance required");
        var held = Compute("clearance", new ClearanceVerifierAnswer("held_required", "Active security clearance required"), c);
        Assert.False(held.Alternatives);
        Assert.True(held.SameSpan);
        var obtain = Compute("clearance", new ClearanceVerifierAnswer("held_required", "Active clearance, ability to obtain one"), c);
        Assert.True(obtain.QuoteOk);
        Assert.True(obtain.Alternatives);
        Assert.False(obtain.SameSpan);
    }

    [Fact]
    public void Compute_fills_every_field_for_agents_product()
    {
        var c = Cand("agents_product", "Agent framework ExampleKit knowledge", "ExampleKit");
        var a = new AgentsVerifierAnswer(true, "Experience with ExampleCloud or other clouds", true, ["ExampleKit"], "Agent framework ExampleKit knowledge");
        var k = Compute("agents_product", a, c);
        AssertCandidatePart(k, c);
        Assert.Equal((true, true, "required", true), (k.QuoteOk, k.SameSpan, k.Section, k.ProductQuoteOk));
        var bad = Compute("agents_product", a with { ProductQuote = "text that is not there" }, c);
        Assert.Equal(false, bad.ProductQuoteOk);
        Assert.True(bad.QuoteOk);
    }

    [Fact]
    public void Compute_fills_every_field_for_security_and_seniority()
    {
        var sec = Cand("security_domain", "Security specialist background required");
        var ks = Compute("security_domain", new SecurityVerifierAnswer("yes", "required", "Security specialist background required"), sec);
        Assert.Equal((true, true, "required", false, null), (ks.QuoteOk, ks.SameSpan, ks.Section, ks.Alternatives, ks.ProductQuoteOk));
        var sen = Cand("seniority", "This is a people manager role");
        var kn = Compute("seniority", new SeniorityVerifierAnswer("people_manager", "mid", "This is a people manager role"), sen);
        AssertCandidatePart(kn, sen);
        Assert.Equal((true, true, "required"), (kn.QuoteOk, kn.SameSpan, kn.Section));
    }

    [Fact]
    public void Preferred_quote_reports_a_preferred_section_and_inline_preference()
    {
        var c = Cand("security_domain", "Python is a plus");
        var k = Compute("security_domain", new SecurityVerifierAnswer("yes", "required", "Python is a plus"), c);
        Assert.Equal("preferred", k.Section);
        Assert.True(k.PreferenceNear);
    }

    [Fact]
    public void Quote_not_in_the_posting_and_one_word_quote_fail_quote_ok()
    {
        var c = Cand("security_domain", "Security specialist background required");
        var missing = Compute("security_domain", new SecurityVerifierAnswer("yes", "required", "invented words appear here"), c);
        Assert.Equal((false, false, null), (missing.QuoteOk, missing.SameSpan, missing.Section));
        var oneWord = Compute("security_domain", new SecurityVerifierAnswer("yes", "required", "Security"), c);
        Assert.False(oneWord.QuoteOk);
        var twoWords = Compute("security_domain", new SecurityVerifierAnswer("yes", "required", "Security specialist"), c);
        Assert.True(twoWords.QuoteOk);
    }

    [Fact]
    public void Null_answer_gives_the_candidate_part_with_quote_not_ok_and_checks_not_failed()
    {
        var c = Cand("cloud", "Experience with ExampleCloud or other clouds", "ExampleCloud");
        var k = Compute("cloud", null, c);
        AssertCandidatePart(k, c);
        Assert.Equal((false, false, false, null, false, false), (k.ChecksFailed, k.QuoteOk, k.SameSpan, k.Section, k.PreferenceNear, k.Alternatives));
    }

    [Fact]
    public void Candidate_part_alone_marks_checks_failed()
    {
        var c = Cand("cloud", "Experience with ExampleCloud", "ExampleCloud", null);
        var k = VerifyChecks.CandidateOnly(c, 77, checksFailed: true);
        AssertCandidatePart(k, c);
        Assert.Equal((true, false, false, null, false, null, false), (k.ChecksFailed, k.QuoteOk, k.SameSpan, k.Section, k.PreferenceNear, k.ProductQuoteOk, k.Alternatives));
        Assert.False(VerifyChecks.CandidateOnly(c, 77, checksFailed: false).ChecksFailed);
    }

    // ---------------------------------------------------------------- keep-clouds

    private static readonly string KeepEvidence = Lines(
        "[ATS fields]", "location: OtherCloud City", "", "[Description]", "Requirements:", "- Deep ExampleCloud expertise required");

    private static string Lines(params string[] lines) => string.Concat(lines.Select(l => l + "\n"));

    private static readonly PruneSettings KeepPrune = Prune with
    {
        CloudsKeepWhenNamed = [new StackItem("OtherCloud", ["Other Cloud Services"])],
    };

    private static readonly CloudVerifierAnswer CoreAnswer =
        new(["ExampleCloud"], false, CloudVerifierAnswer.Core, "Deep ExampleCloud expertise required");

    private static VerifyChecks KeepCompute(string evidence, string rule = "cloud", PruneVerifierAnswer? a = null) =>
        VerifyChecks.Compute(rule, a ?? CoreAnswer, Cand(rule, "Deep ExampleCloud expertise required", "ExampleCloud"), 77, evidence, KeepPrune);

    [Fact]
    public void Keep_cloud_in_description_sets_flag()
    {
        Assert.True(KeepCompute(KeepEvidence + Lines("- OtherCloud is fine too")).KeepCloudNamed);
    }

    [Fact]
    public void Keep_cloud_alias_sets_flag()
    {
        Assert.True(KeepCompute(KeepEvidence + Lines("- We also run on other cloud services")).KeepCloudNamed);
    }

    [Fact]
    public void Keep_cloud_in_header_only_does_not_count()
    {
        Assert.False(KeepCompute(KeepEvidence).KeepCloudNamed);
    }

    [Fact]
    public void Keep_cloud_inside_word_does_not_count()
    {
        Assert.False(KeepCompute(KeepEvidence + Lines("- OtherCloudy tools")).KeepCloudNamed);
    }

    [Fact]
    public void Keep_check_timeout_keeps_job()
    {
        var k = VerifyChecks.Compute("cloud", CoreAnswer, Cand("cloud", "Deep ExampleCloud expertise required", "ExampleCloud"), 77,
            KeepEvidence, KeepPrune, (_, _) => throw new System.Text.RegularExpressions.RegexMatchTimeoutException());
        Assert.True(k.KeepCloudNamed);
    }

    [Fact]
    public void Compute_stores_the_keep_list_key_for_every_rule()
    {
        Assert.Equal(KeepPrune.KeepCloudsKey, KeepCompute(KeepEvidence).KeepKey);
        var a = new PlatformVerifierAnswer("ExamplePlatform", 5, true, "Deep ExampleCloud expertise required");
        Assert.Equal(KeepPrune.KeepCloudsKey, KeepCompute(KeepEvidence, "enterprise_platform", a).KeepKey);
        var s = Sample() with { KeepKey = "0123456789abcdef" };
        Assert.Equal(s, VerifyChecks.FromJson(s.ToJson()));
    }

    [Fact]
    public void Keep_flag_false_for_other_rules()
    {
        var a = new PlatformVerifierAnswer("ExamplePlatform", 5, true, "Deep ExampleCloud expertise required");
        Assert.False(KeepCompute(KeepEvidence + Lines("- OtherCloud is fine too"), "enterprise_platform", a).KeepCloudNamed);
    }

    [Fact]
    public void Keep_flag_round_trips_and_version_1_json_parses_with_keep_false()
    {
        var s = Sample() with { KeepCloudNamed = true };
        Assert.Equal(s, VerifyChecks.FromJson(s.ToJson()));

        var node = System.Text.Json.Nodes.JsonNode.Parse(Sample().ToJson())!.AsObject();
        node.Remove("keep_cloud_named");
        node["version"] = 1;
        var old = VerifyChecks.FromJson(node.ToJsonString());
        Assert.NotNull(old);
        Assert.False(old.KeepCloudNamed);
        Assert.False(old.IsCurrent);
    }

    [Fact]
    public void Version_2_json_without_keep_field_is_unreadable()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(Sample().ToJson())!.AsObject();
        node.Remove("keep_cloud_named");
        Assert.Null(VerifyChecks.FromJson(node.ToJsonString()));
    }

    // ---------------------------------------------------------------- location and salary

    private const string PayEvidence =
        "[ATS fields]\nTitle: Engineer\nCompany: Example Co\nLocation: Austin, TX\nSalary: 95000 to 115000 USD per year\n\n[Description]\n"
        + "This role is on site in Austin.\nThe base salary range is $95,000 to $115,000.\n";

    private static RuleCandidate LocCand() => new(PruneRules.Location, "location not eligible", "screen_a", "location_options", "on site in austin", "", null);
    private static RuleCandidate PayCand() => new(PruneRules.Salary, "pay below floor", "screen_a", "salary[0]", "the base salary range", "below", null);

    private static LocationOption Arr(string quote) => new("onsite", ["Austin, TX"], null, [], [], quote);
    private static SalaryFact Rng(string quote) => new(95_000, 115_000, "USD", "year", "base", [], quote);

    [Fact]
    public void Compute_quote_ok_needs_every_item_verified()
    {
        var loc = VerifyChecks.Compute(PruneRules.Location, new LocationVerifierAnswer([Arr("on site in Austin"), Arr("Austin")]), LocCand(), 77, PayEvidence, Prune);
        Assert.True(loc.QuoteOk);
        Assert.Equal(((int?)null, true, (string?)null, false), (loc.Item, loc.SameSpan, loc.Section, loc.PreferenceNear));
        Assert.False(VerifyChecks.Compute(PruneRules.Location, new LocationVerifierAnswer([Arr("on site in Austin"), Arr("in Denver")]), LocCand(), 77, PayEvidence, Prune).QuoteOk);
        Assert.False(VerifyChecks.Compute(PruneRules.Location, new LocationVerifierAnswer([]), LocCand(), 77, PayEvidence, Prune).QuoteOk);

        var pay = VerifyChecks.Compute(PruneRules.Salary, new SalaryVerifierAnswer([Rng("base salary range is $95,000 to $115,000"), Rng("95000 to 115000 USD")]), PayCand(), 77, PayEvidence, Prune);
        Assert.True(pay.QuoteOk);
        Assert.Equal(((int?)null, true, (string?)null, false), (pay.Item, pay.SameSpan, pay.Section, pay.PreferenceNear));
        // Salary quotes need two words.
        Assert.False(VerifyChecks.Compute(PruneRules.Salary, new SalaryVerifierAnswer([Rng("base")]), PayCand(), 77, PayEvidence, Prune).QuoteOk);
        Assert.False(VerifyChecks.Compute(PruneRules.Salary, new SalaryVerifierAnswer([]), PayCand(), 77, PayEvidence, Prune).QuoteOk);
    }

    [Fact]
    public void Compute_keeps_verify_json_shape()
    {
        Assert.Equal(2, VerifyChecks.CurrentVersion);
        var k = VerifyChecks.Compute(PruneRules.Location, new LocationVerifierAnswer([Arr("on site in Austin")]), LocCand(), 77, PayEvidence, Prune);
        Assert.Equal(k, VerifyChecks.FromJson(k.ToJson()));
        AssertCandidatePart(k, LocCand());
    }
}
