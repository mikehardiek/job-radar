using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

public sealed class RuleAgreementTests
{
    private static readonly PruneSettings Prune = new(
        PruneRules.All,
        new LanguageLists(
            [new StackItem("Fortran", ["FORTRAN 90"])],
            [new StackItem("COBOL", [])],
            [new StackItem("Ada", [])]),
        [new StackItem("ExampleCloud", ["ExCloud"]), new StackItem("OtherCloud", [])],
        [new StackItem("ExamplePlatform", ["ExPlat"]), new StackItem("SecondPlatform", [])]);

    private static RuleCandidate Cand(string rule, string subject = "", string? branch = null, string reason = "r") =>
        new(rule, reason, "screen_b", "key", "a quote here", subject, branch);

    private static VerifyChecks Ok(int? item = null, string? section = "required") => new(
        VerifyChecks.CurrentVersion, FactChecks.Version, 1, "key", "a quote here", "", null, false, item, true, true, section, false, null, false);

    private static Judgment Judge(RuleCandidate c, PruneVerifierAnswer a, VerifyChecks k) => RuleAgreement.Judge(c, a, k, Prune);

    private static LanguageVerifierItem Lang(string name, bool required = true, bool alt = false, string main = "yes", string? quote = null) =>
        new(name, required, alt, main, quote ?? "quote about " + name);

    private static LanguageVerifierAnswer Langs(params LanguageVerifierItem[] items) => new(items);

    // ---------------------------------------------------------------- shared gates

    public static TheoryData<string> Gates() => new()
    {
        "failed", "old_version", "old_text_version", "quote_not_ok", "not_same_span",
    };

    private static VerifyChecks Break(VerifyChecks k, string gate) => gate switch
    {
        "failed" => k with { ChecksFailed = true },
        "old_version" => k with { Version = VerifyChecks.CurrentVersion - 1 },
        "old_text_version" => k with { TextVersion = FactChecks.Version - 1 },
        "quote_not_ok" => k with { QuoteOk = false },
        "not_same_span" => k with { SameSpan = false },
        _ => throw new ArgumentOutOfRangeException(nameof(gate)),
    };

    [Theory]
    [MemberData(nameof(Gates))]
    public void Every_rule_with_a_broken_gate_is_unclear(string gate)
    {
        var cases = new (RuleCandidate C, PruneVerifierAnswer A, VerifyChecks K)[]
        {
            (Cand(PruneRules.Language, "Fortran", "required"), Langs(Lang("Fortran")), Ok(0)),
            (Cand(PruneRules.IacYears), new IacVerifierAnswer("Tool", 5, "yes", true, "5 years of Tool"), Ok()),
            (Cand(PruneRules.Cloud), new CloudVerifierAnswer(["ExampleCloud"], false, CloudVerifierAnswer.Core, "ExampleCloud"), Ok()),
            (Cand(PruneRules.Clearance), new ClearanceVerifierAnswer("held_required", "active clearance"), Ok()),
            (Cand(PruneRules.AgentsProduct, "Fw"), new AgentsVerifierAnswer(true, "p q", true, ["Fw"], "Fw experience"), Ok() with { ProductQuoteOk = true }),
            (Cand(PruneRules.SecurityDomain), new SecurityVerifierAnswer("yes", "required", "security work"), Ok()),
            (Cand(PruneRules.EnterprisePlatform, "ExamplePlatform"), new PlatformVerifierAnswer("ExamplePlatform", 5, true, "5 years"), Ok()),
            (Cand(PruneRules.Seniority, reason: "manager role"), new SeniorityVerifierAnswer("people_manager", "senior", "manages people"), Ok()),
            (Cand(PruneRules.Travel), new TravelVerifierAnswer(TravelVerifierAnswer.HeavyRequired, "50%", "travel 50% of the time"), Ok(section: null)),
        };
        foreach (var (c, a, k) in cases)
        {
            Assert.Equal(Judgment.Agree, Judge(c, a, k));
            // Seniority and security read the whole posting; a cloud quote on another line in a required section (as Ok() has) still agrees.
            var spanFree = c.Rule is PruneRules.Seniority or PruneRules.Cloud or PruneRules.SecurityDomain or PruneRules.Travel or PruneRules.Language;
            var expected = spanFree && gate == "not_same_span" ? Judgment.Agree : Judgment.Unclear;
            Assert.Equal(expected, Judge(c, a, Break(k, gate)));
        }
    }

    [Theory]
    [MemberData(nameof(Gates))]
    public void A_clear_disagreement_needs_every_gate_but_same_span(string gate)
    {
        var cases = new (RuleCandidate C, PruneVerifierAnswer A, VerifyChecks K)[]
        {
            (Cand(PruneRules.Language, "Fortran", "required"), Langs(Lang("Fortran", required: false)), Ok(0)),
            (Cand(PruneRules.IacYears), new IacVerifierAnswer("Tool", 5, "no", true, "5 years of Tool"), Ok()),
            (Cand(PruneRules.Cloud), new CloudVerifierAnswer(["ExampleCloud"], true, CloudVerifierAnswer.Core, "ExampleCloud or similar"), Ok()),
            (Cand(PruneRules.Clearance), new ClearanceVerifierAnswer("obtainable", "can obtain it"), Ok()),
            (Cand(PruneRules.SecurityDomain), new SecurityVerifierAnswer("no", "other", "no security"), Ok()),
            (Cand(PruneRules.EnterprisePlatform, "ExamplePlatform"), new PlatformVerifierAnswer("ExamplePlatform", 5, false, "5 years"), Ok()),
            (Cand(PruneRules.Travel), new TravelVerifierAnswer(TravelVerifierAnswer.Light, "10%", "travel up to 10%"), Ok()),
        };
        foreach (var (c, a, k) in cases)
        {
            Assert.Equal(Judgment.Disagree, Judge(c, a, k));
            var expected = gate == "not_same_span" ? Judgment.Disagree : Judgment.Unclear;
            Assert.Equal(expected, Judge(c, a, Break(k, gate)));
        }
    }

