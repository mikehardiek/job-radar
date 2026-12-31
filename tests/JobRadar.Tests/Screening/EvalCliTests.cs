using System.Text.RegularExpressions;
using JobRadar.Ingest;
using JobRadar.Tests.Ingest;
using JobRadar.Tests.Screening.Eval;
using JobRadar.Worker;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Screening;

/// <summary><c>eval screen</c> through the CLI with a fake model; the test settings resolve no real key, so nothing reaches the API.</summary>
public sealed class EvalCliTests : ScreenCliTestBase
{
    private static string WriteLabels(IngestWorld w, params string[] lines)
    {
        var file = Path.Combine(w.Root, "labels.jsonl");
        File.WriteAllLines(file, lines);
        return file;
    }

    private static async Task<int> ScreeningRowsAsync(IngestWorld w)
    {
        await using var db = w.Db();
        return await db.Screenings.CountAsync(Ct);
    }

    private static async Task<long> JobIdAsync(IngestWorld w)
    {
        await using var db = w.Db();
        return (await db.Jobs.SingleAsync(j => j.AtsId == "s1", Ct)).Id;
    }

    private static async Task<IngestWorld> ProfiledWorldAsync()
    {
        var w = await WorldAsync();
        var node = System.Text.Json.Nodes.JsonNode.Parse(TestProfiles.FixtureJson())!;
        node["prune"] = System.Text.Json.Nodes.JsonNode.Parse("""{ "rules": ["language", "cloud"], "languages": { "required": ["Fortran"] }, "clouds": { "pruneWhenOnly": ["ExampleCloud"] } }""");
        node["rules"] = System.Text.Json.Nodes.JsonNode.Parse("""{ "enabled": ["language"] }""");
        await w.SeedProfileAsync(node.ToJsonString(), Ct);
        return w;
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Dry_run_makes_no_call_and_writes_nothing()
    {
        using var w = await ProfiledWorldAsync();
        Ingest(w);
        var file = WriteLabels(w, EvalFixtures.SampleLines());
        var cache = Path.Combine(w.Root, "cache.jsonl");
        var model = EvalFixtures.Model();

        var (code, _, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(model),
            "eval", "screen", "--file", file, "--cache", cache, "--dry-run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Empty(model.Requests);
        Assert.Equal(0, await ScreeningRowsAsync(w));
        Assert.False(File.Exists(cache));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Dry_run_prints_expected_and_at_most()
    {
        using var w = await ProfiledWorldAsync();
        Ingest(w);
        var jobId = await JobIdAsync(w);
        var linked = $$"""{"id":"lnk-1","title":"Engineer","company":"Contoso Invented","description":"Case syn-01.","expected":"keep","jobId":{{jobId}}}""";
        var file = WriteLabels(w, [.. EvalFixtures.SampleLines(), linked]);

        var (code, output, err) = TestCli.Run(Settings(w), "eval", "screen", "--file", file, "--dry-run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Matches(new Regex(@"eval screen \(dry run\): 9 cases, 1 linked \(0 need no call\), \d+ calls expected, about \$\d+\.\d{4}, at most \$\d+\.\d{4}",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)), output);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Eval_screen_writes_report_to_out()
    {
        using var w = await ProfiledWorldAsync();
        Ingest(w);
        var file = WriteLabels(w, EvalFixtures.SampleLines());
        var outFile = Path.Combine(w.Root, "eval.md");
        var cache = Path.Combine(w.Root, "cache.jsonl");

        var (code, output, err) = TestCli.Run(Settings(w, ("Anthropic:ApiKey", SentinelKey)), WhenKeyed(EvalFixtures.Model()),
            "eval", "screen", "--file", file, "--cache", cache, "--out", outFile, "--connection", w.ConnectionString);

        Assert.True(code == 0, err + output);
        var text = File.ReadAllText(outFile);
        Assert.Contains("any rule: 0 false prunes of 5 keep cases", text);
        Assert.Contains("missed prunes: 0", text);
        Assert.Contains("eval screen: wrote 8 cases", output);
        Assert.True(File.ReadAllLines(cache).Length > 0);
        Assert.Equal(0, await ScreeningRowsAsync(w));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Eval_screen_refuses_bad_file_with_line()
    {
        using var w = await ProfiledWorldAsync();
        var file = WriteLabels(w, EvalFixtures.SampleLines()[0], """{"id":"x","oops":1}""");
        var (code, _, err) = TestCli.Run(Settings(w), "eval", "screen", "--file", file, "--dry-run", "--connection", w.ConnectionString);
        Assert.Equal(1, code);
        Assert.Contains("line 2", err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Corrupt_cache_line_names_the_cache_file()
    {
        using var w = await ProfiledWorldAsync();
        var file = WriteLabels(w, EvalFixtures.SampleLines());
        var cache = Path.Combine(w.Root, "answers-cache.jsonl");
        File.WriteAllLines(cache, ["not json"]);

        var (code, _, err) = TestCli.Run(Settings(w), "eval", "screen", "--file", file, "--cache", cache, "--dry-run", "--connection", w.ConnectionString);

        Assert.Equal(1, code);
        Assert.Contains($"--cache {cache}: line 1:", err);
        Assert.DoesNotContain("labels.jsonl", err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Eval_screen_refuses_unpriced_model()
    {
        using var w = await ProfiledWorldAsync();
        var file = WriteLabels(w, EvalFixtures.SampleLines());
        var (code, _, err) = TestCli.Run(Settings(w, ("Screening:Model", "unpriced-model")), "eval", "screen", "--file", file, "--dry-run",
            "--connection", w.ConnectionString);
        Assert.Equal(1, code);
        Assert.Contains("unpriced-model", err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Eval_screen_refuses_when_run_lock_is_held_and_cases_are_linked()
    {
        using var w = await ProfiledWorldAsync();
        Ingest(w);
        var jobId = await JobIdAsync(w);
        var file = WriteLabels(w, $$"""{"id":"lnk-1","title":"Engineer","company":"Contoso Invented","description":"text","expected":"keep","jobId":{{jobId}}}""");
        await using var held = await RunLock.TryAcquireAsync(w.ConnectionString, Ct);
        Assert.NotNull(held);

        var (code, _, err) = TestCli.Run(Settings(w), "eval", "screen", "--file", file, "--dry-run", "--connection", w.ConnectionString);

        Assert.Equal(1, code);
        Assert.Contains(IngestRun.BusyMessage, err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Eval_screen_without_linked_cases_needs_no_lock()
    {
        using var w = await ProfiledWorldAsync();
        var file = WriteLabels(w, EvalFixtures.SampleLines());
        await using var held = await RunLock.TryAcquireAsync(w.ConnectionString, Ct);
        Assert.NotNull(held);

        var (code, _, err) = TestCli.Run(Settings(w), "eval", "screen", "--file", file, "--dry-run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task No_key_message_without_dry_run()
    {
        using var w = await ProfiledWorldAsync();
        var file = WriteLabels(w, EvalFixtures.SampleLines());
        var (code, _, err) = TestCli.Run(Settings(w), WhenKeyed(EvalFixtures.Model()), "eval", "screen", "--file", file, "--connection", w.ConnectionString);
        Assert.Equal(1, code);
        Assert.Contains(Cli.NoKeyMessage, err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Dry_run_needs_no_key()
    {
        using var w = await ProfiledWorldAsync();
        var file = WriteLabels(w, EvalFixtures.SampleLines());
        var (code, output, err) = TestCli.Run(Settings(w), "eval", "screen", "--file", file, "--dry-run", "--connection", w.ConnectionString);
        Assert.True(code == 0, err);
        Assert.Contains("eval screen (dry run): 8 cases, 0 linked", output);
    }
}
