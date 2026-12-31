using JobRadar.Core.Profiles;
using JobRadar.Core.Salary;
using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

public sealed class RuleCandidatesTests
{
    private static readonly StackSettings Stack = new([new StackItem("Kubernetes", ["k8s"]), new StackItem("Haskell", [])]);

    private static PruneSettings Prune(params string[] rules) => new(
        rules.Length == 0 ? PruneRules.All : rules,
        new LanguageLists(
            [new StackItem("Fortran", ["FORTRAN 90"])],
            [new StackItem("COBOL", [])],
            [new StackItem("Ada", [])]),
        [new StackItem("ExampleCloud", ["ExCloud"]), new StackItem("OtherCloud", [])],
        [new StackItem("ExamplePlatform", ["ExPlat"])]);

    private static Fact F(string value, string? quote, string section = "required") => new(value, quote, section, "high");

    private static ScreenBAnswer BaseB() => FactFixtures.NeutralB() with
    {
        LanguagesRequired = [],
        IacYearsRequired = new IacFact("not_mentioned", [], null, null, "other", "high"),
        Cloud = new CloudFact("not_mentioned", [], null, "other", "high"),
        AgentRequirement = new AgentFact("none", [], null, "other", "high"),
        AgentsAreProduct = FactFixtures.Neutral(),
        SecurityDomainRequired = FactFixtures.Neutral(),
        EnterprisePlatformYearsRequired = [],
        StackHits = [],
        SelfDisqualifier = FactFixtures.Neutral(),
    };

    private static LanguageRequirement Lang(
        string name, bool hard = true, bool primary = false, bool equivalent = false, string section = "required", string? quote = null) =>
        new(name, hard, primary, 5, equivalent, section, quote ?? $"5 years of {name} required");

    /// <summary>Checks where every key is verified, placed in the description, in a required section, with no preference or alternative.</summary>
    private static CheckedFacts C(params string[] keys) => new(FactChecks.Version, keys.ToDictionary(k => k, _ => true), false)
    {
        Section = keys.ToDictionary(k => k, _ => "required"),
        InDescription = keys.ToDictionary(k => k, _ => true),
        PreferenceNear = keys.ToDictionary(k => k, _ => false),
        Alternatives = keys.ToDictionary(k => k, _ => false),
        SentenceFlags = keys.ToDictionary(k => k, _ => false),
    };

    private static CheckedFacts Sentence(CheckedFacts c, string key, bool v) =>
        c with { SentenceFlags = new Dictionary<string, bool>(c.SentenceFlags) { [key] = v } };

    /// <summary>Checks for an iac_years answer whose sentence flag is computed from the quote alone (as the posting is the quote).</summary>
    private static IReadOnlyList<RuleCandidate> FromIac(ScreenBAnswer b)
    {
        var quote = b.IacYearsRequired.Quote!;
        return FromB(b, Sentence(C("iac_years_required"), "iac_years_required",
            PostingSections.SentenceHasAny(quote, 0, quote.Length, FactChecks.ExampleWords)));
    }

    private static IReadOnlyList<RuleCandidate> FromClearance(ScreenAAnswer a)
    {
        var quote = a.Clearance.Quote!;
        return FromA(a, Sentence(C("clearance"), "clearance",
            PostingSections.SentenceHasAny(quote, 0, quote.Length, FactChecks.ClearanceWords)));
    }

    private static CheckedFacts Ok(CheckedFacts c, string key, bool ok) =>
        c with { QuoteOk = new Dictionary<string, bool>(c.QuoteOk) { [key] = ok } };

    private static CheckedFacts Sec(CheckedFacts c, string key, string? section)
    {
        var map = new Dictionary<string, string>(c.Section);
        if (section is null) map.Remove(key);
        else map[key] = section;
        return c with { Section = map };
    }

    private static CheckedFacts Desc(CheckedFacts c, string key, bool v) =>
        c with { InDescription = new Dictionary<string, bool>(c.InDescription) { [key] = v } };

    private static CheckedFacts Pref(CheckedFacts c, string key, bool v) =>
        c with { PreferenceNear = new Dictionary<string, bool>(c.PreferenceNear) { [key] = v } };

    private static CheckedFacts Alt(CheckedFacts c, string key, bool v) =>
        c with { Alternatives = new Dictionary<string, bool>(c.Alternatives) { [key] = v } };

    private static IReadOnlyList<RuleCandidate> FromB(ScreenBAnswer b, CheckedFacts c, params string[] rules) =>
        RuleCandidates.From(null, null, b, c, Stack, Prune(rules));

    private static IReadOnlyList<RuleCandidate> FromA(ScreenAAnswer a, CheckedFacts c, params string[] rules) =>
        RuleCandidates.From(a, c, null, null, Stack, Prune(rules));

    private static IReadOnlyList<string> FlagsB(ScreenBAnswer b, CheckedFacts c, params string[] rules) =>
        FactFlags.FromB(b, c, Stack, Prune(rules));

    private static IReadOnlyList<string> FlagsA(ScreenAAnswer a, CheckedFacts c, params string[] rules) =>
        FactFlags.FromA(a, c, Prune(rules));

    private static ScreenAAnswer BaseA() => FactFixtures.NeutralA();

    // ------------------------------------------------------------ language, required branch

    private static ScreenBAnswer FortranB(LanguageRequirement? lang = null) =>
        BaseB() with { LanguagesRequired = [lang ?? Lang("Fortran")] };

    [Fact]
    public void Language_required_branch_candidate()
    {
        var c = Assert.Single(FromB(FortranB(), C("languages_required[0]")));
        Assert.Equal(new RuleCandidate("language", "requires Fortran", "screen_b", "languages_required[0]",
            "5 years of fortran required", "Fortran", "required"), c);
    }

    [Fact]
    public void Alias_spelling_matches_and_reason_uses_name()
    {
        var c = Assert.Single(FromB(FortranB(Lang("FORTRAN 90")), C("languages_required[0]")));
        Assert.Equal("requires Fortran", c.Reason);
        Assert.Equal("Fortran", c.Subject);
    }

    [Fact]
    public void Language_off_the_lists_is_not_a_candidate() =>
        Assert.Empty(FromB(BaseB() with { LanguagesRequired = [Lang("Haskell")] }, C("languages_required[0]")));

    [Theory]
    [InlineData("unverified")]
    [InlineData("model_preferred")]
    [InlineData("section_preferred")]
    [InlineData("no_section")]
    [InlineData("header_only")]
    [InlineData("inline_preference")]
    [InlineData("equivalent")]
    [InlineData("alternatives")]
    [InlineData("not_hard")]
    [InlineData("model_section_other")]
    public void Language_negatives(string what)
    {
        const string key = "languages_required[0]";
        var lang = what switch
        {
            "model_preferred" => Lang("Fortran", section: "preferred"),
            "model_section_other" => Lang("Fortran", section: "other"),
            "equivalent" => Lang("Fortran", equivalent: true),
            "not_hard" => Lang("Fortran", hard: false, quote: "a willingness to learn Fortran"),
            _ => Lang("Fortran"),
        };
        var c = what switch
        {
            "unverified" => Ok(C(key), key, false),
            "section_preferred" => Sec(C(key), key, "preferred"),
            "no_section" => Sec(C(key), key, null),
            "header_only" => Desc(C(key), key, false),
            "inline_preference" => Pref(C(key), key, true),
            "alternatives" or "equivalent" => Alt(C(key), key, true),
            _ => C(key),
        };
        Assert.Empty(FromB(FortranB(lang), c));
    }

    [Fact]
    public void Truncated_posting_gives_no_candidate_and_the_cut_flag()
    {
        var c = C("languages_required[0]") with { Truncated = true };
        Assert.Empty(FromB(FortranB(), c));
        var f = FactsOutcome.From(
            new StoredFacts(null, null, null, false, 0), new StoredFacts(5, BJson(FortranB()), c.ToJson(), true, 0), 2, Stack, Prune());
        Assert.Contains("description cut, rules not applied", f.Flags);
        Assert.Equal(["description truncated", "description cut, rules not applied"], f.Flags.TakeLast(2));
    }