    [Fact]
    public void Not_required_quoted_on_another_bullet_disagrees()
    {
        const string evidence = "## Requirements\n- Strong Fortran experience on large systems\n- Fortran is not required for this team, any language is fine";
        var c = new RuleCandidate(PruneRules.Language, "requires Fortran", RuleCandidates.FactKindB, "languages_required[0]",
            "Strong Fortran experience on large systems", "Fortran", RuleCandidates.RequiredBranch);
        var a = Langs(new LanguageVerifierItem("Fortran", false, true, "no", "Fortran is not required for this team"));
        var k = VerifyChecks.Compute(PruneRules.Language, a, c, 1, evidence, Prune);

        Assert.True(k.QuoteOk);
        Assert.False(k.SameSpan);
        Assert.Equal(Judgment.Disagree, Judge(c, a, k));
    }

    [Fact]
    public void Seniority_ignores_same_span()
    {
        var c = Cand(PruneRules.Seniority, reason: "junior role");
        var a = new SeniorityVerifierAnswer("ic", "entry_junior", "junior engineer");

        Assert.Equal(Judgment.Agree, Judge(c, a, Ok() with { SameSpan = false }));
    }

    [Fact]
    public void An_answer_of_the_wrong_rule_is_unclear()
    {
        Assert.Equal(Judgment.Unclear, Judge(Cand(PruneRules.Cloud), new ClearanceVerifierAnswer("none", "q q"), Ok()));
    }

    // ---------------------------------------------------------------- language

    [Fact]
    public void Required_branch_agrees_when_required_without_alternative()
    {
        Assert.Equal(Judgment.Agree, Judge(Cand(PruneRules.Language, "Fortran", "required"), Langs(Lang("Fortran", main: "no")), Ok(0)));
    }

    [Fact]
    public void Primary_candidate_needs_main_language_yes()
    {
        var c = Cand(PruneRules.Language, "COBOL", "primary");

        Assert.Equal(Judgment.Agree, Judge(c, Langs(Lang("COBOL", main: "yes")), Ok(0)));
        Assert.Equal(Judgment.Disagree, Judge(c, Langs(Lang("COBOL", main: "no")), Ok(0)));
        Assert.Equal(Judgment.Unclear, Judge(c, Langs(Lang("COBOL", main: "unclear")), Ok(0)));
    }

    [Theory]
    [InlineData(false, false, "no")]
    [InlineData(true, true, "no")]
    public void Language_not_required_or_with_alternative_disagrees(bool required, bool alt, string main)
    {
        var c = Cand(PruneRules.Language, "Fortran", "required");
        Assert.Equal(Judgment.Disagree, Judge(c, Langs(Lang("Fortran", required, alt, main)), Ok(0)));
        Assert.Equal(Judgment.Disagree, Judge(c, Langs(Lang("Fortran", false)), Ok(0)));
        Assert.Equal(Judgment.Disagree, Judge(c, Langs(Lang("Fortran", true, true)), Ok(0)));
    }

    [Fact]
    public void Language_checks_use_the_item_that_names_the_subject()
    {
        // A COBOL item comes first; the checks (item 1) belong to the Fortran item, so the judgment reads that item.
        var c = Cand(PruneRules.Language, "Fortran", "required");
        var a = Langs(Lang("COBOL", required: false), Lang("Fortran"));

        Assert.Equal(Judgment.Agree, Judge(c, a, Ok(1)));
        // checks computed against item 0 are not the subject's checks
        Assert.Equal(Judgment.Unclear, Judge(c, a, Ok(0)));
    }

    [Fact]
    public void Language_answer_for_other_language_only_is_unclear()
    {
        Assert.Equal(Judgment.Unclear, Judge(Cand(PruneRules.Language, "Fortran", "required"), Langs(Lang("COBOL")), Ok(null)));
        Assert.Equal(Judgment.Unclear, Judge(Cand(PruneRules.Language, "Fortran", "required"), Langs(), Ok(null)));
    }

    [Fact]
    public void Verifier_alias_spelling_names_the_subject()
    {
        var c = Cand(PruneRules.Language, "Fortran", "required");

        Assert.Equal(Judgment.Agree, Judge(c, Langs(Lang(" fortran 90 ")), Ok(0)));
    }

    [Fact]
    public void Verifier_listing_second_required_language_disagrees_for_primary()
    {
        var c = Cand(PruneRules.Language, "COBOL", "primary");

        Assert.Equal(Judgment.Disagree, Judge(c, Langs(Lang("COBOL"), Lang("Haskell", main: "no")), Ok(0)));
        // a second required language that is on languages.required does not disagree
        Assert.Equal(Judgment.Agree, Judge(c, Langs(Lang("COBOL"), Lang("Fortran", main: "no")), Ok(0)));
        // a second language that is not required does not matter
        Assert.Equal(Judgment.Agree, Judge(c, Langs(Lang("COBOL"), Lang("Haskell", required: false, main: "no")), Ok(0)));
    }

    [Fact]
    public void Second_verifier_item_for_subject_with_alternative_disagrees()
    {
        var c = Cand(PruneRules.Language, "Fortran", "required");

        Assert.Equal(Judgment.Disagree, Judge(c, Langs(Lang("Fortran"), Lang("FORTRAN 90", alt: true)), Ok(0)));
    }

