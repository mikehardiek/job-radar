using System.Text.Json.Nodes;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Tests.Ingest;
using JobRadar.Worker;

namespace JobRadar.Tests.Profiles;

public sealed class PruneProfileTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string With(string? pruneJson, string? enabledJson = null)
    {
        var node = JsonNode.Parse(TestProfiles.FixtureJson())!.AsObject();
        node.Remove("prune");
        if (pruneJson is not null) node["prune"] = JsonNode.Parse(pruneJson);
        if (enabledJson is not null) node["rules"] = JsonNode.Parse($$"""{ "enabled": {{enabledJson}} }""");
        return node.ToJsonString();
    }

    private static ProfileValidationException Rejected(string? pruneJson, string? enabledJson = null) =>
        Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(With(pruneJson, enabledJson)));

    [Fact]
    public void Absent_prune_section_has_no_active_rules()
    {
        var p = ProfileLoader.Load(With(null));
        Assert.Empty(p.Prune.Rules);
        Assert.Empty(p.Prune.Languages.Required);
        Assert.Empty(p.Prune.Languages.Primary);
        Assert.Empty(p.Prune.Languages.FlagPrimary);
        Assert.Empty(p.Prune.CloudsPruneWhenOnly);
        Assert.Empty(p.Prune.Platforms);
        Assert.Empty(PruneSettings.Default.Rules);
    }

    [Fact]
    public void Prune_object_without_rules_key_is_rejected()
    {
        var ex = Rejected("""{ "platforms": ["ExamplePlatform"] }""");
        Assert.Contains(ex.Errors, e => e.Contains("$.prune.rules") && e.Contains("required field is missing"));
    }

    [Theory]
    [InlineData("""{ "rules": [], "clouds": { "pruneWhenOnly": ["ExampleCloud", "examplecloud "] } }""", "pruneWhenOnly")]
    [InlineData("""{ "rules": [], "clouds": { "pruneWhenOnly": [{ "name": "ExampleCloud", "aliases": ["EC"] }, { "name": "OtherCloud", "aliases": ["ec"] }] } }""", "pruneWhenOnly")]
    [InlineData("""{ "rules": [], "clouds": { "keepWhenNamed": ["ExampleCloud", { "name": "Other", "aliases": [" EXAMPLECLOUD"] }] } }""", "keepWhenNamed")]
    [InlineData("""{ "rules": [], "platforms": ["ExamplePlatform", "EXAMPLEPLATFORM"] }""", "platforms")]
    [InlineData("""{ "rules": [], "platforms": [{ "name": "ExamplePlatform", "aliases": ["EP", "ep"] }] }""", "platforms")]
    public void Duplicate_term_within_one_prune_list_is_rejected(string prune, string list)
    {
        var ex = Rejected(prune);
        Assert.Contains(ex.Errors, e => e.Contains(list) && e.Contains("more than once"));
    }

    [Fact]
    public void Same_term_in_prune_and_keep_cloud_lists_is_rejected()
    {
        var ex = Rejected("""{ "rules": [], "clouds": { "pruneWhenOnly": [{ "name": "ExampleCloud", "aliases": ["EC"] }], "keepWhenNamed": ["ec"] } }""");
        Assert.Contains(ex.Errors, e => e.Contains("keepWhenNamed") && e.Contains("also in pruneWhenOnly"));
    }

    [Fact]
    public void Full_example_loads()
    {
        var p = ProfileLoader.Load(With("""
            {
              "rules": ["language", "cloud", "enterprise_platform"],
              "languages": {
                "required": [{ "name": "Fortran", "aliases": ["FORTRAN 90"] }],
                "primary": ["COBOL"],
                "flagPrimary": ["Ada"]
              },
              "clouds": { "pruneWhenOnly": [{ "name": "ExampleCloud", "aliases": ["Example Cloud Services"] }] },
              "platforms": ["ExamplePlatform"]
            }
            """));
        Assert.Equal(["language", "cloud", "enterprise_platform"], p.Prune.Rules);
        Assert.Equal("Fortran", Assert.Single(p.Prune.Languages.Required).Name);
        Assert.Equal(["FORTRAN 90"], p.Prune.Languages.Required[0].Aliases);
        Assert.Equal("COBOL", Assert.Single(p.Prune.Languages.Primary).Name);
        Assert.Equal("Ada", Assert.Single(p.Prune.Languages.FlagPrimary).Name);
        Assert.Equal("ExampleCloud", Assert.Single(p.Prune.CloudsPruneWhenOnly).Name);
        Assert.Equal("ExamplePlatform", Assert.Single(p.Prune.Platforms).Name);
    }

    [Fact]
    public void Active_language_rule_without_lists_is_rejected()
    {
        var ex = Rejected("""{ "rules": ["language"] }""");
        Assert.Contains(ex.Errors, e => e.Contains("prune.languages: the language rule needs required or primary languages"));
        ex = Rejected("""{ "rules": ["language"], "languages": { "flagPrimary": ["Ada"] } }""");
        Assert.Contains(ex.Errors, e => e.Contains("prune.languages: the language rule needs required or primary languages"));
    }

    [Fact]
    public void Active_cloud_rule_without_list_is_rejected()
    {
        var ex = Rejected("""{ "rules": ["cloud"] }""");
        Assert.Contains(ex.Errors, e => e.Contains("prune.clouds.pruneWhenOnly: the cloud rule needs a list of clouds"));
    }

    [Fact]
    public void Active_platform_rule_without_list_is_rejected()
    {
        var ex = Rejected("""{ "rules": ["enterprise_platform"] }""");
        Assert.Contains(ex.Errors, e => e.Contains("prune.platforms: the enterprise_platform rule needs a list of platforms"));
    }

    [Fact]
    public void Unknown_rule_name_is_rejected()
    {
        var ex = Rejected("""{ "rules": ["aws_only"] }""");
        Assert.Contains(ex.Errors, e => e.Contains("prune.rules[0]") && e.Contains("unknown rule 'aws_only'"));
        ex = Rejected("""{ "rules": [] }""", """["aws_only"]""");
        Assert.Contains(ex.Errors, e => e.Contains("rules.enabled[0]") && e.Contains("unknown rule 'aws_only'"));
    }

    [Fact]
    public void Enabled_rule_must_be_active()
    {
        var prune = """{ "rules": [] }""";
        var ex = Rejected(prune, """["cloud"]""");
        Assert.Contains(ex.Errors, e => e.Contains("rules.enabled[0]") && e.Contains("cloud") && e.Contains("prune.rules"));
        var p = ProfileLoader.Load(With(prune, """["role"]"""));
        Assert.Contains("role", p.Rules.Enabled);
        var active = ProfileLoader.Load(With("""{ "rules": ["security_domain"] }""", """["security_domain"]"""));
        Assert.Contains("security_domain", active.Rules.Enabled);
    }

    [Fact]
    public void Seniority_can_be_enabled()
    {
        var p = ProfileLoader.Load(With("""{ "rules": ["seniority"] }""", """["seniority"]"""));
        Assert.Equal(["seniority"], p.Prune.Rules);
        Assert.Contains("seniority", p.Rules.Enabled);
    }

    [Fact]
    public void Location_rule_needs_metro_places()
    {
        var node = JsonNode.Parse(With("""{ "rules": ["location"] }"""))!.AsObject();
        node["metro"]!["places"] = new JsonArray();
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(node.ToJsonString()));
        Assert.Contains(ex.Errors, e => e.Contains("prune.rules: the location rule needs metro.places"));
        // Without the location rule, an empty list still loads.
        node["prune"] = JsonNode.Parse("""{ "rules": [] }""");
        ProfileLoader.Load(node.ToJsonString());
    }

    [Fact]
    public void Salary_rule_loads_with_floor_only()
    {
        var p = ProfileLoader.Load(With("""{ "rules": ["salary"] }"""));
        Assert.Equal(["salary"], p.Prune.Rules);
        Assert.Null(p.Salary.MaxBottomUsd);
    }

    [Fact]
    public void Location_and_salary_can_be_enabled_when_active()
    {
        var p = ProfileLoader.Load(With("""{ "rules": ["location", "salary"] }""", """["location", "salary"]"""));
        Assert.Equal(["location", "salary"], p.Prune.Rules);
        Assert.Contains("location", p.Rules.Enabled);
        Assert.Contains("salary", p.Rules.Enabled);
        var ex = Rejected("""{ "rules": [] }""", """["location"]""");
        Assert.Contains(ex.Errors, e => e.Contains("rules.enabled[0]") && e.Contains("location") && e.Contains("prune.rules"));
    }

    [Fact]
    public void Term_in_two_language_lists_is_rejected()
    {
        var ex = Rejected("""{ "rules": [], "languages": { "required": ["Fortran"], "primary": ["fortran"] } }""");
        Assert.Contains(ex.Errors, e => e.Contains("prune.languages") && e.Contains("fortran"));
        ex = Rejected("""
            { "rules": [], "languages": { "required": [{ "name": "Fortran", "aliases": ["F90"] }], "flagPrimary": [{ "name": "Ada", "aliases": ["f90"] }] } }
            """);
        Assert.Contains(ex.Errors, e => e.Contains("prune.languages") && e.Contains("f90"));
    }

    [Fact]
    public void Bare_string_is_name_without_aliases()
    {
        var p = ProfileLoader.Load(With("""{ "rules": [], "languages": { "primary": ["COBOL"] } }"""));
        var item = Assert.Single(p.Prune.Languages.Primary);
        Assert.Equal("COBOL", item.Name);
        Assert.Empty(item.Aliases);
    }

    [Fact]
    public void Match_accepts_name_or_alias_ignoring_case()
    {
        StackItem[] items = [new("Fortran", ["FORTRAN 90"]), new("Haskell", [])];
        Assert.Equal("Fortran", PruneSettings.Match(items, "fortran")!.Name);
        Assert.Equal("Fortran", PruneSettings.Match(items, "  fortran 90 ")!.Name);
        Assert.Equal("Haskell", PruneSettings.Match(items, "HASKELL")!.Name);
        Assert.Null(PruneSettings.Match(items, "Ada"));
        Assert.Null(PruneSettings.Match(items, ""));
    }

    [Theory]
    [InlineData("""{ "rules": [], "languages": { "primary": ["COBOL", "  "] } }""")]
    [InlineData("""{ "rules": [], "languages": { "primary": [""] } }""")]
    [InlineData("""{ "rules": [], "platforms": [{ "name": " ", "aliases": [] }] }""")]
    [InlineData("""{ "rules": [], "platforms": [{ "name": "ExamplePlatform", "aliases": ["ok", ""] }] }""")]
    [InlineData("""{ "rules": [], "clouds": { "pruneWhenOnly": [7] } }""")]
    public void Blank_list_entry_is_rejected(string prune)
    {
        var ex = Rejected(prune);
        Assert.Contains(ex.Errors, e => e.Contains("prune."));
    }

    [Fact]
    public void Lists_trim_and_keep_spelling()
    {
        var p = ProfileLoader.Load(With("""
            { "rules": [], "languages": { "required": [{ "name": "  Fortran ", "aliases": [" FORTRAN 90 "] }] }, "platforms": ["  ExamplePlatform "] }
            """));
        Assert.Equal("Fortran", p.Prune.Languages.Required[0].Name);
        Assert.Equal(["FORTRAN 90"], p.Prune.Languages.Required[0].Aliases);
        Assert.Equal("ExamplePlatform", p.Prune.Platforms[0].Name);
    }

    [Fact]
    public void Sample_profile_loads_with_no_active_rules()
    {
        var p = TestProfiles.LoadSample();
        Assert.Empty(p.Prune.Rules);
        Assert.DoesNotContain("location", p.Rules.Enabled);
        Assert.DoesNotContain("salary", p.Rules.Enabled);
        Assert.Empty(p.Prune.Languages.Required);
        Assert.Empty(p.Prune.Platforms);
    }

    [Fact]
    public void Rule_order_appends_location_salary_and_travel_after_seniority()
    {
        Assert.Equal(
            ["language", "iac_years", "cloud", "clearance", "agents_product", "security_domain", "enterprise_platform", "seniority", "location", "location_unstated", "salary", "travel"],
            PruneRules.All);
        Assert.Empty(PruneRules.ShadowOnly);
        Assert.Equal(["seniority", "location", "location_unstated", "salary"], PruneRules.FieldRules);
        Assert.Equal(["location_unstated"], PruneRules.NoSecondCheck);
        Assert.DoesNotContain("location_unstated", PruneRules.Checked);
        Assert.Equal(["role", .. PruneRules.All], AiRules.All);
        Assert.Equal("enterprise platform", PruneRules.Label("enterprise_platform"));
        Assert.Equal("iac years", PruneRules.Label("iac_years"));
        Assert.Throws<ArgumentException>(() => PruneRules.Label("nope"));
    }

    [Fact]
    public void Rule_verify_versions_include_location_and_salary()
    {
        Assert.Equal("verify-location-v1", ScreeningKey.RuleVerifyPromptVersion(PruneRules.Location));
        Assert.Equal("verify-salary-v2", ScreeningKey.RuleVerifyPromptVersion(PruneRules.Salary));
        Assert.All(ScreeningKey.RuleVerifyVersions.Values, v => Assert.True(v.Length <= 30, v));
        Assert.Equal("location", PruneRules.Label(PruneRules.Location));
        Assert.Equal("salary", PruneRules.Label(PruneRules.Salary));
    }

    [Fact]
    public void Screening_sections_differ_when_prune_changes()
    {
        var stored = With("""{ "rules": [] }""");
        var same = ProfileLoader.Load(With("""{ "rules": [] }"""));
        Assert.False(Cli.ScreeningSectionsDiffer(stored, same));
        var changed = ProfileLoader.Load(With("""{ "rules": [], "languages": { "primary": ["COBOL"] } }"""));
        Assert.True(Cli.ScreeningSectionsDiffer(stored, changed));
        var reordered = ProfileLoader.Load(With("""{ "rules": ["security_domain", "clearance"] }"""));
        var storedOther = With("""{ "rules": ["clearance", "security_domain"] }""");
        Assert.False(Cli.ScreeningSectionsDiffer(storedOther, reordered));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Seed_prints_apply_hint_when_prune_changes()
    {
        using var w = new IngestWorld(DateTimeOffset.UtcNow);
        await w.SeedProfileAsync(ct: Ct);
        var node = JsonNode.Parse(IngestWorld.FixtureProfileJson())!.AsObject();
        node["prune"] = JsonNode.Parse("""{ "rules": ["security_domain"] }""");
        var file = Path.Combine(w.Root, "profile.json");
        File.WriteAllText(file, node.ToJsonString());
        var (code, output, err) = TestCli.Run("profile", "seed", "--file", file, "--connection", w.ConnectionString);
        Assert.True(code == 0, err);
        Assert.Contains("roles, rules, prune or rank changed", output);
        Assert.Contains("screen apply", output);
    }

    [Fact]
    public void Keep_clouds_absent_is_empty()
    {
        var p = ProfileLoader.Load(With("""{ "rules": [], "clouds": { "pruneWhenOnly": ["ExampleCloud"] } }"""));
        Assert.Empty(p.Prune.CloudsKeepWhenNamed);
        Assert.Empty(PruneSettings.Default.CloudsKeepWhenNamed);
    }

    [Fact]
    public void Keep_clouds_read_with_aliases()
    {
        var p = ProfileLoader.Load(With("""
            { "rules": ["cloud"], "clouds": { "pruneWhenOnly": ["ExampleCloud"], "keepWhenNamed": [{ "name": "OtherCloud", "aliases": ["Other Cloud Services"] }] } }
            """));
        var item = Assert.Single(p.Prune.CloudsKeepWhenNamed);
        Assert.Equal("OtherCloud", item.Name);
        Assert.Equal(["Other Cloud Services"], item.Aliases);
    }

    [Fact]
    public void Keep_clouds_key_ignores_order_and_case_and_is_empty_without_list()
    {
        Assert.Equal("", PruneSettings.Default.KeepCloudsKey);
        var a = PruneSettings.Default with { CloudsKeepWhenNamed = [new StackItem("OtherCloud", ["Other Cloud Services"]), new StackItem("ThirdCloud", [])] };
        var b = PruneSettings.Default with { CloudsKeepWhenNamed = [new StackItem("thirdcloud", []), new StackItem("OtherCloud", ["other cloud services"])] };
        var c = PruneSettings.Default with { CloudsKeepWhenNamed = [new StackItem("OtherCloud", [])] };
        Assert.Equal(a.KeepCloudsKey, b.KeepCloudsKey);
        Assert.NotEqual(a.KeepCloudsKey, c.KeepCloudsKey);
        Assert.Equal(16, c.KeepCloudsKey.Length);
    }

    [Theory]
    [InlineData("""{ "rules": [], "clouds": { "pruneWhenOnly": ["ExampleCloud"], "keepWhenNamed": ["examplecloud"] } }""")]
    [InlineData("""{ "rules": [], "clouds": { "pruneWhenOnly": [{ "name": "ExampleCloud", "aliases": ["ExCloud"] }], "keepWhenNamed": [{ "name": "OtherCloud", "aliases": ["EXCLOUD"] }] } }""")]
    public void Keep_cloud_overlapping_prune_list_is_rejected(string prune)
    {
        var e = Rejected(prune);
        Assert.Contains(e.Errors, m => m.StartsWith("$.prune.clouds.keepWhenNamed", StringComparison.Ordinal));
    }

    [Fact]
    public void Screening_sections_differ_when_keep_clouds_change()
    {
        var stored = With("""{ "rules": [], "clouds": { "pruneWhenOnly": ["ExampleCloud"] } }""");
        var changed = ProfileLoader.Load(With("""{ "rules": [], "clouds": { "pruneWhenOnly": ["ExampleCloud"], "keepWhenNamed": ["OtherCloud"] } }"""));
        Assert.True(Cli.ScreeningSectionsDiffer(stored, changed));
    }
}