    [Fact]
    public void Second_item_for_same_language_with_equivalent_blocks()
    {
        var b = BaseB() with { LanguagesRequired = [Lang("Fortran"), Lang("FORTRAN 90", equivalent: true)] };
        Assert.Empty(FromB(b, Alt(C("languages_required[0]", "languages_required[1]"), "languages_required[1]", true)));
        var p = BaseB() with { LanguagesRequired = [Lang("Fortran"), Lang("Fortran", section: "preferred")] };
        Assert.Empty(FromB(p, C("languages_required[0]", "languages_required[1]")));
    }

    [Fact]
    public void First_qualifying_item_is_the_candidate()
    {
        var b = BaseB() with { LanguagesRequired = [Lang("Haskell"), Lang("Fortran", hard: false, quote: "exposure to Fortran"), Lang("FORTRAN 90")] };
        var c = Assert.Single(FromB(b, C("languages_required[0]", "languages_required[1]", "languages_required[2]")));
        Assert.Equal("languages_required[2]", c.CandidateKey);
    }

    // ------------------------------------------------------------ language, primary branch

    private static ScreenBAnswer CobolB(params LanguageRequirement[] others) =>
        BaseB() with { LanguagesRequired = [Lang("COBOL", primary: true), .. others] };

    [Fact]
    public void Primary_language_alone_is_a_candidate()
    {
        var c = Assert.Single(FromB(CobolB(), C("languages_required[0]")));
        Assert.Equal(("requires COBOL", "COBOL", "primary"), (c.Reason, c.Subject, c.Branch));
    }

    [Fact]
    public void Primary_language_that_is_not_primary_is_not_a_candidate_and_flags_alongside()
    {
        var b = BaseB() with { LanguagesRequired = [Lang("COBOL", primary: false)] };
        var c = C("languages_required[0]");
        Assert.Empty(FromB(b, c));
        Assert.Equal(["COBOL required alongside"], FlagsB(b, c));
    }

    [Fact]
    public void Primary_language_with_another_required_language_far_away_is_not_a_candidate()
    {
        var b = CobolB(Lang("Haskell"));
        var c = C("languages_required[0]", "languages_required[1]");
        Assert.Empty(FromB(b, c));
        Assert.Equal(["COBOL required alongside"], FlagsB(b, c));
    }

    [Fact]
    public void Primary_language_with_stack_hit_in_requirements_is_not_a_candidate()
    {
        var b = CobolB() with { StackHits = [new StackHitAnswer("k8s", "required", "Kubernetes experience")] };
        var c = C("languages_required[0]", "stack_hits[0]");
        Assert.Empty(FromB(b, c));
        Assert.Equal(["COBOL required alongside"], FlagsB(b, c));
    }

    [Fact]
    public void Primary_language_with_unverified_other_language_is_not_a_candidate()
    {
        var b = CobolB(Lang("Haskell"));
        var c = Ok(C("languages_required[0]", "languages_required[1]"), "languages_required[1]", false);
        Assert.Empty(FromB(b, c));
        Assert.Equal(["COBOL required alongside"], FlagsB(b, c));
    }

    [Fact]
    public void Primary_language_with_soft_other_language_is_not_a_candidate()
    {
        var b = CobolB(Lang("Haskell", hard: false));
        var c = C("languages_required[0]", "languages_required[1]");
        Assert.Empty(FromB(b, c));
        Assert.Equal(["COBOL required alongside"], FlagsB(b, c));
    }

    [Fact]
    public void Primary_language_with_preferred_stack_hit_only_is_a_candidate()
    {
        var model = CobolB() with { StackHits = [new StackHitAnswer("k8s", "preferred", "Kubernetes experience")] };
        Assert.Single(FromB(model, C("stack_hits[0]", "languages_required[0]")));
        var text = CobolB() with { StackHits = [new StackHitAnswer("k8s", "required", "Kubernetes experience")] };
        Assert.Single(FromB(text, Sec(C("stack_hits[0]", "languages_required[0]"), "stack_hits[0]", "preferred")));
        Assert.Single(FromB(text, Pref(C("stack_hits[0]", "languages_required[0]"), "stack_hits[0]", true)));
    }

    [Fact]
    public void Primary_language_stack_hit_that_does_not_verify_is_ignored()
    {
        var b = CobolB() with { StackHits = [new StackHitAnswer("k8s", "required", "Kubernetes experience")] };
        Assert.Single(FromB(b, Ok(C("languages_required[0]", "stack_hits[0]"), "stack_hits[0]", false)));
    }

    [Fact]
    public void Primary_language_with_equivalent_or_alternatives_is_not_a_candidate()
    {
        Assert.Empty(FromB(BaseB() with { LanguagesRequired = [Lang("COBOL", primary: true, equivalent: true)] },
            Alt(C("languages_required[0]"), "languages_required[0]", true)));
        Assert.Empty(FromB(CobolB(), Alt(C("languages_required[0]"), "languages_required[0]", true)));
    }

    // ------------------------------------------------------------ iac_years

    private static ScreenBAnswer IacB(string quote, int? years = 5, string value = "years_required", string section = "required",
        string[]? tools = null) =>
        BaseB() with { IacYearsRequired = new IacFact(value, tools ?? ["Terraform"], years, quote, section, "high") };

    [Fact]
    public void Iac_years_candidate()
    {
        var c = Assert.Single(FromIac(IacB("5+ years of Terraform in production")));
        Assert.Equal(new RuleCandidate("iac_years", "requires years of infrastructure as code", "screen_b", "iac_years_required",
            "5 years of terraform in production", "", null), c);
    }

    [Theory]
    [InlineData("5+ years of Terraform", null, "years_required", "required")]
    [InlineData("5+ years of Terraform", 5, "years_preferred", "required")]
    [InlineData("5+ years of Terraform", 5, "unknown", "required")]
    [InlineData("5+ years of Terraform", 5, "years_required", "preferred")]
    [InlineData("Terraform experience required", 5, "years_required", "required")]
    [InlineData("5+ years of infrastructure experience", 5, "years_required", "required")]
    [InlineData("5+ years building services with technologies such as Terraform and Docker", 5, "years_required", "required")]
    [InlineData("5+ years with tools like Terraform", 5, "years_required", "required")]
    [InlineData("5+ years with tools, e.g. Terraform", 5, "years_required", "required")]
    [InlineData("5+ years of Terraform or similar", 5, "years_required", "required")]
    [InlineData("5+ years of software engineering experience, including Terraform", 5, "years_required", "required")]
    [InlineData("5+ years of backend development and Terraform", 5, "years_required", "required")]
    [InlineData("5+ years of DevOps with Terraform", 5, "years_required", "required")]
    public void Iac_years_negatives(string quote, int? years, string value, string section) =>
        Assert.Empty(FromIac(IacB(quote, years, value, section)));

    [Fact]
    public void Iac_years_quote_without_tool_or_number_is_not_a_candidate()
    {
        Assert.Empty(FromIac(IacB("years of experience with infrastructure as code")));
        Assert.Empty(FromIac(IacB("5+ years of infrastructure as code", tools: ["Terraform"])));
    }

    [Fact]
    public void Iac_years_with_such_as_is_not_a_candidate() =>
        Assert.Empty(FromIac(IacB("5+ years building services with technologies such as Docker and Kubernetes", tools: ["Docker"])));

    [Fact]
    public void Iac_years_general_experience_including_tool_is_not_a_candidate() =>
        Assert.Empty(FromIac(IacB("5+ years of software engineering experience, including Terraform")));

    [Fact]
    public void Iac_years_text_between_digit_and_tool_decides()
    {
        // "using" after the tool is not between the number and the tool.
        Assert.Single(FromIac(IacB("5+ years of Terraform using modules")));
        Assert.Empty(FromIac(IacB("5+ years using Terraform")));
    }

    [Fact]
    public void Iac_years_text_between_tool_and_later_digit_decides()
    {
        Assert.Empty(FromIac(IacB("Terraform, in a software engineering role, 5+ years")));
        Assert.Single(FromIac(IacB("Terraform: 5+ years required")));
    }