    [Fact]
    public void Second_required_language_does_not_matter_for_required_branch()
    {
        var c = Cand(PruneRules.Language, "Fortran", "required");

        Assert.Equal(Judgment.Agree, Judge(c, Langs(Lang("Fortran"), Lang("Haskell")), Ok(0)));
    }

    [Fact]
    public void Language_subject_missing_from_the_profile_is_unclear()
    {
        Assert.Equal(Judgment.Unclear, Judge(Cand(PruneRules.Language, "Ada", "required"), Langs(Lang("Ada")), Ok(0)));
    }

    // ---------------------------------------------------------------- iac_years

    [Fact]
    public void Iac_agrees_and_flips()
    {
        var c = Cand(PruneRules.IacYears);

        Assert.Equal(Judgment.Agree, Judge(c, new IacVerifierAnswer("Tool", 5, "yes", true, "5 years of Tool"), Ok()));
        Assert.Equal(Judgment.Disagree, Judge(c, new IacVerifierAnswer("Tool", null, "yes", true, "5 years of Tool"), Ok()));
        Assert.Equal(Judgment.Disagree, Judge(c, new IacVerifierAnswer("Tool", 5, "yes", false, "5 years of Tool"), Ok()));
        Assert.Equal(Judgment.Unclear, Judge(c, new IacVerifierAnswer("Tool", 5, "unclear", true, "5 years of Tool"), Ok()));
    }

    [Fact]
    public void Iac_years_not_applying_to_tool_disagrees()
    {
        Assert.Equal(Judgment.Disagree, Judge(Cand(PruneRules.IacYears), new IacVerifierAnswer("Tool", 5, "no", true, "5 years of Tool"), Ok()));
    }

    [Fact]
    public void Iac_answer_without_tool_in_quote_does_not_agree()
    {
        var c = Cand(PruneRules.IacYears);

        Assert.Equal(Judgment.Unclear, Judge(c, new IacVerifierAnswer("Tool", 5, "yes", true, "5 years of experience"), Ok()));
        Assert.Equal(Judgment.Unclear, Judge(c, new IacVerifierAnswer("", 5, "yes", true, "5 years of Tool"), Ok()));
    }

    // ---------------------------------------------------------------- cloud

    [Fact]
    public void Cloud_agrees_for_listed_clouds_by_name_or_alias()
    {
        Assert.Equal(Judgment.Agree, Judge(Cand(PruneRules.Cloud), new CloudVerifierAnswer(["ExampleCloud", " excloud "], false, CloudVerifierAnswer.Core, "ExampleCloud only"), Ok()));
    }

    [Fact]
    public void Cloud_core_quote_on_another_line_in_a_required_section_agrees()
    {
        var a = new CloudVerifierAnswer(["ExampleCloud"], false, CloudVerifierAnswer.Core, "4+ years hands-on with ExampleCloud services");
        Assert.Equal(Judgment.Agree, Judge(Cand(PruneRules.Cloud), a, Ok() with { SameSpan = false }));
    }

    [Theory]
    [InlineData("preferred", false)]
    [InlineData("neutral", false)]
    [InlineData(null, false)]
    [InlineData("required", true)]
    public void Cloud_core_quote_on_another_line_outside_a_plain_required_section_is_unclear(string? section, bool preferenceNear)
    {
        var a = new CloudVerifierAnswer(["ExampleCloud"], false, CloudVerifierAnswer.Core, "4+ years hands-on with ExampleCloud services");
        var k = Ok(section: section) with { SameSpan = false, PreferenceNear = preferenceNear };
        Assert.Equal(Judgment.Unclear, Judge(Cand(PruneRules.Cloud), a, k));
    }

    [Theory]
    [InlineData("required", false, Judgment.Agree)]
    [InlineData("neutral", false, Judgment.Agree)]
    [InlineData("unknown", false, Judgment.Agree)]
    [InlineData("preferred", false, Judgment.Unclear)]
    [InlineData(null, false, Judgment.Unclear)]
    [InlineData("required", true, Judgment.Unclear)]
    public void Required_language_quoted_on_another_line_agrees_outside_a_preferred_section(string? section, bool preferenceNear, Judgment expected)
    {
        var k = Ok(0, section) with { SameSpan = false, PreferenceNear = preferenceNear };
        Assert.Equal(expected, Judge(Cand(PruneRules.Language, "Fortran", "required"), Langs(Lang("Fortran")), k));
    }

    [Fact]
    public void Off_span_agreement_is_not_for_clearance()
    {
        var k = Ok() with { SameSpan = false };
        Assert.Equal(Judgment.Unclear, Judge(Cand(PruneRules.Clearance), new ClearanceVerifierAnswer("held_required", "active clearance"), k));
    }

    [Theory]
    [InlineData("required")]
    [InlineData("neutral")]
    public void Security_yes_on_another_line_agrees_outside_a_preferred_section(string section)
    {
        var a = new SecurityVerifierAnswer("yes", "required", "Professional experience in offensive security");
        Assert.Equal(Judgment.Agree, Judge(Cand(PruneRules.SecurityDomain), a, Ok(section: section) with { SameSpan = false }));
    }

    [Fact]
    public void Security_yes_on_another_line_in_a_preferred_section_or_near_a_preference_is_unclear()
    {
        var a = new SecurityVerifierAnswer("yes", "required", "Professional experience in offensive security");
        var c = Cand(PruneRules.SecurityDomain);
        Assert.Equal(Judgment.Unclear, Judge(c, a, Ok(section: "preferred") with { SameSpan = false }));
        Assert.Equal(Judgment.Unclear, Judge(c, a, Ok() with { SameSpan = false, PreferenceNear = true }));
    }

