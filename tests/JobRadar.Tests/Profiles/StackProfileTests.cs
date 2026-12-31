using System.Text.Json.Nodes;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Tests.Ingest;
using JobRadar.Worker;

namespace JobRadar.Tests.Profiles;

public sealed class StackProfileTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly StackItem[] Generic =
    [
        new("Python", []),
        new("PostgreSQL", ["postgres"]),
        new("Kubernetes", ["k8s"]),
        new("Go", ["golang"]),
    ];

    private static string WithStack(string stackJson)
    {
        var node = JsonNode.Parse(TestProfiles.FixtureJson())!;
        node["stack"] = JsonNode.Parse(stackJson);
        return node.ToJsonString();
    }

    private static string WithoutStack()
    {
        var node = JsonNode.Parse(TestProfiles.FixtureJson())!.AsObject();
        node.Remove("stack");
        return node.ToJsonString();
    }

    [Fact]
    public void Stack_item_reads_group_and_points()
    {
        var item = ProfileLoader.Load(WithStack("""{ "items": [ { "name": "Go", "aliases": [], "group": " Lang ", "points": 12 } ] }""")).Stack.Items.Single();
        Assert.Equal("Lang", item.Group);
        Assert.Equal(12, item.Points);
    }

    [Fact]
    public void Stack_item_without_group_or_points_has_nulls()
    {
        var item = ProfileLoader.Load(WithStack("""{ "items": [ { "name": "Go", "aliases": [] } ] }""")).Stack.Items.Single();
        Assert.Null(item.Group);
        Assert.Null(item.Points);
    }

    [Fact]
    public void Stack_group_blank_is_rejected()
    {
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(WithStack(
            """{ "items": [ { "name": "Go", "aliases": [], "group": " " } ] }""")));
        Assert.Contains("$.stack.items[0].group: expected a non-empty string", ex.Errors);
    }

    [Fact]
    public void Stack_points_not_whole_number_is_rejected()
    {
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(WithStack(
            """{ "items": [ { "name": "Go", "aliases": [], "points": 1.5 } ] }""")));
        Assert.Contains("$.stack.items[0].points: expected a whole number", ex.Errors);
    }

    [Fact]
    public void Absent_stack_section_is_empty()
    {
        var p = ProfileLoader.Load(WithoutStack());
        Assert.Empty(p.Stack.Items);
        Assert.Empty(StackSettings.Default.Items);
    }

    [Fact]
    public void Stack_section_is_read()
    {
        var p = ProfileLoader.Load(WithStack("""{ "items": [ { "name": "PostgreSQL", "aliases": ["postgres"] } ] }"""));
        var item = Assert.Single(p.Stack.Items);
        Assert.Equal("PostgreSQL", item.Name);
        Assert.Equal(["postgres"], item.Aliases);
    }

    [Fact]
    public void Duplicate_stack_name_fails_with_path()
    {
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(WithStack(
            """{ "items": [ { "name": "Go", "aliases": [] }, { "name": "go", "aliases": [] } ] }""")));
        Assert.Contains("$.stack.items[1].name: duplicate stack name 'go'", ex.Errors);
    }

    [Theory]
    [InlineData("""{ "items": [ { "name": "Go", "aliases": [] }, { "name": "Golang", "aliases": ["GO"] } ] }""",
        "$.stack.items[1].aliases[0]: 'GO' repeats another stack name or alias")]
    [InlineData("""{ "items": [ { "name": "Go", "aliases": ["golang"] }, { "name": "Gopher", "aliases": ["Golang"] } ] }""",
        "$.stack.items[1].aliases[0]: 'Golang' repeats another stack name or alias")]
    [InlineData("""{ "items": [ { "name": "Go", "aliases": ["golang"] }, { "name": "GOLANG", "aliases": [] } ] }""",
        "$.stack.items[1].name: 'GOLANG' repeats another stack item's alias")]
    public void Alias_repeating_another_name_or_alias_fails_with_path(string stackJson, string error)
    {
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(WithStack(stackJson)));
        Assert.Contains(error, ex.Errors);
    }

    [Fact]
    public void Alias_equal_to_its_own_name_is_allowed() =>
        Assert.Single(ProfileLoader.Load(WithStack("""{ "items": [ { "name": "Go", "aliases": ["go", "golang"] } ] }""")).Stack.Items);

    [Fact]
    public void Blank_alias_fails()
    {
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(WithStack(
            """{ "items": [ { "name": "Go", "aliases": ["golang", " "] } ] }""")));
        Assert.Contains("$.stack.items[0].aliases[1]: expected a non-empty string", ex.Errors);
    }

    [Theory]
    [InlineData("""{ "items": [ { "name": " ", "aliases": [] } ] }""", "$.stack.items[0].name: expected a non-empty string")]
    [InlineData("""{ "items": [ { "aliases": [] } ] }""", "$.stack.items[0].name: required field is missing")]
    [InlineData("""{ "items": [ { "name": "Go" } ] }""", "$.stack.items[0].aliases: required field is missing")]
    [InlineData("""{ "items": [ "Go" ] }""", "$.stack.items[0]: expected an object")]
    [InlineData("""{ }""", "$.stack.items: required field is missing")]
    [InlineData("""[]""", "$.stack: expected an object")]
    public void Bad_stack_section_fails_with_path(string stackJson, string error)
    {
        var ex = Assert.Throws<ProfileValidationException>(() => ProfileLoader.Load(WithStack(stackJson)));
        Assert.Contains(error, ex.Errors);
    }

    [Fact]
    public void Sample_profile_loads_with_stack()
    {
        Assert.Equal(Generic, TestProfiles.LoadSample().Stack.Items, StackItemComparer.Instance);
        Assert.Equal(Generic, TestProfiles.LoadFixture().Stack.Items, StackItemComparer.Instance);
    }

    [Fact]
    public void Stack_text_is_sorted_names()
    {
        Assert.Equal("Go, Kubernetes, PostgreSQL, Python", ScreeningKey.StackListText(new StackSettings(Generic)));
        Assert.Equal("(none)", ScreeningKey.StackListText(StackSettings.Default));
        Assert.Equal("apple, Banana, cherry",
            ScreeningKey.StackListText(new StackSettings([new("cherry", []), new("Banana", []), new("apple", [])])));
    }

    [Fact]
    public void Screen_versions()
    {
        Assert.Equal("screen-a-v2", ScreeningKey.ScreenAPromptVersion);
        var v = ScreeningKey.ScreenBPromptVersion(new StackSettings(Generic));
        Assert.Matches("^screen-b-v1-[0-9a-f]{8}$", v);
        // SHA-256 of "Go, Kubernetes, PostgreSQL, Python", first 8 hex characters.
        Assert.Equal("screen-b-v1-" + Sha8("Go, Kubernetes, PostgreSQL, Python"), v);
        Assert.Equal("screen-b-v1-" + Sha8("(none)"), ScreeningKey.ScreenBPromptVersion(StackSettings.Default));
    }

    [Fact]
    public void Alias_edit_keeps_b_version()
    {
        var edited = new StackSettings([new("Python", ["py"]), new("PostgreSQL", []), new("Kubernetes", ["k8s", "kube"]), new("Go", [])]);
        Assert.Equal(ScreeningKey.ScreenBPromptVersion(new StackSettings(Generic)), ScreeningKey.ScreenBPromptVersion(edited));
    }

    [Fact]
    public void Name_edit_changes_b_version()
    {
        var edited = new StackSettings([.. Generic[..3], new("Golang", [])]);
        Assert.NotEqual(ScreeningKey.ScreenBPromptVersion(new StackSettings(Generic)), ScreeningKey.ScreenBPromptVersion(edited));
    }

    [Fact]
    public void Screen_b_version_fits_column()
    {
        Assert.True(ScreeningKey.ScreenBPromptVersion(new StackSettings(Generic)).Length <= 30);
        Assert.True(ScreeningKey.ScreenAPromptVersion.Length <= 30);
    }

    [Fact]
    public void Stack_names_differ_ignores_aliases_and_order()
    {
        var stored = TestProfiles.FixtureJson();
        var reordered = ProfileLoader.Load(WithStack("""
            { "items": [ { "name": "Go", "aliases": [] }, { "name": "Python", "aliases": ["py"] },
                         { "name": "Kubernetes", "aliases": [] }, { "name": "PostgreSQL", "aliases": [] } ] }
            """));
        Assert.False(Cli.StackNamesDiffer(stored, reordered));
        Assert.True(Cli.StackNamesDiffer(stored, ProfileLoader.Load(WithoutStack())));
        Assert.True(Cli.StackNamesDiffer("{}", reordered));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Seed_prints_hint_when_stack_names_change()
    {
        using var w = new IngestWorld(DateTimeOffset.UtcNow);
        await w.SeedProfileAsync(ct: Ct);
        var output = Seed(w, n => n["stack"]!["items"]!.AsArray().Add(JsonNode.Parse("""{ "name": "Rust", "aliases": [] }""")));
        Assert.Contains(Cli.StackChangedHint, output);
        Assert.Equal(
            "The stack names changed: request B will be read again for screened jobs. Rule second checks of candidates that change will be asked again.",
            Cli.StackChangedHint);
        Assert.DoesNotContain("screen apply", output);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Seed_is_quiet_when_only_aliases_change()
    {
        using var w = new IngestWorld(DateTimeOffset.UtcNow);
        await w.SeedProfileAsync(ct: Ct);
        var output = Seed(w, n => n["stack"]!["items"]![0]!["aliases"]!.AsArray().Add("py"));
        Assert.Contains("Profile saved.", output);
        Assert.DoesNotContain("stack names", output);
    }

    private static string Seed(IngestWorld w, Action<JsonNode> change)
    {
        var node = JsonNode.Parse(IngestWorld.FixtureProfileJson())!;
        change(node);
        var file = Path.Combine(w.Root, "profile.json");
        File.WriteAllText(file, node.ToJsonString());
        var (code, output, err) = TestCli.Run("profile", "seed", "--file", file, "--connection", w.ConnectionString);
        Assert.True(code == 0, err);
        return output;
    }

    private static string Sha8(string text) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..8];

    private sealed class StackItemComparer : IEqualityComparer<StackItem>
    {
        public static readonly StackItemComparer Instance = new();
        public bool Equals(StackItem? x, StackItem? y) =>
            x is not null && y is not null && x.Name == y.Name && x.Aliases.SequenceEqual(y.Aliases);
        public int GetHashCode(StackItem obj) => obj.Name.GetHashCode(StringComparison.Ordinal);
    }
}