    [Fact]
    public void Iac_such_as_outside_quote_is_not_a_candidate()
    {
        var b = IacB("5+ years of Terraform");
        Assert.Single(FromB(b, C("iac_years_required")));
        Assert.Empty(FromB(b, Sentence(C("iac_years_required"), "iac_years_required", true)));
        Assert.Empty(FromB(b, new CheckedFacts(FactChecks.Version, C("iac_years_required").QuoteOk, false)
        {
            Section = C("iac_years_required").Section,
            InDescription = C("iac_years_required").InDescription,
            PreferenceNear = C("iac_years_required").PreferenceNear,
        }));
        var evidence = "Needs 5+ years of Terraform, such as modules and state.\n";
        var checks = FactChecks.CheckB(b, evidence, false);
        Assert.Empty(FromB(b, checks));
    }

    // ------------------------------------------------------------ cloud

    private static ScreenBAnswer CloudB(string value = "specific_clouds", string[]? named = null, string section = "required") =>
        BaseB() with { Cloud = new CloudFact(value, named ?? ["ExampleCloud"], "must run on ExampleCloud", section, "high") };

    [Fact]
    public void Cloud_candidate_names_in_profile_order()
    {
        var c = Assert.Single(FromB(CloudB(named: ["OtherCloud", "ExCloud"]), C("cloud")));
        Assert.Equal(new RuleCandidate("cloud", "requires ExampleCloud or OtherCloud", "screen_b", "cloud",
            "must run on examplecloud", "ExampleCloud or OtherCloud", null), c);
        Assert.Single(FromB(CloudB("aws_only_required"), C("cloud")));
    }

    [Theory]
    [InlineData("cloud_agnostic", "ExampleCloud", "required")]
    [InlineData("not_mentioned", "ExampleCloud", "required")]
    [InlineData("unknown", "ExampleCloud", "required")]
    [InlineData("specific_clouds", "ElsewhereCloud", "required")]
    [InlineData("specific_clouds", "", "required")]
    [InlineData("specific_clouds", "ExampleCloud", "preferred")]
    public void Cloud_negatives(string value, string named, string section) =>
        Assert.Empty(FromB(CloudB(value, named.Length == 0 ? [] : [named], section), C("cloud")));

    [Fact]
    public void Cloud_with_one_name_off_the_list_is_not_a_candidate() =>
        Assert.Empty(FromB(CloudB(named: ["ExampleCloud", "ElsewhereCloud"]), C("cloud")));

    [Fact]
    public void Cloud_such_as_gives_alternative_flag_not_candidate()
    {
        var c = Alt(C("cloud"), "cloud", true);
        Assert.Empty(FromB(CloudB(), c));
        Assert.Equal(["ExampleCloud required, alternative nearby"], FlagsB(CloudB(), c));
    }

    // ------------------------------------------------------------ clearance

    private static ScreenAAnswer ClearanceA(string quote, string section = "required", string value = "active_required") =>
        BaseA() with { Clearance = F(value, quote, section) };

    [Fact]
    public void Clearance_candidate()
    {
        var c = Assert.Single(FromClearance(ClearanceA("Active Secret clearance required")));
        Assert.Equal(new RuleCandidate("clearance", "requires an active clearance", "screen_a", "clearance",
            "active secret clearance required", "", null), c);
        Assert.Single(FromClearance(ClearanceA("Active Secret clearance required", section: "other")));
    }

    [Fact]
    public void Clearance_preferred_is_not_a_candidate()
    {
        Assert.Empty(FromA(ClearanceA("Active Secret clearance preferred"), Pref(C("clearance"), "clearance", true)));
        Assert.Empty(FromClearance(ClearanceA("Active Secret clearance", section: "preferred")));
        Assert.Empty(FromA(ClearanceA("Active Secret clearance"), Sec(C("clearance"), "clearance", "preferred")));
    }

    [Theory]
    [InlineData("Ability to obtain a Secret clearance")]
    [InlineData("Secret clearance or eligibility to obtain one")]
    [InlineData("Must be eligible for an active clearance")]
    [InlineData("Active clearance, we will sponsor it")]
    [InlineData("Must be willing to hold a clearance")]
    [InlineData("Be able to get an active clearance")]
    public void Clearance_ability_to_obtain_is_not_a_candidate(string quote) =>
        Assert.Empty(FromClearance(ClearanceA(quote)));

    [Fact]
    public void Clearance_ability_to_obtain_outside_quote_is_not_a_candidate()
    {
        var a = ClearanceA("Active Secret clearance");
        Assert.Single(FromA(a, C("clearance")));
        Assert.Empty(FromA(a, Sentence(C("clearance"), "clearance", true)));
        var checks = FactChecks.CheckA(a, "Active Secret clearance, or the ability to obtain one.\n", false);
        Assert.Empty(FromA(a, checks));
        // The word in the next sentence does not count.
        var next = FactChecks.CheckA(a, "Active Secret clearance. Ability to relocate helps.\n", false);
        Assert.Single(FromA(a, next));
    }

    [Fact]
    public void Primary_language_with_stack_hit_whose_preference_check_is_missing_is_not_a_candidate()
    {
        var b = CobolB() with { StackHits = [new StackHitAnswer("k8s", "required", "Kubernetes experience")] };
        var c = C("languages_required[0]", "stack_hits[0]") with
        {
            PreferenceNear = new Dictionary<string, bool> { ["languages_required[0]"] = false },
        };
        Assert.Empty(FromB(b, c));
        Assert.Equal(["COBOL required alongside"], FlagsB(b, c));
    }

    [Fact]
    public void Clearance_other_values_and_unverified_give_none()
    {
        Assert.Empty(FromClearance(ClearanceA("Active Secret clearance required", value: "obtainable_sponsored")));
        Assert.Empty(FromClearance(ClearanceA("Active Secret clearance required", value: "unknown")));
        Assert.Empty(FromA(ClearanceA("Active Secret clearance required"), Ok(C("clearance"), "clearance", false)));
        Assert.Empty(FromA(ClearanceA("Active Secret clearance required"), Desc(C("clearance"), "clearance", false)));
    }

    // ------------------------------------------------------------ agents_product

    private static ScreenBAnswer AgentsB(string quote = "5 years building ExampleAgents and ExampleFlow agents",
        string section = "required", string[]? frameworks = null, string value = "required", string product = "yes") =>
        BaseB() with
        {
            AgentsAreProduct = F(product, "we sell an agent platform"),
            AgentRequirement = new AgentFact(value, frameworks ?? ["ExampleFlow", "ExampleAgents"], quote, section, "high"),
        };

    private static CheckedFacts AgentChecks() => C("agent_requirement", "agents_are_product");

    [Fact]
    public void Agents_product_subject_is_first_named_framework()
    {
        var c = Assert.Single(FromB(AgentsB(), AgentChecks()));
        Assert.Equal(new RuleCandidate("agents_product", "agents are the product", "screen_b", "agent_requirement",
            "5 years building exampleagents and exampleflow agents", "ExampleFlow", null), c);
    }

    [Fact]
    public void Agents_product_needs_framework_named_in_requirement_quote()
    {
        Assert.Empty(FromB(AgentsB(quote: "experience building agents"), AgentChecks()));
        // frameworks named only under nice to have
        Assert.Empty(FromB(AgentsB(), Sec(AgentChecks(), "agent_requirement", "preferred")));
        Assert.Empty(FromB(AgentsB(), Pref(AgentChecks(), "agent_requirement", true)));
    }

    [Fact]
    public void Agents_product_needs_model_section_required()
    {
        Assert.Empty(FromB(AgentsB(section: "preferred"), AgentChecks()));
        Assert.Empty(FromB(AgentsB(section: "responsibilities"), AgentChecks()));
    }

    [Theory]
    [InlineData("exposure", "yes")]
    [InlineData("none", "yes")]
    [InlineData("required", "no")]
    [InlineData("required", "unknown")]
    public void Agents_product_values(string requirement, string product) =>
        Assert.Empty(FromB(AgentsB(value: requirement, product: product), AgentChecks()));

    [Fact]
    public void Agents_product_needs_verified_product_quote()
    {
        Assert.Empty(FromB(AgentsB(), Ok(AgentChecks(), "agents_are_product", false)));
        Assert.Empty(FromB(AgentsB(), Ok(AgentChecks(), "agent_requirement", false)));
    }

    // ------------------------------------------------------------ travel