    [Fact]
    public void Cloud_answer_with_alternative_disagrees()
    {
        var c = Cand(PruneRules.Cloud);

        Assert.Equal(Judgment.Disagree, Judge(c, new CloudVerifierAnswer(["ExampleCloud"], true, CloudVerifierAnswer.Core, "ExampleCloud or similar"), Ok()));
        Assert.Equal(Judgment.Disagree, Judge(c, new CloudVerifierAnswer([], false, CloudVerifierAnswer.Core, "no cloud named"), Ok()));
    }

    [Fact]
    public void Cloud_core_agrees()
    {
        Assert.Equal(Judgment.Agree, Judge(Cand(PruneRules.Cloud), new CloudVerifierAnswer(["ExampleCloud"], false, CloudVerifierAnswer.Core, "deep ExampleCloud"), Ok()));
    }

    [Fact]
    public void Cloud_working_disagrees()
    {
        Assert.Equal(Judgment.Disagree, Judge(Cand(PruneRules.Cloud), new CloudVerifierAnswer(["ExampleCloud"], false, CloudVerifierAnswer.Working, "working knowledge of ExampleCloud"), Ok()));
    }

    [Fact]
    public void Cloud_basic_disagrees()
    {
        Assert.Equal(Judgment.Disagree, Judge(Cand(PruneRules.Cloud), new CloudVerifierAnswer(["ExampleCloud"], false, CloudVerifierAnswer.Basic, "exposure to ExampleCloud"), Ok()));
    }

    [Fact]
    public void Cloud_unclear_is_unclear()
    {
        Assert.Equal(Judgment.Unclear, Judge(Cand(PruneRules.Cloud), new CloudVerifierAnswer(["ExampleCloud"], false, CloudVerifierAnswer.Unclear, "ExampleCloud mentioned"), Ok()));
    }

    [Fact]
    public void Cloud_answer_naming_unlisted_cloud_disagrees()
    {
        Assert.Equal(Judgment.Disagree, Judge(Cand(PruneRules.Cloud), new CloudVerifierAnswer(["ExampleCloud", "ThirdCloud"], false, CloudVerifierAnswer.Core, "both"), Ok()));
    }

    [Fact]
    public void Cloud_verifier_quote_with_such_as_disagrees()
    {
        var a = new CloudVerifierAnswer(["ExampleCloud"], false, CloudVerifierAnswer.Core, "clouds such as ExampleCloud");

        Assert.Equal(Judgment.Disagree, Judge(Cand(PruneRules.Cloud), a, Ok() with { Alternatives = true }));
    }

    // ---------------------------------------------------------------- clearance

    [Fact]
    public void Clearance_agrees_and_flips()
    {
        var c = Cand(PruneRules.Clearance);

        Assert.Equal(Judgment.Agree, Judge(c, new ClearanceVerifierAnswer("held_required", "active clearance"), Ok()));
        Assert.Equal(Judgment.Disagree, Judge(c, new ClearanceVerifierAnswer("obtainable", "can obtain it"), Ok()));
        Assert.Equal(Judgment.Disagree, Judge(c, new ClearanceVerifierAnswer("none", "no clearance"), Ok()));
        Assert.Equal(Judgment.Unclear, Judge(c, new ClearanceVerifierAnswer("unclear", "clearance"), Ok()));
        Assert.Equal(Judgment.Unclear, Judge(c, new ClearanceVerifierAnswer("held_required", "active clearance"), Ok(section: null)));
    }

    [Fact]
    public void Clearance_held_under_preferred_heading_does_not_agree()
    {
        var a = new ClearanceVerifierAnswer("held_required", "active clearance");

        Assert.NotEqual(Judgment.Agree, Judge(Cand(PruneRules.Clearance), a, Ok(section: "preferred")));
        Assert.NotEqual(Judgment.Agree, Judge(Cand(PruneRules.Clearance), a, Ok() with { PreferenceNear = true }));
    }

    [Fact]
    public void Clearance_verifier_quote_with_obtain_disagrees()
    {
        var a = new ClearanceVerifierAnswer("held_required", "must obtain a clearance");

        Assert.Equal(Judgment.Disagree, Judge(Cand(PruneRules.Clearance), a, Ok() with { Alternatives = true }));
    }

    // ---------------------------------------------------------------- agents_product

    private static VerifyChecks AgentChecks(bool? productOk = true, string? section = "required") => Ok(section: section) with { ProductQuoteOk = productOk };

    private static AgentsVerifierAnswer Agents(bool product = true, bool required = true, string[]? frameworks = null, string quote = "Fw experience") =>
        new(product, "agents are the product", required, frameworks ?? ["Fw"], quote);

    [Fact]
    public void Agents_agrees_and_flips()
    {
        var c = Cand(PruneRules.AgentsProduct, "Fw");

        Assert.Equal(Judgment.Agree, Judge(c, Agents(), AgentChecks()));
        Assert.Equal(Judgment.Agree, Judge(c, Agents(frameworks: [" fw "]), AgentChecks()));
        Assert.Equal(Judgment.Disagree, Judge(c, Agents(product: false), AgentChecks()));
        Assert.Equal(Judgment.Disagree, Judge(c, Agents(required: false), AgentChecks()));
        Assert.Equal(Judgment.Disagree, Judge(c, Agents(frameworks: ["Other"]), AgentChecks()));
        Assert.Equal(Judgment.Unclear, Judge(c, Agents(), AgentChecks(section: null)));
        Assert.NotEqual(Judgment.Agree, Judge(c, Agents(), AgentChecks(section: "preferred")));
        Assert.NotEqual(Judgment.Agree, Judge(c, Agents(), AgentChecks() with { PreferenceNear = true }));
    }

    [Fact]
    public void Agents_answer_needs_candidate_framework_named_in_framework_quote()
    {
        Assert.Equal(Judgment.Unclear, Judge(Cand(PruneRules.AgentsProduct, "Fw"), Agents(quote: "agent experience"), AgentChecks()));
    }

