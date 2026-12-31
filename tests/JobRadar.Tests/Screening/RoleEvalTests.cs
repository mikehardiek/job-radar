using JobRadar.Data.Entities;
using JobRadar.Screening;
using JobRadar.Tests.Ingest;
using Microsoft.Extensions.Configuration;

namespace JobRadar.Tests.Screening;

/// <summary>
/// <c>eval role</c> through the CLI with a fake model: the key is a sentinel and the model factory never returns the real
/// adapter, so nothing here can reach the API. The database use is reading the stored profile and the budget, and recording the spend.
/// </summary>
public sealed class RoleEvalTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string SentinelKey = "test-key-not-real-0123456789";

    private const string SalesRole =
        """{"role_family":"sales_or_presales","writes_code_share":"little","confidence":"high","quote":"you will own the sales pipeline"}""";
    private const string CodeRole =
        """{"role_family":"backend_fullstack_frontend","writes_code_share":"most","confidence":"high","quote":"write code every day"}""";
    private const string VerifierNo = """{"mostly_writes_code":"no","quote":"partner with account executives on renewals"}""";

    private static string FixturePath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "role-eval-sample.jsonl");

    private static Func<IConfiguration, Func<string, EnvironmentVariableTarget, string?>, IScreeningModel?> WhenKeyed(FakeScreeningModel m)
        => (c, e) => ApiKey.Resolve(c, e) is null ? null : m;

    private static Dictionary<string, string?> Settings(IngestWorld w, bool key = true)
    {
        var s = new Dictionary<string, string?>();
        if (key) s["Anthropic:ApiKey"] = SentinelKey;
        return s;
    }

    /// <summary>Answers by the posting: the "write code every day" posting is a code role, the rest are sales roles.</summary>
    private static FakeScreeningModel Model(Func<ModelRequest, ModelResult>? verify = null) => new(fallback: r =>
        r.Kind == ScreeningKinds.Verify ? (verify?.Invoke(r) ?? FakeScreeningModel.Ok(VerifierNo))
        : FakeScreeningModel.Ok(r.UserContent.Contains("write code every day", StringComparison.Ordinal) ? CodeRole : SalesRole));

    private static async Task<IngestWorld> WorldAsync()
    {
        var w = new IngestWorld(new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero));
        await w.SeedProfileAsync(ct: Ct);
        return w;
    }

    private static (int Code, string Out, string Err) Eval(IngestWorld w, FakeScreeningModel model, string file, params string[] extra) =>
        TestCli.Run(Settings(w), WhenKeyed(model), [.. new[] { "eval", "role", "--file", file, "--connection", w.ConnectionString }, .. extra]);

    [Fact, Trait("Category", "Integration")]
    public async Task Eval_role_with_unpriced_model_exits_1_without_calling_the_factory()
    {
        using var w = await WorldAsync();
        var factoryCalls = 0;
        var settings = Settings(w);
        settings["Screening:Model"] = "other-model";

        var (code, _, err) = TestCli.Run(settings, (_, _) => { factoryCalls++; return Model(); },
            "eval", "role", "--file", FixturePath, "--connection", w.ConnectionString);

        Assert.Equal(1, code);
        Assert.Contains("No prices for model 'other-model'", err);
        Assert.Equal(0, factoryCalls);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task False_removal_is_counted_and_exits_4()
    {
        using var w = await WorldAsync();
        var model = Model();

        var (code, output, err) = Eval(w, model, FixturePath);

        Assert.Equal(4, code);
        Assert.Contains("false removals: 1, missed removals: 0, not checked: 0, $", output);
        Assert.DoesNotContain(SentinelKey, output + err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Keep_case_flagged_unsure_is_not_a_false_removal()
    {
        using var w = await WorldAsync();
        var model = Model(_ => FakeScreeningModel.Ok("""{"mostly_writes_code":"yes","quote":"partner with account executives on renewals"}"""));

        var (code, output, _) = Eval(w, model, FixturePath);

        Assert.Equal(0, code);
        Assert.Contains("false removals: 0, missed removals: 1, not checked: 0, $", output);
        Assert.Contains("flagged unsure", output);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Unchecked_case_exits_4()
    {
        using var w = await WorldAsync();
        var model = Model(_ => FakeScreeningModel.Failed());

        var (code, output, _) = Eval(w, model, FixturePath);

        Assert.Equal(4, code);
        Assert.Contains("not checked: 2", output);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Report_table_has_one_row_per_case()
    {
        using var w = await WorldAsync();
        var model = Model();
        var outFile = Path.Combine(w.Root, "report.md");

        var (_, output, _) = Eval(w, model, FixturePath, "--out", outFile);

        var text = await File.ReadAllTextAsync(outFile, Ct);
        var rows = text.Split('\n').Where(l => l.StartsWith("| s", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, rows.Count);
        Assert.Contains("| s1 | backend_fullstack_frontend | yes | - | pass | keep | no |", text);
        Assert.Contains("| s2 | sales_or_presales | yes | no | removed | remove | no |", text);
        Assert.Contains("false removals:", text);
        Assert.DoesNotContain("false removals:", output);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Bad_max_usd_and_missing_key_exit_1()
    {
        using var w = await WorldAsync();
        var model = Model();

        Assert.Equal(1, Eval(w, model, FixturePath, "--max-usd", "0,5").Code);
        Assert.Empty(model.Requests);

        var (code, _, err) = TestCli.Run(Settings(w, key: false), WhenKeyed(model),
            "eval", "role", "--file", FixturePath, "--connection", w.ConnectionString);
        Assert.Equal(1, code);
        Assert.Contains(ApiKey.EnvironmentName, err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Unwritable_out_exits_1_before_any_call()
    {
        using var w = await WorldAsync();
        var model = Model();

        var missingFolder = Path.Combine(w.Root, "no-such-folder", "report.md");
        var (code, output, err) = Eval(w, model, FixturePath, "--out", missingFolder);
        Assert.Equal(1, code);
        Assert.Contains("--out", err);
        Assert.Empty(model.Requests);
        Assert.DoesNotContain(SentinelKey, output + err);

        var (folderCode, _, folderErr) = Eval(w, model, FixturePath, "--out", w.Root);
        Assert.Equal(1, folderCode);
        Assert.Contains("--out", folderErr);
        Assert.Empty(model.Requests);

        // A writable path passes the check and leaves nothing behind when it did not exist.
        Assert.Null(JobRadar.Worker.Cli.OutPathProblem(new FileInfo(Path.Combine(w.Root, "fresh.md"))));
        Assert.False(File.Exists(Path.Combine(w.Root, "fresh.md")));
    }

    private static async Task<decimal> SpentTodayAsync(IngestWorld w)
    {
        await using var conn = new Microsoft.Data.SqlClient.SqlConnection(w.ConnectionString);
        await conn.OpenAsync(Ct);
        return await SpendBudget.SpentAsync(conn, SpendBudget.RunDayStart(DateTimeOffset.UtcNow), Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Eval_role_calls_count_against_the_budget_and_stay_inside_it()
    {
        using var w = await WorldAsync();
        var model = Model();

        var (code, output, _) = Eval(w, model, FixturePath);
        Assert.Equal(4, code);
        Assert.NotEmpty(model.Requests);
        var spent = await SpentTodayAsync(w);
        Assert.True(spent > 0m, output);

        // The day's budget is now exactly spent: the next eval makes no call.
        var settings = Settings(w);
        settings["Screening:DailyBudgetUsd"] = spent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var again = Model();
        var (againCode, againOutput, _) = TestCli.Run(settings, WhenKeyed(again), "eval", "role", "--file", FixturePath, "--connection", w.ConnectionString);
        Assert.Equal(4, againCode);
        Assert.Contains("not checked: 3", againOutput);
        Assert.Empty(again.Requests);
        Assert.Equal(spent, await SpentTodayAsync(w));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Cap_leaves_cases_unchecked_without_calling()
    {
        using var w = await WorldAsync();
        var model = Model();

        var (code, output, _) = Eval(w, model, FixturePath, "--max-usd", "0");

        Assert.Equal(4, code);
        Assert.Contains("not checked: 3", output);
        Assert.Empty(model.Requests);
    }
}