    [Fact]
    public void Travel_candidate_needs_yes_and_a_verified_quote()
    {
        var a = BaseA() with { TravelHeavy = F("yes", "Travel up to 50% of the time", "other") };
        // Only quote_ok is read: the fact has no section, description or preference entry.
        var only = new CheckedFacts(FactChecks.Version, new Dictionary<string, bool> { ["travel_heavy"] = true }, false);

        var c = Assert.Single(FromA(a, only, PruneRules.Travel));
        Assert.Equal(new RuleCandidate("travel", "requires heavy travel", "screen_a", "travel_heavy", "travel up to 50 of the time", "", null), c);
        Assert.Empty(FromA(a, Ok(only, "travel_heavy", false), PruneRules.Travel));
        Assert.Empty(FromA(a, new CheckedFacts(FactChecks.Version, new Dictionary<string, bool>(), false), PruneRules.Travel));
        Assert.Empty(FromA(a with { TravelHeavy = F("no", "Travel up to 50% of the time") }, only, PruneRules.Travel));
        Assert.Empty(FromA(a with { TravelHeavy = F("unknown", "Travel up to 50% of the time") }, only, PruneRules.Travel));
        Assert.Empty(FromA(a, only, PruneRules.Clearance));
        Assert.Empty(FromA(a, only with { Truncated = true }, PruneRules.Travel));
    }

    [Fact]
    public void Travel_candidate_matches_the_rank_flag()
    {
        var a = BaseA() with { TravelHeavy = F("yes", "Travel up to 50% of the time") };
        var checks = C("travel_heavy");

        Assert.Single(FromA(a, checks, PruneRules.Travel));
        Assert.Contains("heavy travel", FlagsA(a, checks, PruneRules.Travel));
    }

    // ------------------------------------------------------------ security_domain

    [Fact]
    public void Security_domain_candidate_and_negatives()
    {
        var b = BaseB() with { SecurityDomainRequired = F("yes", "5 years of security engineering") };
        var c = Assert.Single(FromB(b, C("security_domain_required")));
        Assert.Equal(("requires security specialist experience", "security_domain_required", ""), (c.Reason, c.CandidateKey, c.Subject));
        Assert.Empty(FromB(b with { SecurityDomainRequired = F("unknown", "5 years of security engineering") }, C("security_domain_required")));
        Assert.Empty(FromB(b with { SecurityDomainRequired = F("yes", "5 years of security engineering", "preferred") }, C("security_domain_required")));
        Assert.Empty(FromB(b, Pref(C("security_domain_required"), "security_domain_required", true)));
    }

    // ------------------------------------------------------------ enterprise_platform

    private static ScreenBAnswer PlatformB(string platform = "ExPlat", int? years = 5, bool required = true, string section = "required",
        string quote = "5 years of ExampleCloud-free ExamplePlatform administration") =>
        BaseB() with { EnterprisePlatformYearsRequired = [new PlatformYears(platform, years, required, section, quote)] };

    [Fact]
    public void Platform_candidate()
    {
        var c = Assert.Single(FromB(PlatformB(), C("enterprise_platform_years_required[0]")));
        Assert.Equal(new RuleCandidate("enterprise_platform", "requires ExamplePlatform years", "screen_b",
            "enterprise_platform_years_required[0]", "5 years of examplecloud free exampleplatform administration", "ExamplePlatform", null), c);
    }

    [Theory]
    [InlineData("ElsewherePlatform", 5, true, "required", "5 years of ElsewherePlatform")]
    [InlineData("ExamplePlatform", 5, false, "required", "5 years of ExamplePlatform")]
    [InlineData("ExamplePlatform", 5, true, "preferred", "5 years of ExamplePlatform")]
    [InlineData("ExamplePlatform", 5, true, "required", "5 years of enterprise administration")]
    public void Platform_negatives(string platform, int? years, bool required, string section, string quote) =>
        Assert.Empty(FromB(PlatformB(platform, years, required, section, quote), C("enterprise_platform_years_required[0]")));

    [Fact]
    public void A_product_of_a_listed_platform_is_a_candidate_but_a_joined_list_is_not()
    {
        var product = Assert.Single(FromB(PlatformB("ExamplePlatform Integration Suite", null, true, "required",
            "Experience with ExamplePlatform Integration Suite required."), C("enterprise_platform_years_required[0]")));
        Assert.Equal("ExamplePlatform", product.Subject);
        Assert.Empty(FromB(PlatformB("ExamplePlatform/OtherSuite", null, true, "required",
            "Experience with ExamplePlatform/OtherSuite required."), C("enterprise_platform_years_required[0]")));
    }

    [Fact]
    public void A_required_platform_with_no_years_is_still_a_candidate()
    {
        var c = Assert.Single(FromB(PlatformB("ExamplePlatform", null, true, "required", "Experience with ExamplePlatform 24.1 or newer required."),
            C("enterprise_platform_years_required[0]")));
        Assert.Equal("requires ExamplePlatform experience", c.Reason);
    }

    [Fact]
    public void Platform_or_similar_gives_alternative_flag_not_candidate()
    {
        var c = Alt(C("enterprise_platform_years_required[0]"), "enterprise_platform_years_required[0]", true);
        Assert.Empty(FromB(PlatformB(), c));
        Assert.Equal(["ExamplePlatform required, alternative nearby"], FlagsB(PlatformB(), c));
    }

    // ------------------------------------------------------------ seniority

    [Theory]
    [InlineData("junior", "junior role")]
    [InlineData("manager", "manager role")]
    public void Seniority_candidate(string value, string reason)
    {
        var a = BaseA() with { SeniorityFit = F(value, "Junior Developer position") };
        var c = Assert.Single(FromA(a, C("seniority_fit")));
        Assert.Equal(new RuleCandidate("seniority", reason, "screen_a", "seniority_fit", "junior developer position", "", null), c);
        // Exempt from the header test.
        Assert.Single(FromA(a, Desc(C("seniority_fit"), "seniority_fit", false)));
    }

    [Theory]
    [InlineData("staff_plus")]
    [InlineData("ic_senior")]
    [InlineData("unknown")]
    public void Seniority_other_values_give_none(string value) =>
        Assert.Empty(FromA(BaseA() with { SeniorityFit = F(value, "Junior Developer position") }, C("seniority_fit")));

    [Fact]
    public void Seniority_needs_a_verified_placed_quote()
    {
        var a = BaseA() with { SeniorityFit = F("junior", "Junior Developer position") };
        Assert.Empty(FromA(a, Ok(C("seniority_fit"), "seniority_fit", false)));
        Assert.Empty(FromA(a, Sec(C("seniority_fit"), "seniority_fit", null)));
    }

    // ------------------------------------------------------------ all rules

    [Fact]
    public void Inactive_rule_gives_no_candidate()
    {
        Assert.Empty(FromB(FortranB(), C("languages_required[0]"), "cloud"));
        Assert.Single(FromB(FortranB(), C("languages_required[0]"), "language"));
        Assert.Empty(RuleCandidates.From(null, null, FortranB(), C("languages_required[0]"), Stack, PruneSettings.Default));
    }

    [Fact]
    public void Candidates_come_in_rule_order_from_both_kinds()
    {
        var a = BaseA() with { Clearance = F("active_required", "Active Secret clearance required") };
        var b = FortranB();
        var list = RuleCandidates.From(a, C("clearance"), b, C("languages_required[0]"), Stack, Prune());
        Assert.Equal(["language", "clearance"], list.Select(x => x.Rule));
    }

    [Fact]
    public void Missing_kind_gives_no_candidates_from_it()
    {
        var a = BaseA() with { Clearance = F("active_required", "Active Secret clearance required") };
        Assert.DoesNotContain(RuleCandidates.From(null, null, FortranB(), C("languages_required[0]"), Stack, Prune()), c => c.FactKind == "screen_a");
        Assert.Empty(RuleCandidates.From(a, null, null, null, Stack, Prune()));
    }

    [Fact]
    public void Non_reasons_never_prune()
    {
        // no language named, a degree, a high years figure on an unlisted language
        var b = BaseB() with { LanguagesRequired = [Lang("Haskell"), Lang("Haskell", quote: "20 years of Haskell required")] };
        Assert.Empty(FromB(b, C("languages_required[0]", "languages_required[1]")));
        Assert.Empty(FromB(BaseB(), C()));
        Assert.Empty(FromA(BaseA(), C()));
    }