    [Fact]
    public void Agents_answer_needs_both_quotes()
    {
        var c = Cand(PruneRules.AgentsProduct, "Fw");

        Assert.Equal(Judgment.Unclear, Judge(c, Agents(), AgentChecks(productOk: false)));
        Assert.Equal(Judgment.Unclear, Judge(c, Agents(), AgentChecks(productOk: null)));
        Assert.Equal(Judgment.Unclear, Judge(c, Agents(), AgentChecks() with { QuoteOk = false }));
    }

    // ---------------------------------------------------------------- security_domain

    [Fact]
    public void Security_agrees_and_flips()
    {
        var c = Cand(PruneRules.SecurityDomain);

        Assert.Equal(Judgment.Agree, Judge(c, new SecurityVerifierAnswer("yes", "required", "security work"), Ok()));
        Assert.Equal(Judgment.Disagree, Judge(c, new SecurityVerifierAnswer("no", "other", "no security"), Ok()));
        Assert.Equal(Judgment.Disagree, Judge(c, new SecurityVerifierAnswer("yes", "preferred", "security a plus"), Ok()));
        Assert.Equal(Judgment.Unclear, Judge(c, new SecurityVerifierAnswer("unsure", "other", "security"), Ok()));
        Assert.Equal(Judgment.Unclear, Judge(c, new SecurityVerifierAnswer("yes", "other", "security"), Ok()));
        Assert.Equal(Judgment.Unclear, Judge(c, new SecurityVerifierAnswer("yes", "required", "security work"), Ok(section: null)));
        Assert.NotEqual(Judgment.Agree, Judge(c, new SecurityVerifierAnswer("yes", "required", "security work"), Ok(section: "preferred")));
        Assert.NotEqual(Judgment.Agree, Judge(c, new SecurityVerifierAnswer("yes", "required", "security work"), Ok() with { PreferenceNear = true }));
    }

    // ---------------------------------------------------------------- travel

    [Theory]
    [InlineData(TravelVerifierAnswer.HeavyRequired, Judgment.Agree)]
    [InlineData(TravelVerifierAnswer.Light, Judgment.Disagree)]
    [InlineData(TravelVerifierAnswer.Optional, Judgment.Disagree)]
    [InlineData(TravelVerifierAnswer.None, Judgment.Disagree)]
    [InlineData("unclear", Judgment.Unclear)]
    public void Travel_agrees_only_on_required_heavy_travel(string travel, Judgment expected)
    {
        var c = Cand(PruneRules.Travel, reason: "requires heavy travel");

        Assert.Equal(expected, Judge(c, new TravelVerifierAnswer(travel, "", "travel as needed"), Ok()));
    }

    [Fact]
    public void Travel_reads_the_whole_posting_so_any_quote_agrees()
    {
        var c = Cand(PruneRules.Travel);

        Assert.Equal(Judgment.Agree, Judge(c, new TravelVerifierAnswer(TravelVerifierAnswer.HeavyRequired, "50%", "travel 50%"), Ok() with { SameSpan = false }));
        Assert.Equal(Judgment.Disagree, Judge(c, new TravelVerifierAnswer(TravelVerifierAnswer.Optional, "", "travel is optional"), Ok() with { SameSpan = false }));
    }

    // ---------------------------------------------------------------- enterprise_platform

    [Fact]
    public void Platform_agrees_and_flips()
    {
        var c = Cand(PruneRules.EnterprisePlatform, "ExamplePlatform");

        Assert.Equal(Judgment.Agree, Judge(c, new PlatformVerifierAnswer("ExPlat", 5, true, "5 years of ExPlat"), Ok()));
        Assert.Equal(Judgment.Agree, Judge(c, new PlatformVerifierAnswer("ExamplePlatform", null, true, "ExamplePlatform"), Ok()));   // required, no years
        Assert.Equal(Judgment.Disagree, Judge(c, new PlatformVerifierAnswer("ExamplePlatform", 5, false, "5 years"), Ok()));
    }

    [Fact]
    public void Platform_answer_for_other_listed_platform_does_not_agree()
    {
        var c = Cand(PruneRules.EnterprisePlatform, "ExamplePlatform");

        Assert.Equal(Judgment.Unclear, Judge(c, new PlatformVerifierAnswer("SecondPlatform", 5, true, "5 years"), Ok()));
        Assert.Equal(Judgment.Unclear, Judge(c, new PlatformVerifierAnswer("", 5, true, "5 years"), Ok()));
    }

    [Theory]
    [InlineData("ExamplePlatform Integration Suite")]
    [InlineData("ExPlat Lightning Components")]
    public void Platform_answer_naming_a_product_of_the_listed_platform_agrees(string platform)
    {
        var c = Cand(PruneRules.EnterprisePlatform, "ExamplePlatform");
        Assert.Equal(Judgment.Agree, Judge(c, new PlatformVerifierAnswer(platform, 10, true, "10 years"), Ok()));
    }

    [Theory]
    [InlineData("OtherSuite/ExamplePlatform")]
    [InlineData("OtherSuite or ExamplePlatform")]
    [InlineData("ExamplePlatform and OtherSuite")]
    [InlineData("ExamplePlatform, OtherSuite")]
    [InlineData("ExamplePlatform & OtherSuite")]
    [InlineData("ExamplePlatformX Suite")]
    public void Platform_answer_joining_platforms_or_only_sharing_letters_is_unclear(string platform)
    {
        var c = Cand(PruneRules.EnterprisePlatform, "ExamplePlatform");
        Assert.Equal(Judgment.Unclear, Judge(c, new PlatformVerifierAnswer(platform, 8, true, "8 years"), Ok()));
    }