    [Fact]
    public void Regex_timeout_fails_safe_to_no_candidate()
    {
        // Missing preference and alternatives entries (what a timeout writes as true) never give a candidate.
        var c = new CheckedFacts(FactChecks.Version, new Dictionary<string, bool> { ["languages_required[0]"] = true }, false);
        Assert.Empty(FromB(FortranB(), c));
        var partial = c with
        {
            Section = new Dictionary<string, string> { ["languages_required[0]"] = "required" },
            InDescription = new Dictionary<string, bool> { ["languages_required[0]"] = true },
        };
        Assert.Empty(FromB(FortranB(), partial));
    }

    // ------------------------------------------------------------ flags

    [Fact]
    public void Alongside_flag()
    {
        var b = BaseB() with { LanguagesRequired = [Lang("COBOL", primary: true), Lang("Haskell")] };
        Assert.Equal(["COBOL required alongside"], FlagsB(b, C("languages_required[0]", "languages_required[1]")));
        Assert.Empty(FlagsB(b, C("languages_required[0]", "languages_required[1]"), "cloud"));
    }

    [Fact]
    public void Alternative_nearby_flag_for_language()
    {
        var c = Alt(C("languages_required[0]"), "languages_required[0]", true);
        Assert.Equal(["Fortran required, alternative nearby"], FlagsB(FortranB(), c));
        Assert.Empty(FlagsB(FortranB(), c, "cloud"));
    }

    [Fact]
    public void Flag_primary_language_flags()
    {
        var b = BaseB() with { LanguagesRequired = [Lang("Ada", primary: true)] };
        Assert.Equal(["Ada primary"], FlagsB(b, C("languages_required[0]")));
        Assert.Empty(FromB(b, C("languages_required[0]")));
        Assert.Empty(FlagsB(BaseB() with { LanguagesRequired = [Lang("Ada", primary: false)] }, C("languages_required[0]")));
        Assert.Empty(FlagsB(b, Ok(C("languages_required[0]"), "languages_required[0]", false)));
        Assert.Empty(FlagsB(b, C("languages_required[0]"), "cloud"));
    }

    [Fact]
    public void Listed_as_preferred_only_for_would_be_candidates()
    {
        var pref = Sec(C("languages_required[0]"), "languages_required[0]", "preferred");
        Assert.Equal(["listed as preferred"], FlagsB(FortranB(), pref));
        // inactive rule: no flag
        Assert.Empty(FlagsB(FortranB(), pref, "cloud"));
        // not a would-be candidate (not a listed language)
        Assert.Empty(FlagsB(BaseB() with { LanguagesRequired = [Lang("Haskell")] }, pref));
        // alternatives also true: not a would-be candidate
        Assert.Empty(FlagsB(FortranB(), Alt(pref, "languages_required[0]", true)));
    }

    [Fact]
    public void Moved_by_section_or_preference_flags_once()
    {
        var b = BaseB() with
        {
            LanguagesRequired = [Lang("Fortran")],
            SecurityDomainRequired = F("yes", "5 years of security engineering"),
        };
        var c = Pref(Sec(C("languages_required[0]", "security_domain_required"), "languages_required[0]", "preferred"),
            "security_domain_required", true);
        Assert.Equal(["listed as preferred"], FlagsB(b, c));
    }

    [Fact]
    public void Listed_as_preferred_for_a_clearance()
    {
        Assert.Equal(["listed as preferred"],
            FlagsA(ClearanceA("Active Secret clearance"), Pref(C("clearance"), "clearance", true)));
    }

    [Fact]
    public void Self_disqualifier_flags_may_need_a_credential()
    {
        var b = BaseB() with { SelfDisqualifier = F("yes", "Licensed Professional Engineer required") };
        Assert.Equal(["may need a credential"], FlagsB(b, C("self_disqualifier"), "cloud"));
        Assert.Equal(["may need a credential"], FactFlags.FromB(b, C("self_disqualifier"), Stack, PruneSettings.Default));
    }

    [Fact]
    public void Unverified_self_disqualifier_does_not_flag()
    {
        var b = BaseB() with { SelfDisqualifier = F("yes", "Licensed Professional Engineer required") };
        Assert.Empty(FlagsB(b, Ok(C("self_disqualifier"), "self_disqualifier", false)));
    }

    [Fact]
    public void New_flags_follow_existing_flags_in_order()
    {
        var b = BaseB() with
        {
            DeepDistributedSystemsRequired = FactFixtures.Neutral(),
            Devrel = F("yes", "speak at developer conferences"),
            LanguagesRequired = [Lang("COBOL", primary: true), Lang("Haskell"), Lang("Ada", primary: true)],
            SelfDisqualifier = F("yes", "Licensed Professional Engineer required"),
        };
        var c = C("devrel", "self_disqualifier", "languages_required[0]", "languages_required[1]", "languages_required[2]");
        Assert.Equal(["devrel", "COBOL required alongside", "Ada primary", "may need a credential"], FlagsB(b, c));
    }

    // ------------------------------------------------------------ helpers

    private static string BJson(ScreenBAnswer _) => FactFixtures.BJson();

    // ------------------------------------------------------------ location

    private static readonly Profile Fixture = TestProfiles.LoadFixture();

    private static RuleContext Ctx(string? groupLocation = "ineligible", string? payBasis = "open", SalaryRules? salary = null) =>
        new(Fixture.Metro, salary ?? Fixture.Salary, groupLocation, payBasis);

    private static LocationOption Opt(string kind, string quote, params string[] places) => new(kind, places, null, [], [], quote);

    private static ScreenAAnswer WithOptions(params LocationOption[] options) => BaseA() with { LocationOptions = options };

    private static CheckedFacts OptionChecks(int count) => C([.. Enumerable.Range(0, count).Select(i => $"location_options[{i}]")]);

    private static IReadOnlyList<RuleCandidate> Loc(ScreenAAnswer a, CheckedFacts c, RuleContext? ctx = null, params string[] rules) =>
        RuleCandidates.From(a, c, null, null, Stack, Prune(rules.Length == 0 ? [PruneRules.Location] : rules), ctx ?? Ctx());

    private static IReadOnlyList<RuleCandidate> Unstated(ScreenAAnswer a, RuleContext ctx, params string[] rules) =>
        RuleCandidates.From(a, OptionChecks(a.LocationOptions.Count), null, null, Stack,
            Prune(rules.Length == 0 ? [PruneRules.LocationUnstated] : rules), ctx);

    [Fact]
    public void Location_unstated_when_nothing_stated_and_signal_unknown()
    {
        var c = Assert.Single(Unstated(WithOptions(), Ctx("ambiguous") with { LocationUnknown = true }));
        Assert.Equal(new RuleCandidate("location_unstated", "location not stated", "screen_a", "location_options", "", "", null), c);
        Assert.Single(Unstated(WithOptions(), Ctx("ineligible") with { LocationUnknown = true }));
    }

    [Fact]
    public void Location_unstated_not_when_an_arrangement_is_stated() =>
        Assert.Empty(Unstated(WithOptions(Opt("remote", "Remote")), Ctx("ambiguous") with { LocationUnknown = true }));

    [Fact]
    public void Location_unstated_not_when_signal_was_not_unknown() =>
        Assert.Empty(Unstated(WithOptions(), Ctx("ambiguous")));

    [Fact]
    public void Location_unstated_not_when_group_eligible_or_unknown()
    {
        Assert.Empty(Unstated(WithOptions(), Ctx("eligible") with { LocationUnknown = true }));
        Assert.Empty(Unstated(WithOptions(), Ctx(groupLocation: null) with { LocationUnknown = true }));
    }

    [Fact]
    public void Location_unstated_not_when_rule_inactive() =>
        Assert.Empty(Unstated(WithOptions(), Ctx("ambiguous") with { LocationUnknown = true }, PruneRules.Location));

    [Fact]
    public void All_options_onsite_outside_metro_is_candidate()
    {
        var a = WithOptions(Opt("onsite", "On site in Austin, TX", "Austin, TX"), Opt("hybrid", "Hybrid  in New York", "New York, NY"));
        var c = Assert.Single(Loc(a, OptionChecks(2)));
        Assert.Equal(new RuleCandidate("location", "location not eligible", "screen_a", "location_options",
            "on site in austin tx | hybrid in new york", "", null), c);
    }

    [Fact]
    public void Named_other_state_remote_makes_location_candidate_when_group_ineligible()
    {
        var a = WithOptions(Opt("remote", "Location: Remote - TX"));
        var ctx = Ctx("ambiguous") with { RemoteTerms = Fixture.Remote.LocationTerms };
        Assert.Equal("location not eligible", Assert.Single(Loc(a, OptionChecks(1), ctx)).Reason);
        // Without the remote terms the quote is not read: kept as before.
        Assert.Empty(Loc(a, OptionChecks(1), Ctx("ambiguous")));
    }

    [Fact]
    public void Named_other_state_remote_no_candidate_when_group_eligible() =>
        Assert.Empty(Loc(WithOptions(Opt("remote", "Location: Remote - TX")), OptionChecks(1),
            Ctx("eligible") with { RemoteTerms = Fixture.Remote.LocationTerms }));

    [Fact]
    public void Any_eligible_option_keeps()
    {
        var a = WithOptions(Opt("onsite", "On site in Austin", "Austin, TX"), new LocationOption("remote", [], "US", [], [], "or remote in the US"));
        Assert.Empty(Loc(a, OptionChecks(2)));
    }

    [Fact]
    public void Home_metro_onsite_is_flagged_not_candidate()
    {
        var a = WithOptions(Opt("onsite", "On site in Minneapolis", "Minneapolis, MN"), Opt("onsite", "or Austin", "Austin, TX"));
        Assert.Empty(Loc(a, OptionChecks(2)));
        Assert.Contains("on site in home metro", FactFlags.FromA(a, OptionChecks(2), Prune(PruneRules.Location), Ctx(), fieldsCurrent: true));
    }

    [Fact]
    public void Cannot_tell_option_keeps()
    {
        Assert.Empty(Loc(WithOptions(Opt("onsite", "On site in Austin", "Austin, TX"), Opt("unknown", "location flexible")), OptionChecks(2)));
        Assert.Empty(Loc(WithOptions(Opt("onsite", "On site in Bloomington", "Bloomington")), OptionChecks(1)));
        Assert.Empty(Loc(WithOptions(Opt("onsite", "On site")), OptionChecks(1)));
    }

    [Fact]
    public void Unverified_option_quote_keeps()
    {
        var a = WithOptions(Opt("onsite", "On site in Austin", "Austin, TX"), Opt("onsite", "or Denver", "Denver, CO"));
        Assert.Empty(Loc(a, Ok(OptionChecks(2), "location_options[1]", false)));
        Assert.Empty(Loc(a, C("location_options[0]")));
    }

    [Fact]
    public void Empty_options_keep() => Assert.Empty(Loc(WithOptions(), C()));

    [Fact]
    public void Group_location_eligible_keeps_ambiguous_does_not()
    {
        var a = WithOptions(Opt("onsite", "On site in Austin", "Austin, TX"));
        Assert.Single(Loc(a, OptionChecks(1), Ctx("ineligible")));
        Assert.Empty(Loc(a, OptionChecks(1), Ctx("eligible")));
        // No member has an eligible structured location, so the verified facts and the second check decide.
        Assert.Single(Loc(a, OptionChecks(1), Ctx("ambiguous")));
    }

    [Fact]
    public void Null_group_location_keeps()
    {
        var a = WithOptions(Opt("onsite", "On site in Austin", "Austin, TX"));
        Assert.Empty(Loc(a, OptionChecks(1), Ctx(groupLocation: null)));
        Assert.Empty(RuleCandidates.From(a, OptionChecks(1), null, null, Stack, Prune(PruneRules.Location)));
    }

    [Fact]
    public void Truncated_posting_keeps_with_cut_flag()
    {
        var a = WithOptions(Opt("onsite", "On site in Austin", "Austin, TX"));
        var cut = OptionChecks(1) with { Truncated = true };
        Assert.Empty(Loc(a, cut));
        var outcome = FactsOutcome.From(new StoredFacts(11, FactFixtures.AJson(), (FactChecks.CheckA(FactFixtures.A(), FactFixtures.EvidenceA, true)).ToJson(), true, 0),
            new StoredFacts(null, null, null, false, 0), 2, Stack, Prune(PruneRules.Location), "0123456789abcdef", Ctx());
        Assert.Empty(outcome.Candidates);
        Assert.Contains("description cut, rules not applied", outcome.Flags);
    }

    [Fact]
    public void Inactive_rule_gives_nothing()
    {
        var a = WithOptions(Opt("onsite", "On site in Minneapolis", "Minneapolis, MN"), Opt("onsite", "On site in Austin", "Austin, TX"));
        var only = WithOptions(Opt("onsite", "On site in Austin", "Austin, TX"));
        Assert.Empty(Loc(only, OptionChecks(1), Ctx(), PruneRules.Clearance));
        Assert.DoesNotContain("on site in home metro", FactFlags.FromA(a, OptionChecks(2), Prune(PruneRules.Clearance), Ctx(), fieldsCurrent: true));
    }

    [Fact]
    public void Option_change_changes_candidate_quote()
    {
        var one = Assert.Single(Loc(WithOptions(Opt("onsite", "On site in Austin", "Austin, TX")), OptionChecks(1)));
        var two = Assert.Single(Loc(WithOptions(Opt("onsite", "On site in Austin", "Austin, TX"), Opt("onsite", "or Denver", "Denver, CO")), OptionChecks(2)));
        Assert.NotEqual(one, two);
        Assert.Equal("on site in austin | or denver", two.Quote);
    }

    // ------------------------------------------------------------ salary (floor 120000 from the fixture)

    private static readonly SalaryRules WithMaxBottom = Fixture.Salary with { MaxBottomUsd = 280_000 };

    private static SalaryFact Pay(double? min, double? max, string quote, string currency = "USD", string period = "year",
        string kind = "base", params string[] places) => new(min, max, currency, period, kind, places, quote);

    private static ScreenAAnswer WithPay(params SalaryFact[] salary) => BaseA() with { Salary = salary };

    private static CheckedFacts PayChecks(int count) => C([.. Enumerable.Range(0, count).Select(i => $"salary[{i}]")]);

    private static IReadOnlyList<RuleCandidate> Sal(ScreenAAnswer a, CheckedFacts c, string? payBasis = "open", SalaryRules? salary = null,
        params string[] rules) =>
        RuleCandidates.From(a, c, null, null, Stack, Prune(rules.Length == 0 ? [PruneRules.Salary] : rules), Ctx(payBasis: payBasis, salary: salary));

    private static IReadOnlyList<string> SalFlags(ScreenAAnswer a, CheckedFacts c, bool fieldsCurrent = true, string? payBasis = "open") =>
        FactFlags.FromA(a, c, Prune(PruneRules.Salary), Ctx(payBasis: payBasis), fieldsCurrent);

    [Fact]
    public void Local_metro_range_below_floor_is_candidate()
    {
        var a = WithPay(Pay(95_000, 115_000, "Minneapolis: $95,000 to $115,000", places: "Minneapolis"),
            Pay(150_000, 180_000, "New York: $150,000 to $180,000", places: "New York"));
        var c = Assert.Single(Sal(a, PayChecks(2)));
        Assert.Equal(new RuleCandidate("salary", "pay below floor", "screen_a", "salary[0]", "minneapolis 95 000 to 115 000", "below", null), c);
    }

    [Fact]
    public void Hourly_range_is_multiplied()
    {
        Assert.Equal("pay below floor", Assert.Single(Sal(WithPay(Pay(50, 55, "$50 to $55 per hour", period: "hour")), PayChecks(1))).Reason);
        Assert.Empty(Sal(WithPay(Pay(70, 80, "$70 to $80 per hour", period: "hour")), PayChecks(1)));
    }

    [Fact]
    public void Home_state_tier_decides_when_no_metro_tier()
    {
        var a = WithPay(Pay(150_000, 180_000, "California: $150,000 to $180,000", places: "California"),
            Pay(95_000, 115_000, "Minnesota: $95,000 to $115,000", places: "Minnesota"));
        var c = Assert.Single(Sal(a, PayChecks(2)));
        Assert.Equal("salary[1]", c.CandidateKey);
    }