    [Fact]
    public void Platform_verifier_quote_with_or_similar_disagrees()
    {
        var a = new PlatformVerifierAnswer("ExamplePlatform", 5, true, "5 years of ExamplePlatform or similar");

        Assert.Equal(Judgment.Disagree, Judge(Cand(PruneRules.EnterprisePlatform, "ExamplePlatform"), a, Ok() with { Alternatives = true }));
    }

    // ---------------------------------------------------------------- seniority

    [Fact]
    public void Seniority_manager_candidate()
    {
        var c = Cand(PruneRules.Seniority, reason: "manager role");

        Assert.Equal(Judgment.Agree, Judge(c, new SeniorityVerifierAnswer("people_manager", "senior", "manages"), Ok()));
        Assert.Equal(Judgment.Unclear, Judge(c, new SeniorityVerifierAnswer("unclear", "senior", "lead"), Ok()));
    }

    [Theory]
    [InlineData("ic")]
    [InlineData("coding_lead")]
    public void Seniority_coding_lead_disagrees_with_manager_candidate(string track)
    {
        var c = Cand(PruneRules.Seniority, reason: "manager role");

        Assert.Equal(Judgment.Disagree, Judge(c, new SeniorityVerifierAnswer(track, "senior", "writes code"), Ok()));
    }

    [Theory]
    [InlineData("mid")]
    [InlineData("senior")]
    [InlineData("staff_plus")]
    public void Seniority_mid_level_disagrees_with_junior_candidate(string level)
    {
        var c = Cand(PruneRules.Seniority, reason: "junior role");

        Assert.Equal(Judgment.Disagree, Judge(c, new SeniorityVerifierAnswer("ic", level, "3 years"), Ok()));
        Assert.Equal(Judgment.Agree, Judge(c, new SeniorityVerifierAnswer("ic", "entry_junior", "entry level"), Ok()));
        Assert.Equal(Judgment.Unclear, Judge(c, new SeniorityVerifierAnswer("ic", "unclear", "engineer"), Ok()));
    }

    [Fact]
    public void Keep_cloud_named_disagrees_even_when_core()
    {
        var a = new CloudVerifierAnswer(["ExampleCloud"], false, CloudVerifierAnswer.Core, "deep ExampleCloud");
        Assert.Equal(Judgment.Disagree, Judge(Cand(PruneRules.Cloud), a, Ok() with { KeepCloudNamed = true }));
    }

    [Fact]
    public void Old_cloud_row_is_not_agree()
    {
        var a = new CloudVerifierAnswer(["ExampleCloud"], false, CloudVerifierAnswer.Core, "deep ExampleCloud");
        Assert.Equal(Judgment.Unclear, Judge(Cand(PruneRules.Cloud), a, Ok() with { Version = 1 }));
    }

    [Fact]
    public void Cloud_checks_made_under_another_keep_list_are_unclear()
    {
        var a = new CloudVerifierAnswer(["ExampleCloud"], false, CloudVerifierAnswer.Core, "deep ExampleCloud");
        var changed = Prune with { CloudsKeepWhenNamed = [new StackItem("ThirdCloud", [])] };
        Assert.Equal(Judgment.Agree, RuleAgreement.Judge(Cand(PruneRules.Cloud), a, Ok(), Prune));
        Assert.Equal(Judgment.Unclear, RuleAgreement.Judge(Cand(PruneRules.Cloud), a, Ok(), changed));
        Assert.Equal(Judgment.Agree, RuleAgreement.Judge(Cand(PruneRules.Cloud), a, Ok() with { KeepKey = changed.KeepCloudsKey }, changed));
    }

    // ---------------------------------------------------------------- location and salary

    private static readonly Profile Fixture = TestProfiles.LoadFixture();   // metro Minneapolis and Saint Paul, home state MN, floor 120000
    private static readonly RuleLimits Limits = new(Fixture.Metro, Fixture.Salary);

    private static RuleCandidate LocCand() => new(PruneRules.Location, "location not eligible", "screen_a", "location_options", "q", "", null);
    private static RuleCandidate PayCand(string subject = "below") =>
        new(PruneRules.Salary, subject == "below" ? "pay below floor" : "pay above max bottom", "screen_a", "salary[0]", "q", subject, null);

    private static LocationOption Arr(string kind, params string[] places) => new(kind, places, null, [], [], "a quote");
    private static SalaryFact Rng(double min, double max, string period = "year", string kind = "base", params string[] places) =>
        new(min, max, "USD", period, kind, places, "a quote here");

    private static Judgment JudgeL(PruneVerifierAnswer a, VerifyChecks? k = null, RuleLimits? limits = null) =>
        RuleAgreement.Judge(LocCand(), a, k ?? Ok(section: null), Prune, limits ?? Limits);

    private static Judgment JudgeS(PruneVerifierAnswer a, string subject = "below", VerifyChecks? k = null, RuleLimits? limits = null) =>
        RuleAgreement.Judge(PayCand(subject), a, k ?? Ok(section: null), Prune, limits ?? Limits);

    [Fact]
    public void Location_all_ineligible_agrees() =>
        Assert.Equal(Judgment.Agree, JudgeL(new LocationVerifierAnswer([Arr("onsite", "Austin, TX"), Arr("hybrid", "New York, NY")])));

    [Fact]
    public void Verifier_named_other_state_remote_agrees()
    {
        var a = new LocationVerifierAnswer([new LocationOption("remote", [], null, [], [], "Location: Remote - TX")]);
        Assert.Equal(Judgment.Agree, JudgeL(a, limits: Limits with { RemoteTerms = Fixture.Remote.LocationTerms }));
        // Without the remote terms the quote is not read: remote with no states is eligible, as before.
        Assert.Equal(Judgment.Disagree, JudgeL(a));
    }