    [Fact]
    public void Catch_all_decides_when_open()
    {
        var a = WithPay(Pay(150_000, 190_000, "San Francisco: $150,000 to $190,000", places: "San Francisco"),
            Pay(95_000, 115_000, "All other locations: $95,000 to $115,000", places: "All other locations"));
        Assert.Equal("salary[1]", Assert.Single(Sal(a, PayChecks(2))).CandidateKey);
        // Not chosen by a place, so a "Multiple Ranges" job does not trust it.
        Assert.Empty(Sal(a, PayChecks(2), payBasis: "multiple"));
    }

    [Fact]
    public void Bottom_at_max_bottom_is_candidate_above()
    {
        var a = WithPay(Pay(280_000, 320_000, "$280,000 to $320,000 base"));
        var c = Assert.Single(Sal(a, PayChecks(1), salary: WithMaxBottom));
        Assert.Equal(("pay above max bottom", "above", "salary[0]"), (c.Reason, c.Subject, c.CandidateKey));
        Assert.Empty(Sal(WithPay(Pay(279_000, 320_000, "$279,000 to $320,000 base")), PayChecks(1), salary: WithMaxBottom));
    }

    [Fact]
    public void No_max_bottom_set_gives_no_above_candidate() =>
        Assert.Empty(Sal(WithPay(Pay(280_000, 320_000, "$280,000 to $320,000 base")), PayChecks(1)));

    [Fact]
    public void Top_equal_to_floor_keeps()
    {
        Assert.Empty(Sal(WithPay(Pay(100_000, 120_000, "$100,000 to $120,000 base")), PayChecks(1)));
        Assert.Single(Sal(WithPay(Pay(100_000, 119_999, "$100,000 to $119,999 base")), PayChecks(1)));
    }

    [Fact]
    public void Prefilter_decided_pay_keeps() =>
        Assert.Empty(Sal(WithPay(Pay(95_000, 115_000, "$95,000 to $115,000 base")), PayChecks(1), payBasis: "decided"));

    [Fact]
    public void Null_pay_basis_keeps()
    {
        var a = WithPay(Pay(95_000, 115_000, "$95,000 to $115,000 base"));
        Assert.Empty(Sal(a, PayChecks(1), payBasis: null));
        Assert.Empty(RuleCandidates.From(a, PayChecks(1), null, null, Stack, Prune(PruneRules.Salary)));
    }

    [Fact]
    public void Multiple_ranges_lone_range_keeps() =>
        Assert.Empty(Sal(WithPay(Pay(95_000, 115_000, "$95,000 to $115,000 base")), PayChecks(1), payBasis: "multiple"));

    [Fact]
    public void Multiple_ranges_place_chosen_range_is_candidate()
    {
        var a = WithPay(Pay(150_000, 190_000, "New York: $150,000 to $190,000", places: "New York"),
            Pay(95_000, 115_000, "Minneapolis: $95,000 to $115,000", places: "Minneapolis, MN"));
        Assert.Equal("salary[1]", Assert.Single(Sal(a, PayChecks(2), payBasis: "multiple")).CandidateKey);
    }

    [Fact]
    public void Ote_range_keeps()
    {
        Assert.Empty(Sal(WithPay(Pay(95_000, 115_000, "OTE $95,000 to $115,000", kind: "ote")), PayChecks(1)));
        Assert.Empty(Sal(WithPay(Pay(95_000, 115_000, "$95,000 to $115,000 total", kind: "unknown")), PayChecks(1)));
    }

    [Fact]
    public void Ote_not_base_yes_keeps()
    {
        var a = WithPay(Pay(95_000, 115_000, "$95,000 to $115,000 base")) with { OteNotBase = F("yes", "on-target earnings") };
        Assert.Empty(Sal(a, PayChecks(1)));
    }

    [Fact]
    public void Non_usd_keeps_with_flag()
    {
        var a = WithPay(Pay(95_000, 115_000, "CA$95,000 to CA$115,000", currency: "CAD"));
        Assert.Empty(Sal(a, PayChecks(1)));
        Assert.Contains("pay not in USD", SalFlags(a, PayChecks(1)));
        Assert.DoesNotContain("pay not in USD", SalFlags(WithPay(Pay(95_000, 115_000, "$95,000 to $115,000 base")), PayChecks(1)));
        Assert.DoesNotContain("pay not in USD", SalFlags(a, PayChecks(1), payBasis: "decided"));
    }

    [Fact]
    public void Level_ranges_are_judged_on_their_full_span()
    {
        var a = WithPay(Pay(95_000, 115_000, "Level 2: $95,000 to $115,000", kind: "level"),
            Pay(120_000, 140_000, "Level 3: $120,000 to $140,000", kind: "level"));
        Assert.Empty(Sal(a, PayChecks(2)));   // 95k to 140k reaches the 120k floor
        Assert.DoesNotContain("salary: local range unclear", SalFlags(a, PayChecks(2)));
        var below = WithPay(Pay(80_000, 95_000, "Level 1: $80,000 to $95,000", kind: "level"),
            Pay(100_000, 115_000, "Level 2: $100,000 to $115,000", kind: "level"));
        var c = Assert.Single(Sal(below, PayChecks(2)));
        Assert.Equal("salary[1]", c.CandidateKey);
        // An item whose quote did not verify is dropped before the reading: the verified level alone is the pay.
        var verifiedOnly = Assert.Single(Sal(below, PayChecks(2) with { QuoteOk = new Dictionary<string, bool> { ["salary[0]"] = false, ["salary[1]"] = true } }));
        Assert.Equal("salary[1]", verifiedOnly.CandidateKey);
    }

    [Fact]
    public void Monthly_period_is_read_as_twelve_months()
    {
        var a = WithPay(Pay(8_000, 9_000, "$8,000 to $9,000 per month", period: "month"));
        Assert.Equal("pay below floor", Assert.Single(Sal(a, PayChecks(1))).Reason);
        Assert.DoesNotContain("salary: local range unclear", SalFlags(a, PayChecks(1)));
    }

    [Fact]
    public void Unknown_period_on_a_small_amount_keeps()
    {
        var a = WithPay(Pay(8_000, 9_000, "$8,000 to $9,000", period: "unknown"));
        Assert.Empty(Sal(a, PayChecks(1)));
        Assert.Contains("salary: local range unclear", SalFlags(a, PayChecks(1)));
    }

    [Fact]
    public void Unverified_range_quote_keeps()
    {
        var a = WithPay(Pay(95_000, 115_000, "$95,000 to $115,000 base"));
        Assert.Empty(Sal(a, Ok(PayChecks(1), "salary[0]", false)));
        Assert.Empty(Sal(a, C()));
    }

    [Fact]
    public void An_open_end_is_read_as_its_one_figure()
    {
        Assert.Equal("salary[0]", Assert.Single(Sal(WithPay(Pay(95_000, null, "from $95,000")), PayChecks(1))).CandidateKey);
        Assert.Single(Sal(WithPay(Pay(null, 95_000, "up to $95,000")), PayChecks(1)));
        Assert.DoesNotContain("salary: local range unclear", SalFlags(WithPay(Pay(95_000, null, "from $95,000")), PayChecks(1)));
        // "Starting at" is judged on the max bottom too; "up to" never is.
        Assert.Single(Sal(WithPay(Pay(285_000, null, "starting at $285,000")), PayChecks(1), salary: WithMaxBottom));
        Assert.Empty(Sal(WithPay(Pay(null, 285_000, "up to $285,000")), PayChecks(1), salary: WithMaxBottom));
    }

    [Fact]
    public void Stale_row_gives_no_salary_flags()
    {
        var cad = WithPay(Pay(95_000, 115_000, "CA$95,000 to CA$115,000", currency: "CAD"));
        Assert.DoesNotContain("pay not in USD", SalFlags(cad, PayChecks(1), fieldsCurrent: false));
        var monthly = WithPay(Pay(8_000, 9_000, "$8,000 to $9,000 per month", period: "month"));
        Assert.DoesNotContain("salary: local range unclear", SalFlags(monthly, PayChecks(1), fieldsCurrent: false));
    }

    [Fact]
    public void Salary_inactive_rule_gives_nothing()
    {
        var a = WithPay(Pay(95_000, 115_000, "$95,000 to $115,000 base"));
        Assert.Empty(Sal(a, PayChecks(1), rules: PruneRules.Clearance));
        var cad = WithPay(Pay(95_000, 115_000, "CA$95,000 to CA$115,000", currency: "CAD"));
        Assert.DoesNotContain("pay not in USD", FactFlags.FromA(cad, PayChecks(1), Prune(PruneRules.Clearance), Ctx(), fieldsCurrent: true));
    }