    [Fact]
    public void Location_any_remote_us_disagrees() =>
        Assert.Equal(Judgment.Disagree, JudgeL(new LocationVerifierAnswer([Arr("onsite", "Austin, TX"), new("remote", [], "US", [], [], "or remote")])));

    [Fact]
    public void Location_home_metro_arrangement_disagrees() =>
        Assert.Equal(Judgment.Disagree, JudgeL(new LocationVerifierAnswer([Arr("onsite", "Austin, TX"), Arr("hybrid", "Saint Paul, MN")])));

    [Fact]
    public void Location_cannot_tell_arrangement_is_unclear()
    {
        Assert.Equal(Judgment.Unclear, JudgeL(new LocationVerifierAnswer([Arr("onsite", "Austin, TX"), Arr("unknown")])));
        Assert.Equal(Judgment.Unclear, JudgeL(new LocationVerifierAnswer([Arr("onsite", "Bloomington")])));
    }

    [Fact]
    public void Location_unverified_quote_is_unclear() =>
        Assert.Equal(Judgment.Unclear, JudgeL(new LocationVerifierAnswer([Arr("onsite", "Austin, TX")]), Ok(section: null) with { QuoteOk = false }));

    [Fact]
    public void Location_empty_list_is_unclear() =>
        Assert.Equal(Judgment.Unclear, JudgeL(new LocationVerifierAnswer([])));

    [Fact]
    public void Location_ignores_same_span() =>
        Assert.Equal(Judgment.Agree, JudgeL(new LocationVerifierAnswer([Arr("onsite", "Austin, TX")]), Ok(section: null) with { SameSpan = false }));

    [Fact]
    public void Location_without_limits_is_unclear()
    {
        var a = new LocationVerifierAnswer([Arr("onsite", "Austin, TX")]);
        Assert.Equal(Judgment.Unclear, RuleAgreement.Judge(LocCand(), a, Ok(section: null), Prune));
        Assert.Equal(Judgment.Unclear, RuleAgreement.Judge(PayCand(), new SalaryVerifierAnswer([Rng(95_000, 115_000)]), Ok(section: null), Prune));
    }

    [Fact]
    public void Salary_same_side_agrees()
    {
        Assert.Equal(Judgment.Agree, JudgeS(new SalaryVerifierAnswer([Rng(95_000, 115_000)])));
        Assert.Equal(Judgment.Agree, JudgeS(new SalaryVerifierAnswer([Rng(150_000, 190_000, places: "New York"), Rng(95_000, 115_000, places: "Minneapolis")])));
        Assert.Equal(Judgment.Agree, JudgeS(new SalaryVerifierAnswer([Rng(95_000, 115_000)]), k: Ok(section: null) with { SameSpan = false }));
    }

    [Fact]
    public void Salary_other_side_disagrees()
    {
        Assert.Equal(Judgment.Disagree, JudgeS(new SalaryVerifierAnswer([Rng(125_000, 150_000)])));
        var withMax = Limits with { Salary = Fixture.Salary with { MaxBottomUsd = 280_000 } };
        Assert.Equal(Judgment.Disagree, JudgeS(new SalaryVerifierAnswer([Rng(200_500, 260_000)]), "above", limits: withMax));
        Assert.Equal(Judgment.Agree, JudgeS(new SalaryVerifierAnswer([Rng(280_000, 320_000)]), "above", limits: withMax));
    }

    [Fact]
    public void Salary_ote_at_candidate_places_disagrees()
    {
        Assert.Equal(Judgment.Disagree, JudgeS(new SalaryVerifierAnswer([Rng(95_000, 115_000, kind: "ote")])));
        Assert.Equal(Judgment.Disagree,
            JudgeS(new SalaryVerifierAnswer([Rng(150_000, 190_000, places: "New York"), Rng(95_000, 115_000, kind: "ote", places: "Minneapolis")])));
    }

    [Fact]
    public void Salary_lone_range_does_not_agree_for_multiple_basis_candidate()
    {
        var multiple = Limits with { PayBasis = "multiple" };
        Assert.Equal(Judgment.Unclear, JudgeS(new SalaryVerifierAnswer([Rng(95_000, 115_000)]), limits: multiple));
        Assert.Equal(Judgment.Agree,
            JudgeS(new SalaryVerifierAnswer([Rng(150_000, 190_000, places: "New York"), Rng(95_000, 115_000, places: "Minneapolis")]), limits: multiple));
    }

    [Fact]
    public void Salary_hourly_is_multiplied()
    {
        Assert.Equal(Judgment.Agree, JudgeS(new SalaryVerifierAnswer([Rng(50, 55, period: "hour")])));
        Assert.Equal(Judgment.Disagree, JudgeS(new SalaryVerifierAnswer([Rng(70, 80, period: "hour")])));
    }

    [Fact]
    public void Salary_ranges_that_cannot_be_told_apart_are_judged_on_their_full_span()
    {
        Assert.Equal(Judgment.Disagree, JudgeS(new SalaryVerifierAnswer([Rng(95_000, 115_000, kind: "level"), Rng(120_000, 140_000, kind: "level")])));
        Assert.Equal(Judgment.Agree, JudgeS(new SalaryVerifierAnswer([Rng(80_000, 95_000, kind: "level"), Rng(100_000, 115_000, kind: "level")])));
    }

    [Fact]
    public void Salary_unclear_local_is_unclear()
    {
        Assert.Equal(Judgment.Unclear, JudgeS(new SalaryVerifierAnswer([Rng(8_000, 9_000, period: "unknown")])));
        Assert.Equal(Judgment.Unclear, JudgeS(new SalaryVerifierAnswer([])));
    }