    [Fact]
    public void A_single_figure_and_an_open_end_are_the_pay()
    {
        Assert.Single(Sal(WithPay(Pay(115_000, 115_000, "The starting salary is $115,000")), PayChecks(1)));
        Assert.Single(Sal(WithPay(Pay(115_000, null, "from $115,000")), PayChecks(1)));
    }

    [Fact]
    public void Pay_only_in_another_currency_is_a_not_usd_candidate_when_the_profile_asks()
    {
        var eur = WithPay(Pay(60_000, 70_000, "EUR 60,000 - 70,000", currency: "EUR"));
        var on = TestProfiles.LoadFixture().Salary with { RemoveNonUsd = true };
        var c = Assert.Single(Sal(eur, PayChecks(1), salary: on));
        Assert.Equal(("pay not in USD", "not_usd"), (c.Reason, c.Subject));
        Assert.Empty(Sal(eur, PayChecks(1)));
        var both = WithPay(Pay(60_000, 70_000, "EUR 60,000 - 70,000", currency: "EUR"), Pay(120_000, 150_000, "USD 120,000 - 150,000"));
        Assert.DoesNotContain(Sal(both, PayChecks(2), salary: on), x => x.Subject == "not_usd");
    }

    // ------------------------------------------------------------ years of a language the person does not know

    private static PruneSettings KnownPrune() => Prune() with
    {
        Languages = Prune().Languages with { Known = [new StackItem("Haskell", []), new StackItem("Elm", ["ElmLang"])] },
    };

    private static IReadOnlyList<RuleCandidate> Years(LanguageRequirement item, CheckedFacts? c = null) =>
        RuleCandidates.From(null, null, BaseB() with { LanguagesRequired = [item] }, c ?? C("languages_required[0]"), Stack, KnownPrune());

    [Fact]
    public void Years_of_an_unknown_language_is_a_candidate()
    {
        var c = Assert.Single(Years(Lang("Swift")));
        Assert.Equal(RuleCandidates.YearsBranch, c.Branch);
        Assert.Equal("Swift", c.Subject);
        Assert.Equal("requires 5+ years of Swift", c.Reason);
    }

    [Theory]
    [InlineData("Haskell")]
    [InlineData("elmlang")]
    [InlineData("Swift/Haskell")]
    public void Years_of_a_known_language_is_not(string name) => Assert.Empty(Years(Lang(name)));

    [Fact]
    public void Unknown_language_without_years_in_the_quote_is_not() =>
        Assert.Empty(Years(Lang("Swift", quote: "strong Swift skills required")));

    [Fact]
    public void Unknown_language_preferred_or_with_an_equivalent_is_not()
    {
        Assert.Empty(Years(Lang("Swift", section: "preferred")));
        Assert.Empty(Years(Lang("Swift", equivalent: true, quote: "5 years of Swift or Haskell"), Alt(C("languages_required[0]"), "languages_required[0]", true)));
        Assert.Empty(Years(Lang("Swift", hard: false, quote: "5 years of Swift is a plus")));
        Assert.Empty(Years(Lang("Swift") with { YearsRequired = null }));
    }

    [Fact]
    public void Model_equivalent_without_a_way_out_in_the_text_goes_to_the_second_check()
    {
        Assert.Single(FromB(FortranB(Lang("Fortran", equivalent: true)), C("languages_required[0]")));
        Assert.Single(Years(Lang("Swift", equivalent: true)));
    }

    // ------------------------------------------------------------ options the person does not know (a "you will bring" list)

    private static IReadOnlyList<RuleCandidate> Bring(LanguageRequirement item, bool alternative) =>
        RuleCandidates.From(null, null, BaseB() with { LanguagesRequired = [item] },
            alternative ? Alt(C("languages_required[0]"), "languages_required[0]", true) : C("languages_required[0]"), Stack, KnownPrune());

    [Theory]
    [InlineData("Strong programming experience in Fortran or Swift.")]
    [InlineData("7+ years using any of the following programming languages: Fortran, Scala, C++, Go, or Rust")]
    [InlineData("Fortran/Swift experience")]
    public void A_closed_list_of_languages_the_person_does_not_know_is_no_way_out(string quote) =>
        Assert.Single(Bring(Lang("Fortran", equivalent: true, quote: quote), alternative: true));

    [Theory]
    [InlineData("Strong programming experience in Fortran or Haskell.")]
    [InlineData("Fortran, Swift, or a similar language")]
    [InlineData("Fortran (or equivalent)")]
    [InlineData("languages such as Fortran or Swift")]
    [InlineData("at least one modern programming language, Fortran preferred")]
    [InlineData("Fortran, Swift or another major production language")]
    public void Options_that_name_a_known_language_or_stay_open_keep_the_job(string quote) =>
        Assert.Empty(Bring(Lang("Fortran", equivalent: true, quote: quote), alternative: true));

    [Theory]
    [InlineData("Proficiency in Fortran and libraries such as TensorFlow and PyTorch")]
    [InlineData("Fortran and frameworks like Spring Boot")]
    public void Examples_about_something_else_are_no_way_out(string quote) =>
        Assert.Single(Bring(Lang("Fortran", equivalent: true, quote: quote), alternative: true));

    [Fact]
    public void An_aside_about_another_language_does_not_soften_the_ask() =>
        Assert.Single(Bring(Lang("Fortran", hard: false, quote: "Proficiency in Fortran and/or Swift (with familiarity in Bash)"), alternative: false));

    [Fact]
    public void A_required_line_the_model_read_as_not_hard_is_still_asked()
    {
        Assert.Single(Bring(Lang("Fortran", hard: false, quote: "Proficiency in Fortran"), alternative: false));
        Assert.Empty(Bring(Lang("Fortran", hard: false, quote: "Familiarity with Fortran"), alternative: false));
        Assert.Empty(Bring(Lang("Fortran", hard: false, quote: "Fortran experience is a plus"), alternative: false));
        Assert.Empty(Bring(Lang("Fortran", hard: false, section: "responsibilities", quote: "Write Fortran"), alternative: false));
    }

    [Fact]
    public void Without_a_known_list_years_of_an_unknown_language_is_not() =>
        Assert.Empty(RuleCandidates.From(null, null, BaseB() with { LanguagesRequired = [Lang("Swift")] }, C("languages_required[0]"), Stack, Prune()));

    // ------------------------------------------------------------ a closed list of languages in the duties

    private static IReadOnlyList<RuleCandidate> Duty(string quote, bool hard = false, bool equivalent = true) =>
        RuleCandidates.From(null, null,
            BaseB() with { LanguagesRequired = [Lang("Fortran", hard: hard, equivalent: equivalent, section: "responsibilities", quote: quote)] },
            Sec(C("languages_required[0]"), "languages_required[0]", "neutral"), Stack, KnownPrune());

    [Theory]
    [InlineData("Develop and maintain RESTful APIs using Server.js, Fortran (FastWeb, Flasky), or Swift")]
    [InlineData("Build backend services in Fortran, Scala and Swift")]
    public void A_closed_list_of_unknown_languages_in_the_duties_is_a_candidate(string quote)
    {
        var c = Assert.Single(Duty(quote));
        Assert.Equal("Fortran", c.Subject);
        Assert.Equal(RuleCandidates.RequiredBranch, c.Branch);
    }

    [Theory]
    [InlineData("Build backend services in Fortran")]
    [InlineData("Develop APIs using Fortran, Swift, or Haskell")]
    [InlineData("Develop APIs using Fortran, Swift, or a similar language")]
    [InlineData("Exposure to Fortran or Swift is a plus")]
    public void Duties_that_leave_a_way_in_are_not_a_candidate(string quote) =>
        Assert.Empty(Duty(quote));

    [Fact]
    public void A_duty_list_needs_the_known_languages_set() =>
        Assert.Empty(RuleCandidates.From(null, null,
            BaseB() with { LanguagesRequired = [Lang("Fortran", hard: false, equivalent: true, section: "responsibilities", quote: "Build APIs in Fortran, Scala and Swift")] },
            Sec(C("languages_required[0]"), "languages_required[0]", "neutral"), Stack, Prune()));
}