    [Fact]
    public void Salary_an_open_end_reads_as_its_one_figure_but_up_to_never_proves_a_high_bottom()
    {
        Assert.Equal(Judgment.Agree, JudgeS(new SalaryVerifierAnswer([new SalaryFact(95_000, null, "USD", "year", "base", [], "a quote here")])));
        Assert.Equal(Judgment.Agree, JudgeS(new SalaryVerifierAnswer([new SalaryFact(null, 95_000, "USD", "year", "base", [], "a quote here")])));
        var high = Limits with { Salary = Limits.Salary with { MaxBottomUsd = 200_000 } };
        Assert.Equal(Judgment.Unclear,
            JudgeS(new SalaryVerifierAnswer([new SalaryFact(null, 300_000, "USD", "year", "base", [], "a quote here")]), "above", limits: high));
    }

    [Fact]
    public void Salary_above_candidate_needs_max_bottom() =>
        Assert.Equal(Judgment.Unclear, JudgeS(new SalaryVerifierAnswer([Rng(280_000, 320_000)]), "above"));

    // ---------------------------------------------------------------- further cases

    [Fact]
    public void Location_or_salary_timeout_is_unclear()
    {
        OptionClass Throwing(LocationOption o, MetroSettings m) => throw new System.Text.RegularExpressions.RegexMatchTimeoutException();
        IReadOnlyList<JobRadar.Core.Pay.PayItem> ThrowingPay(IReadOnlyList<SalaryFact> s) => throw new System.Text.RegularExpressions.RegexMatchTimeoutException();
        Assert.Equal(Judgment.Unclear, RuleAgreement.Judge(LocCand(), new LocationVerifierAnswer([Arr("onsite", "Austin, TX")]), Ok(section: null), Prune, Limits,
            Throwing, ThrowingPay));
        Assert.Equal(Judgment.Unclear, RuleAgreement.Judge(PayCand(), new SalaryVerifierAnswer([Rng(95_000, 115_000)]), Ok(section: null), Prune, Limits,
            Throwing, ThrowingPay));
    }

    [Fact]
    public void Salary_single_figure_is_the_pay() =>
        Assert.Equal(Judgment.Agree, JudgeS(new SalaryVerifierAnswer([Rng(115_000, 115_000)])));

    [Fact]
    public void Salary_one_stated_figure_with_no_period_is_a_yearly_pay() =>
        Assert.Equal(Judgment.Agree, JudgeS(new SalaryVerifierAnswer([Rng(115_000, 115_000) with { Max = null, Period = "unknown" }])));

    [Fact]
    public void Salary_a_small_figure_with_no_period_stays_unclear() =>
        Assert.Equal(Judgment.Unclear, JudgeS(new SalaryVerifierAnswer([Rng(55, 55) with { Max = null, Period = "unknown" }])));

    [Fact]
    public void Salary_not_usd_agrees_only_on_pay_in_another_currency()
    {
        var limits = Limits with { Salary = Limits.Salary with { RemoveNonUsd = true } };
        var eur = new SalaryFact(60_000, 70_000, "EUR", "year", "base", [], "a quote here");
        Assert.Equal(Judgment.Agree, JudgeS(new SalaryVerifierAnswer([eur]), "not_usd", limits: limits));
        Assert.Equal(Judgment.Disagree, JudgeS(new SalaryVerifierAnswer([eur, Rng(120_000, 150_000)]), "not_usd", limits: limits));
        Assert.Equal(Judgment.Disagree, JudgeS(new SalaryVerifierAnswer([Rng(120_000, 150_000)]), "not_usd", limits: limits));
    }

    // ---------------------------------------------------------------- years of a language the person does not know

    private static readonly PruneSettings KnownPrune = Prune with { Languages = Prune.Languages with { Known = [new StackItem("Haskell", [])] } };

    [Fact]
    public void Years_branch_agrees_when_the_second_check_finds_it_required()
    {
        var c = Cand(PruneRules.Language, "Swift", RuleCandidates.YearsBranch);
        Assert.Equal(Judgment.Agree, RuleAgreement.Judge(c, Langs(Lang("Haskell"), Lang("swift")), Ok(1), KnownPrune));
        Assert.Equal(Judgment.Agree, RuleAgreement.Judge(c, Langs(Lang("Swift/Objective-C")), Ok(0), KnownPrune));
        Assert.Equal(Judgment.Disagree, RuleAgreement.Judge(c, Langs(Lang("Swift", required: false)), Ok(0), KnownPrune));
        Assert.Equal(Judgment.Disagree, RuleAgreement.Judge(c, Langs(Lang("Swift", alt: true, quote: "Swift or Haskell")), Ok(0), KnownPrune));
        Assert.Equal(Judgment.Disagree, RuleAgreement.Judge(c, Langs(Lang("Swift", alt: true, quote: "Swift or a similar language")), Ok(0), KnownPrune));
        // Options the person does not know are no way out, whatever the second check says of "required".
        Assert.Equal(Judgment.Agree, RuleAgreement.Judge(c, Langs(Lang("Swift", alt: true, quote: "Swift or Kotlin")), Ok(0), KnownPrune));
        Assert.Equal(Judgment.Agree, RuleAgreement.Judge(c, Langs(Lang("Swift", required: false, alt: true, quote: "Swift or Kotlin")), Ok(0), KnownPrune));
        Assert.Equal(Judgment.Unclear, RuleAgreement.Judge(c, Langs(Lang("Haskell")), Ok(0), KnownPrune));
        Assert.Equal(Judgment.Disagree, RuleAgreement.Judge(Cand(PruneRules.Language, "Haskell", RuleCandidates.YearsBranch),
            Langs(Lang("Haskell")), Ok(0), KnownPrune));
    }
}
