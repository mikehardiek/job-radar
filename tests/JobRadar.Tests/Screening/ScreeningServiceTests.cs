using JobRadar.Core.Ingest;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Core.Text;
using JobRadar.Data;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Screening;
using JobRadar.Tests.Data;
using JobRadar.Tests.Ingest;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Screening;

/// <summary>
/// The screening service over LocalDB with a fake model: candidates, the spend cap, error handling and the rows it
/// stores, for the role, second-check and facts passes and the recheck. Verdicts are observed through one prefilter pass after each run. Nothing here reaches the network.
/// </summary>
public sealed class ScreeningServiceTests : IClassFixture<SqlFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 15, 30, 0, TimeSpan.Zero);
    private static readonly Profile Shadow = TestProfiles.LoadFixture();
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const long RunId = 7;

    private const string Text =
        "About the role\nYou will own the sales pipeline for the region and run product demos for prospects.\n"
        + "You will partner with account executives on renewals.";

    private const string SalesRole =
        """{"role_family":"sales_or_presales","writes_code_share":"little","confidence":"high","quote":"you will own the sales pipeline"}""";
    private const string SalesRoleUnverified =
        """{"role_family":"sales_or_presales","writes_code_share":"little","confidence":"high","quote":"manages a book of enterprise accounts"}""";
    private const string SoftwareRole =
        """{"role_family":"backend_fullstack_frontend","writes_code_share":"most","confidence":"high","quote":"run product demos for prospects"}""";
    private const string VerifierNo = """{"mostly_writes_code":"no","quote":"partner with account executives on renewals"}""";
    private const string VerifierYes = """{"mostly_writes_code":"yes","quote":"run product demos for prospects"}""";

    private readonly SqlFixture _db;
    private readonly ManualClock _clock = new(Now);
    private int _ids;

    public ScreeningServiceTests(SqlFixture db)
    {
        _db = db;
        using var ctx = db.NewContext();
        ctx.Database.ExecuteSql($"DELETE FROM Screenings; DELETE FROM VerdictChanges; DELETE FROM Verdicts; DELETE FROM JobDescriptions; DELETE FROM Jobs;");
    }

    private static ScreeningOptions Options(int concurrency = 1, int maxConsecutiveErrors = 5) =>
        new() { Concurrency = concurrency, MaxConsecutiveErrors = maxConsecutiveErrors, MaxAttempts = 2, RoleMaxTokens = 4000 };

    private static PostingFields FieldsFor(string text) => new(
        "Senior Software Engineer", "Example Co", "Remote - US", [], [], null, "Remote", null, null, null, null, null, text);

    private async Task<long> AddJobAsync(string text = Text, int ageDays = 2)
    {
        var n = ++_ids;
        var job = new JobRow
        {
            AtsType = "greenhouse", AtsId = $"s-{n}", Tenant = "example", Url = $"https://careers.example.com/jobs?gh_jid={n}",
            Company = "Example Co", CompanyNorm = Normalize.Company("Example Co"), Title = "Senior Software Engineer",
            TitleNorm = Normalize.Title("Senior Software Engineer"), Location = "Remote - US", LocationCountriesJson = "[\"US\"]",
            CountryIso = "US", Workplace = Workplace.Remote, PostedAt = Now.AddDays(-ageDays), DescriptionMd5 = new string('1', 32),
            FirstSeen = Now.AddDays(-ageDays - 1), StapplyLastSeen = Now, StapplyLastSeenSnapshot = Now, Status = JobStatus.Open,
            RowHash = new string('0', 64),
        };
        await using var db = _db.NewContext();
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Ct);
        db.JobDescriptions.Add(new JobDescriptionRow
        {
            JobId = job.Id, Compressed = DescriptionCompression.Compress(text), Length = text.Length, DescriptionHash = Hash, FetchedAt = Now,
        });
        await db.SaveChangesAsync(Ct);
        return job.Id;
    }

    private async Task<List<long>> AddJobsAsync(int count)
    {
        var ids = new List<long>();
        for (var i = 0; i < count; i++) ids.Add(await AddJobAsync(ageDays: 1 + i));
        await PrefilterAsync();
        return ids;
    }

    private async Task<long> OneJobAsync()
    {
        var job = await AddJobAsync();
        await PrefilterAsync();
        return job;
    }

    private async Task PrefilterAsync(ScreeningOptions? options = null, Profile? profile = null)
    {
        var o = options ?? Options();
        await using var conn = new SqlConnection(_db.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(Ct);
        await PrefilterService.RunAsync(conn, tx, 42,
            new PrefilterRunInputs(profile ?? Shadow, new HashSet<(string, string)>(), _clock.GetUtcNow(), null, new ScreeningInputs(o.Model, o.MaxAttempts)), Ct);
        await tx.CommitAsync(Ct);
    }

    private Task<ScreeningResult> ScreenAsync(
        IScreeningModel model, ScreeningOptions? options = null, decimal maxUsd = 1m, int? maxJobs = null, CancellationToken? ct = null,
        Action? onWriterFault = null, ScreeningPasses passes = ScreeningPasses.Role, Profile? profile = null)
    {
        _clock.Now = _clock.Now.AddMinutes(1);
        return new ScreeningService(_db.ConnectionString, model, options ?? Options(), _clock, (_, _) => Task.CompletedTask)
            { OnWriterFault = onWriterFault }
            .RunAsync(profile ?? Shadow, RunId, new ScreeningLimits(maxUsd, maxJobs, passes), ct ?? Ct);
    }

    private async Task<List<ScreeningRow>> RowsAsync()
    {
        await using var db = _db.NewContext();
        return await db.Screenings.AsNoTracking().OrderBy(s => s.Id).ToListAsync(Ct);
    }

    private async Task<VerdictRow> VerdictAsync(long job)
    {
        await using var db = _db.NewContext();
        return await db.Verdicts.AsNoTracking().SingleAsync(v => v.JobId == job, Ct);
    }

    private async Task ExecAsync(FormattableString sql)
    {
        await using var db = _db.NewContext();
        await db.Database.ExecuteSqlAsync(sql, Ct);
    }

    private static ModelResult WithStop(string text, string stop) =>
        new(text, stop, 1000, 100, 0, 0, ModelPricing.Cost(FakeScreeningModel.Prices, 1000, 100, 0, 0), UsageKnown: true, Error: null);

    private static ModelResult Costing(string text, decimal cost) =>
        new(text, "end_turn", 1000, 100, 0, 0, cost, UsageKnown: true, Error: null);

    [Fact, Trait("Category", "Integration")]
    public async Task Sales_job_with_agreeing_verifier_is_flagged_in_shadow()
    {
        var job = await OneJobAsync();
        var model = new FakeScreeningModel()
            .Enqueue("role", FakeScreeningModel.Ok(SalesRole))
            .Enqueue("verify", FakeScreeningModel.Ok(VerifierNo));

        var r = await ScreenAsync(model);
        await PrefilterAsync();

        Assert.Equal((1, 1, 0, 0, 0, false), (r.RoleCalls, r.VerifyCalls, r.FailedCalls, r.LeftForCap, r.NoDescription, r.StoppedOnErrors));
        var v = await VerdictAsync(job);
        Assert.Equal(VerdictValues.StateFlagged, v.State);
        Assert.Equal("[\"would remove: not a software role: sales or presales\"]", v.OverrideFlagsJson);
        var rows = await RowsAsync();
        Assert.Equal(2, rows.Count);
        var cost = ModelPricing.Cost(FakeScreeningModel.Prices, 1000, 100, 0, 0);
        Assert.Equal(
            (ScreeningKinds.Role, (string?)null, ScreeningKey.RolePromptVersion, ScreeningStates.Ok, true, (bool?)true, 1, (long?)RunId, Hash, cost),
            (rows[0].Kind, rows[0].Rule, rows[0].PromptVersion, rows[0].State, rows[0].CountsAsAttempt, rows[0].QuoteVerified,
             rows[0].Attempt, rows[0].RunId, rows[0].DescriptionHash, rows[0].CostUsd));
        Assert.Equal(
            (ScreeningKinds.Verify, (string?)"role", ScreeningKey.RoleVerifyPromptVersion, ScreeningStates.Ok, (bool?)true, 1, cost),
            (rows[1].Kind, rows[1].Rule, rows[1].PromptVersion, rows[1].State, rows[1].QuoteVerified, rows[1].Attempt, rows[1].CostUsd));
        Assert.All(rows, row => Assert.Equal((ScreeningKey.DefaultModel, "end_turn", "sync"), (row.Model, row.StopReason, row.Transport)));
        Assert.Equal(SalesRole, rows[0].ResultJson);
        Assert.Equal(2 * cost, r.SpentUsd);
        var requests = model.Requests.ToArray();
        Assert.Equal(("low", true, "medium", false), (requests[0].Effort, requests[0].CacheSystem, requests[1].Effort, requests[1].CacheSystem));
        Assert.Contains("you will own the sales pipeline", requests[0].UserContent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Software_job_passes_with_no_verifier_call()
    {
        var job = await OneJobAsync();
        var model = new FakeScreeningModel().Enqueue("role", FakeScreeningModel.Ok(SoftwareRole));

        var r = await ScreenAsync(model);
        await PrefilterAsync();

        Assert.Equal((1, 0), (r.RoleCalls, r.VerifyCalls));
        Assert.Single(model.Requests);
        Assert.Null((await VerdictAsync(job)).OverrideState);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Disagreeing_verifier_flags_unsure()
    {
        var job = await OneJobAsync();
        var model = new FakeScreeningModel()
            .Enqueue("role", FakeScreeningModel.Ok(SalesRole))
            .Enqueue("verify", FakeScreeningModel.Ok(VerifierYes));

        await ScreenAsync(model);
        await PrefilterAsync();

        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateFlagged, "[\"role unsure, read it\"]"), (v.State, v.OverrideFlagsJson));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Unverified_role_quote_flags_unsure_without_verifier_call()
    {
        var job = await OneJobAsync();
        var model = new FakeScreeningModel().Enqueue("role", FakeScreeningModel.Ok(SalesRoleUnverified));

        var r = await ScreenAsync(model);
        await PrefilterAsync();

        Assert.Equal((1, 0), (r.RoleCalls, r.VerifyCalls));
        Assert.False(Assert.Single(await RowsAsync()).QuoteVerified);
        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateFlagged, "[\"role unsure, read it\"]"), (v.State, v.OverrideFlagsJson));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Invalid_answer_counts_and_is_retried_once()
    {
        await OneJobAsync();
        var model = new FakeScreeningModel().Enqueue("role", FakeScreeningModel.Ok("not json"), FakeScreeningModel.Ok("{\"role_family\":7}"));

        var first = await ScreenAsync(model);
        var rows = await RowsAsync();
        Assert.Equal((ScreeningStates.Retry, "invalid answer", true, (bool?)null), (rows[0].State, rows[0].Reason, rows[0].CountsAsAttempt, rows[0].QuoteVerified));
        Assert.Equal(1, first.FailedCalls);

        await ScreenAsync(model);
        Assert.Equal(2, model.Requests.Count);
        Assert.Equal([1, 2], (await RowsAsync()).Select(x => x.Attempt));

        var third = await ScreenAsync(model);
        Assert.Equal(2, model.Requests.Count);
        Assert.Equal(0, third.RoleCalls);
    }

    [Theory]
    [InlineData("claude-other")]
    [InlineData("Claude-Haiku-5-5")]
    public void Model_id_differing_from_the_configured_model_is_refused(string adapterModel)
    {
        var model = new FakeScreeningModel { ModelId = adapterModel };

        var ex = Assert.Throws<ArgumentException>(() => new ScreeningService(_db.ConnectionString, model, Options(), _clock));
        Assert.Contains(adapterModel, ex.Message);
    }

    [Fact]
    public void Service_refuses_unpriced_model()
    {
        var model = new FakeScreeningModel { ModelId = "other-model" };
        var options = Options();
        options.Model = "other-model";

        var ex = Assert.Throws<ArgumentException>(() => new ScreeningService(_db.ConnectionString, model, options, _clock));
        Assert.Contains("No prices for model 'other-model'", ex.Message);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Error_row_stores_the_reservations_of_its_maybe_billed_attempts()
    {
        await OneJobAsync();
        var worst = ModelPricing.WorstCase(FakeScreeningModel.Prices, ScreeningRequests.Role(FieldsFor(Text), Options()));
        var model = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Failed("timed out", FailureKind.MaybeBilled));

        var r = await ScreenAsync(model);

        var row = Assert.Single(await RowsAsync());
        Assert.Equal(2, model.Requests.Count);   // a maybe-billed failure is retried once
        Assert.Equal((ScreeningStates.Retry, false), (row.State, row.CountsAsAttempt));
        Assert.Equal(2 * worst, r.SpentUsd);    // each attempt charged its reservation
        Assert.Equal(decimal.Round(r.SpentUsd, 6), row.CostUsd);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Error_row_of_a_call_never_sent_costs_nothing()
    {
        await OneJobAsync();
        var model = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Failed());

        var r = await ScreenAsync(model);

        Assert.Equal((0m, 0m), (r.SpentUsd, Assert.Single(await RowsAsync()).CostUsd));
        Assert.Single(model.Requests);
    }

    private const string Broken = " BROKEN-POSTING";

    private static FakeScreeningModel FailingOnBroken(ModelResult failure) =>
        new(fallback: r => r.UserContent.Contains(Broken, StringComparison.Ordinal) ? failure : FakeScreeningModel.Ok(SoftwareRole));

    [Theory, Trait("Category", "Integration")]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Refused_key_stops_the_run_at_the_first_call_and_keeps_the_error(int status)
    {
        await AddJobsAsync(8);
        var refused = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Failed("invalid x-api-key", FailureKind.Rejected, status));

        var r = await ScreenAsync(refused, Options(maxConsecutiveErrors: 5), passes: ScreeningPasses.All);

        Assert.Equal((1, true), (refused.Requests.Count, r.StoppedOnErrors));
        Assert.Equal(status, r.KeyRefused?.HttpStatus);
        Assert.Contains("invalid x-api-key", r.KeyRefused?.Error);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Other_errors_leave_no_refused_key()
    {
        await AddJobsAsync(2);
        var model = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Failed("overloaded", FailureKind.Rejected, 529));

        var r = await ScreenAsync(model, Options(maxConsecutiveErrors: 5));

        Assert.Null(r.KeyRefused);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Unauthorized_run_uses_no_attempts_and_stops()
    {
        await AddJobsAsync(8);
        var unauthorized = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Failed("unauthorized", FailureKind.Rejected, 401));

        var r = await ScreenAsync(unauthorized, Options(maxConsecutiveErrors: 5));

        Assert.Equal((1, true), (unauthorized.Requests.Count, r.StoppedOnErrors));
        var rows = await RowsAsync();
        Assert.Single(rows);
        Assert.All(rows, row => Assert.Equal((false, 0m), (row.CountsAsAttempt, row.CostUsd)));
        Assert.Equal(0m, r.SpentUsd);

        var good = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Ok(SoftwareRole));
        var second = await ScreenAsync(good);

        Assert.Equal((8, false), (second.RoleCalls, second.StoppedOnErrors));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Three_rejections_before_an_answer_stop_only_that_kind_without_counting()
    {
        var ids = await AddJobsAsync(5);
        await SeedOkAsync(ids[4], ScreeningKinds.Role, SoftwareRole);   // a facts candidate; the other four need a role call
        static ModelResult Rejected() => FakeScreeningModel.Failed("bad request", FailureKind.Rejected, 400);
        var model = new FakeScreeningModel(fallback: req => req.Kind switch
        {
            ScreeningKinds.Role => Rejected(),
            ScreeningKinds.ScreenA => FakeScreeningModel.Ok(AJson),
            ScreeningKinds.ScreenB => FakeScreeningModel.Ok(BJson),
            _ => throw new InvalidOperationException($"unexpected {req.Kind} call"),
        });

        // Two consecutive errors would stop the run: the rejections before an answer do not feed that counter.
        var r = await ScreenAsync(model, Options(maxConsecutiveErrors: 2), passes: ScreeningPasses.All);

        Assert.Equal([ScreeningKinds.Role, ScreeningKinds.Role, ScreeningKinds.Role, ScreeningKinds.ScreenA, ScreeningKinds.ScreenB], Kinds(model));
        Assert.Equal((3, 2, false), (r.RoleCalls, r.FactCalls, r.StoppedOnErrors));
        Assert.Equal([ScreeningKinds.Role], r.RejectedKinds);
        var roleRows = (await RowsAsync()).Where(x => x.Kind == ScreeningKinds.Role && x.State != ScreeningStates.Ok).ToList();
        Assert.Equal(3, roleRows.Count);
        Assert.All(roleRows, row => Assert.Equal((ScreeningStates.Retry, false, 0m), (row.State, row.CountsAsAttempt, row.CostUsd)));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task One_rejected_newest_job_does_not_stop_the_run()
    {
        var bad = await AddJobAsync(Text + Broken, ageDays: 0);   // the newest posting: always picked first
        await AddJobsAsync(3);
        var model = FailingOnBroken(FakeScreeningModel.Failed("bad request", FailureKind.Rejected, 400));

        var r = await ScreenAsync(model);

        Assert.Equal((4, false), (r.RoleCalls, r.StoppedOnErrors));
        Assert.Empty(r.RejectedKinds);
        var rows = await RowsAsync();
        Assert.Equal(3, rows.Count(x => x.State == ScreeningStates.Ok));
        var badRow = Assert.Single(rows, x => x.JobId == bad);
        Assert.Equal((ScreeningStates.Retry, false), (badRow.State, badRow.CountsAsAttempt));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task B_rejected_for_every_job_while_role_and_a_answer_uses_no_attempts_and_stops_b()
    {
        await AddJobsAsync(5);
        var model = new FakeScreeningModel(fallback: req => req.Kind switch
        {
            ScreeningKinds.Role => FakeScreeningModel.Ok(SoftwareRole),
            ScreeningKinds.ScreenA => FakeScreeningModel.Ok(AJson),
            ScreeningKinds.ScreenB => FakeScreeningModel.Failed("schema refused", FailureKind.Rejected, 400),
            _ => throw new InvalidOperationException($"unexpected {req.Kind} call"),
        });

        var r = await ScreenAsync(model, passes: ScreeningPasses.All);

        Assert.Equal((5, 8, false), (r.RoleCalls, r.FactCalls, r.StoppedOnErrors));
        Assert.Equal([ScreeningKinds.ScreenB], r.RejectedKinds);
        var rows = await RowsAsync();
        Assert.Equal(5, rows.Count(x => x.Kind == ScreeningKinds.ScreenA && x.State == ScreeningStates.Ok));
        var bRows = rows.Where(x => x.Kind == ScreeningKinds.ScreenB).ToList();
        Assert.Equal(3, bRows.Count);
        Assert.All(bRows, row => Assert.False(row.CountsAsAttempt));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rejection_after_that_kind_answered_counts()
    {
        var ids = await AddJobsAsync(2);   // ids[0] is the newest posting
        foreach (var id in ids) await SeedOkAsync(id, ScreeningKinds.Role, SoftwareRole);
        var model = new FakeScreeningModel()
            .Enqueue(ScreeningKinds.ScreenA, FakeScreeningModel.Ok(AJson), FakeScreeningModel.Ok(AJson))
            .Enqueue(ScreeningKinds.ScreenB, FakeScreeningModel.Ok(BJson), FakeScreeningModel.Failed("bad request", FailureKind.Rejected, 400));

        var r = await ScreenAsync(model, passes: ScreeningPasses.Facts);

        Assert.Empty(r.RejectedKinds);
        var b = (await RowsAsync()).Single(x => x.Kind == ScreeningKinds.ScreenB && x.State != ScreeningStates.Ok);
        Assert.Equal((ids[1], true), (b.JobId, b.CountsAsAttempt));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Answers_of_one_kind_do_not_make_another_kinds_rejection_count()
    {
        var job = await OneJobAsync();
        var model = new FakeScreeningModel()
            .Enqueue(ScreeningKinds.Role, FakeScreeningModel.Ok(SoftwareRole))
            .Enqueue(ScreeningKinds.ScreenA, FakeScreeningModel.Failed("bad request", FailureKind.Rejected, 400))
            .Enqueue(ScreeningKinds.ScreenB, FakeScreeningModel.Ok(BJson));

        // The role pass answers first; A's rejection in the facts pass of the same run is still before A's first answer.
        var r = await ScreenAsync(model, passes: ScreeningPasses.All);

        Assert.Equal([ScreeningKinds.Role, ScreeningKinds.ScreenA, ScreeningKinds.ScreenB], Kinds(model));
        Assert.Equal((1, 2, false), (r.RoleCalls, r.FactCalls, r.StoppedOnErrors));
        var a = (await RowsAsync()).Single(x => x.Kind == ScreeningKinds.ScreenA);
        Assert.Equal((job, ScreeningStates.Retry, false), (a.JobId, a.State, a.CountsAsAttempt));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task One_cap_covers_role_verify_and_facts_in_one_run()
    {
        await OneJobAsync();
        var fields = FieldsFor(Text);
        var worstRole = ModelPricing.WorstCase(FakeScreeningModel.Prices, ScreeningRequests.Role(fields, Options()));
        var worstVerify = ModelPricing.WorstCase(FakeScreeningModel.Prices, ScreeningRequests.Verify(fields, Options()));
        var worstA = ModelPricing.WorstCase(FakeScreeningModel.Prices, RequestA());
        var model = new FakeScreeningModel(fallback: req => req.Kind switch
        {
            ScreeningKinds.Role => Costing(SalesRole, ModelPricing.WorstCase(FakeScreeningModel.Prices, req)),
            ScreeningKinds.Verify => Costing(VerifierYes, ModelPricing.WorstCase(FakeScreeningModel.Prices, req)),   // unsure: gets facts
            ScreeningKinds.ScreenA => Costing(AJson, ModelPricing.WorstCase(FakeScreeningModel.Prices, req)),
            _ => throw new InvalidOperationException($"unexpected {req.Kind} call"),
        });

        var r = await ScreenAsync(model, passes: ScreeningPasses.All, maxUsd: worstRole + worstVerify + worstA);

        Assert.Equal([ScreeningKinds.Role, ScreeningKinds.Verify, ScreeningKinds.ScreenA], Kinds(model));
        Assert.Equal((1, 1, 1, 1), (r.RoleCalls, r.VerifyCalls, r.FactCalls, r.LeftForCap));
        Assert.Equal(worstRole + worstVerify + worstA, r.SpentUsd);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rejected_request_after_an_answer_is_given_up_after_max_attempts()
    {
        var bad = await AddJobAsync(Text + Broken, ageDays: 10);
        var model = FailingOnBroken(FakeScreeningModel.Failed("bad request", FailureKind.Rejected, 400));

        // Each run first answers a newer job, so the broken job's rejection counts.
        for (var run = 0; run < 3; run++)
        {
            await AddJobAsync(ageDays: 5 - run);
            await PrefilterAsync();
            var r = await ScreenAsync(model);
            Assert.Equal((run < 2 ? 2 : 1, false), (r.RoleCalls, r.StoppedOnErrors));
        }

        var badRows = (await RowsAsync()).Where(x => x.JobId == bad).ToList();
        Assert.Equal(2, badRows.Count);
        Assert.All(badRows, row => Assert.Equal((true, 0m, "error"), (row.CountsAsAttempt, row.CostUsd, row.StopReason)));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Always_failing_body_is_given_up_after_max_attempts()
    {
        var bad = await AddJobAsync(Text + Broken, ageDays: 10);
        var model = FailingOnBroken(FakeScreeningModel.Failed("unreadable body", FailureKind.MaybeBilled, 200));
        var worst = ModelPricing.WorstCase(FakeScreeningModel.Prices, ScreeningRequests.Role(FieldsFor(Text + Broken), Options()));

        for (var run = 0; run < 3; run++)
        {
            await AddJobAsync(ageDays: 5 - run);
            await PrefilterAsync();
            var r = await ScreenAsync(model);
            Assert.Equal(run < 2 ? 2 : 1, r.RoleCalls);
        }

        var badRows = (await RowsAsync()).Where(x => x.JobId == bad).ToList();
        Assert.Equal(2, badRows.Count);
        Assert.All(badRows, row => Assert.Equal((true, decimal.Round(2 * worst, 6)), (row.CountsAsAttempt, row.CostUsd)));
        Assert.Equal(4, model.Requests.Count(q => q.UserContent.Contains(Broken, StringComparison.Ordinal)));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Sole_always_failing_body_is_given_up_after_max_attempts()
    {
        // No other job answers first: the 200 alone shows the key, account and request are fine, so each failure counts.
        await OneJobAsync();
        var model = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Failed("unreadable body", FailureKind.MaybeBilled, 200));

        var calls = new List<int>();
        for (var run = 0; run < 3; run++) calls.Add((await ScreenAsync(model)).RoleCalls);

        Assert.Equal([1, 1, 0], calls);
        var rows = await RowsAsync();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal((ScreeningStates.Retry, true), (row.State, row.CountsAsAttempt)));
        Assert.Equal(4, model.Requests.Count);   // each call retried once as maybe billed, then never called again
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData(null)]
    [InlineData(200)]
    public async Task B_failing_maybe_billed_while_a_answers_stops_b_on_its_own_errors(int? status)
    {
        var ids = await AddJobsAsync(8);
        foreach (var id in ids) await SeedOkAsync(id, ScreeningKinds.Role, SoftwareRole);
        var model = new FakeScreeningModel(fallback: req => req.Kind switch
        {
            ScreeningKinds.ScreenA => FakeScreeningModel.Ok(AJson),
            ScreeningKinds.ScreenB => FakeScreeningModel.Failed("timed out", FailureKind.MaybeBilled, status),
            _ => throw new InvalidOperationException($"unexpected {req.Kind} call"),
        });

        // A's answers reset the run's error counter after every B failure; B's own counter is not reset by them.
        var r = await ScreenAsync(model, Options(maxConsecutiveErrors: 2), passes: ScreeningPasses.Facts);

        Assert.False(r.StoppedOnErrors);
        Assert.Equal([ScreeningKinds.ScreenB], r.ErrorStoppedKinds);
        Assert.Empty(r.RejectedKinds);
        Assert.True(r.StoppedOnFailures);
        var rows = await RowsAsync();
        Assert.Equal(8, rows.Count(x => x.Kind == ScreeningKinds.ScreenA && x.State == ScreeningStates.Ok));
        var bRows = rows.Where(x => x.Kind == ScreeningKinds.ScreenB).ToList();
        Assert.Equal(2, bRows.Count);
        Assert.Equal(4, model.Requests.Count(q => q.Kind == ScreeningKinds.ScreenB));
        // Without a status B has never answered, so its failures use no attempt; after a 200 they do.
        Assert.All(bRows, row => Assert.Equal(status is not null, row.CountsAsAttempt));
        Assert.Equal(10, r.FactCalls);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task One_kinds_errors_are_reset_only_by_its_own_success()
    {
        var ids = await AddJobsAsync(4);
        foreach (var id in ids) await SeedOkAsync(id, ScreeningKinds.Role, SoftwareRole);
        // B fails, answers, then fails twice: its counter restarts after its own answer, so it stops only at the end.
        var model = new FakeScreeningModel(fallback: req => req.Kind == ScreeningKinds.ScreenA
                ? FakeScreeningModel.Ok(AJson)
                : throw new InvalidOperationException("no queued B result"))
            .Enqueue(ScreeningKinds.ScreenB, FakeScreeningModel.Failed(), FakeScreeningModel.Ok(BJson), FakeScreeningModel.Failed(),
                FakeScreeningModel.Failed());

        var r = await ScreenAsync(model, Options(maxConsecutiveErrors: 2), passes: ScreeningPasses.Facts);

        Assert.Equal([ScreeningKinds.ScreenB], r.ErrorStoppedKinds);
        Assert.Equal(4, model.Requests.Count(q => q.Kind == ScreeningKinds.ScreenB));
        Assert.Equal(8, r.FactCalls);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Transport_errors_do_not_use_attempts()
    {
        await OneJobAsync();
        var model = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Failed("HttpRequestException: connection reset"));

        for (var i = 0; i < 3; i++)
        {
            var r = await ScreenAsync(model);
            Assert.Equal((1, 1, false), (r.RoleCalls, r.FailedCalls, r.StoppedOnErrors));
        }

        var rows = await RowsAsync();
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.Equal((ScreeningStates.Retry, false, "error: HttpRequestException: connection reset", "error"),
            (row.State, row.CountsAsAttempt, row.Reason, row.StopReason)));
        Assert.Equal([1, 2, 3], rows.Select(x => x.Attempt));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Consecutive_errors_stop_the_run()
    {
        await AddJobsAsync(10);
        var model = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Failed());

        var r = await ScreenAsync(model, Options(maxConsecutiveErrors: 5));

        Assert.Equal(5, model.Requests.Count);
        Assert.Equal((5, 5, true, 0), (r.RoleCalls, r.FailedCalls, r.StoppedOnErrors, r.LeftForCap));
        Assert.Equal(5, (await RowsAsync()).Count);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Max_tokens_and_refusal_are_classified()
    {
        await OneJobAsync();
        var model = new FakeScreeningModel().Enqueue("role", WithStop(SalesRole, "max_tokens"), WithStop(SalesRole, "refusal"));

        await ScreenAsync(model);
        await ScreenAsync(model);

        var rows = await RowsAsync();
        Assert.Equal(
            [(ScreeningStates.Retry, "max_tokens", true, "max_tokens"), (ScreeningStates.Retry, "refusal", true, "refusal")],
            rows.Select(x => (x.State, x.Reason, x.CountsAsAttempt, x.StopReason)));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Cap_stops_new_calls_and_keeps_stored_rows()
    {
        await AddJobsAsync(5);
        var worst = ModelPricing.WorstCase(FakeScreeningModel.Prices, ScreeningRequests.Role(FieldsFor(Text), Options()));
        var model = new FakeScreeningModel(fallback: req =>
        {
            Assert.Equal(worst, ModelPricing.WorstCase(FakeScreeningModel.Prices, req));
            return Costing(SoftwareRole, ModelPricing.WorstCase(FakeScreeningModel.Prices, req));
        });

        var r = await ScreenAsync(model, Options(concurrency: 1), maxUsd: 2 * worst);

        Assert.Equal((2, 3), (r.RoleCalls, r.LeftForCap));
        Assert.Equal(2, (await RowsAsync()).Count);
        Assert.True(r.SpentUsd <= 2 * worst);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Actual_cost_above_estimate_is_counted_and_overshoots_the_cap_by_at_most_the_calls_in_flight()
    {
        await AddJobsAsync(8);
        var worst = ModelPricing.WorstCase(FakeScreeningModel.Prices, ScreeningRequests.Role(FieldsFor(Text), Options()));
        const decimal overrun = 1.25m;   // each call really costs a quarter more than its reservation
        var model = new FakeScreeningModel(fallback: req => Costing(SoftwareRole, ModelPricing.WorstCase(FakeScreeningModel.Prices, req) * overrun));
        var cap = worst * 3.5m;
        const int concurrency = 4;

        var r = await ScreenAsync(model, Options(concurrency: concurrency), maxUsd: cap);

        // The true cost is counted, so the next reservation sees it; only calls already in flight can pass the cap.
        var bound = cap + concurrency * worst * (overrun - 1m);
        Assert.True(r.SpentUsd <= bound, $"spent {r.SpentUsd} over {bound}");
        Assert.Equal(r.RoleCalls * worst * overrun, r.SpentUsd);
        Assert.True(r.LeftForCap > 0);
        Assert.Equal(8, r.RoleCalls + r.LeftForCap);
        var rows = await RowsAsync();
        Assert.Equal(r.RoleCalls, rows.Count);
        Assert.Equal(decimal.Round(worst * overrun, 6), rows[0].CostUsd);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Cap_covers_verifier_calls()
    {
        var job = await OneJobAsync();
        const decimal cap = 0.01m;
        var model = new FakeScreeningModel().Enqueue("role", Costing(SalesRole, cap)).Enqueue("verify", FakeScreeningModel.Ok(VerifierNo));

        var r = await ScreenAsync(model, maxUsd: cap);
        await PrefilterAsync();

        Assert.Equal((1, 0, 1), (r.RoleCalls, r.VerifyCalls, r.LeftForCap));
        Assert.Equal(VerdictValues.StatePendingRecheck, (await VerdictAsync(job)).State);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Exhausted_verifier_flags_unsure()
    {
        var job = await OneJobAsync();
        var model = new FakeScreeningModel()
            .Enqueue("role", FakeScreeningModel.Ok(SalesRole))
            .Enqueue("verify", FakeScreeningModel.Ok("not json"), WithStop(VerifierNo, "max_tokens"));

        await ScreenAsync(model);
        await ScreenAsync(model);
        var third = await ScreenAsync(model);
        await PrefilterAsync();

        Assert.Equal(3, model.Requests.Count);
        Assert.Equal((0, 0), (third.RoleCalls, third.VerifyCalls));
        Assert.Equal([1, 2], (await RowsAsync()).Where(x => x.Kind == ScreeningKinds.Verify).Select(x => x.Attempt));
        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateFlagged, "[\"role unsure, read it\"]"), (v.State, v.OverrideFlagsJson));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Changed_stored_text_needs_new_check()
    {
        var job = await OneJobAsync();
        var model = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Ok(SoftwareRole));
        await ScreenAsync(model);
        await ScreenAsync(model);
        Assert.Single(model.Requests);

        await ExecAsync($"UPDATE JobDescriptions SET DescriptionHash = {OtherHash} WHERE JobId = {job}");
        var r = await ScreenAsync(model);

        Assert.Equal(1, r.RoleCalls);
        var rows = await RowsAsync();
        Assert.Equal([Hash, OtherHash], rows.Select(x => x.DescriptionHash));
        Assert.Equal(1, rows[1].Attempt);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Failed_fetch_is_not_called()
    {
        var job = await AddJobAsync();
        await ExecAsync($"UPDATE JobDescriptions SET FetchFailed = 1 WHERE JobId = {job}");
        await PrefilterAsync();
        var model = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Ok(SoftwareRole));

        var r = await ScreenAsync(model);

        Assert.Empty(model.Requests);
        Assert.Equal((0, 1), (r.RoleCalls, r.NoDescription));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rows_are_saved_before_the_run_is_cancelled()
    {
        await AddJobsAsync(4);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var calls = 0;
        var model = new FakeScreeningModel(fallback: _ =>
        {
            if (++calls == 3)
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }
            return FakeScreeningModel.Ok(SoftwareRole);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ScreenAsync(model, Options(concurrency: 1), ct: cts.Token));

        Assert.Equal(2, (await RowsAsync()).Count);
    }

    /// <summary>A model whose calls run <paramref name="call"/> with the token they were given.</summary>
    private sealed class TokenModel(Func<ModelRequest, CancellationToken, Task<ModelResult>> call) : IScreeningModel
    {
        public string ModelId => ScreeningKey.DefaultModel;

        public int Calls;

        public async Task<ModelResult> CallAsync(ModelRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return await call(request, ct);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rows_are_saved_when_another_worker_throws_and_its_call_in_flight_is_not_cancelled()
    {
        var failing = await AddJobAsync(ageDays: 1);
        var slow = await AddJobAsync(Text + SlowMarker, ageDays: 2);
        await PrefilterAsync();
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thrown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new TokenModel(async (req, ct) =>
        {
            Assert.Contains(SlowMarker, req.UserContent, StringComparison.Ordinal);   // the failing job is never called
            slowStarted.TrySetResult();
            await thrown.Task.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
            // Still in flight after the other worker threw: a cancelled token would end this call and lose its paid result.
            await Task.Delay(200, ct);
            return FakeScreeningModel.Ok(SoftwareRole);
        });
        ScreeningResult? finished = null;
        _clock.Now = _clock.Now.AddMinutes(1);
        var service = new ScreeningService(_db.ConnectionString, model, Options(concurrency: 2), _clock, (_, _) => Task.CompletedTask)
        {
            BeforeCall = id =>
            {
                if (id != failing) return;
                Assert.True(slowStarted.Task.Wait(TimeSpan.FromSeconds(30)), "the slow call never started");
                thrown.TrySetResult();
                throw new InvalidOperationException("transient failure injected by the test");
            },
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RunAsync(Shadow, RunId, new ScreeningLimits(1m, null, ScreeningPasses.Role), Ct, r => finished = r));

        Assert.Equal("transient failure injected by the test", ex.Message);
        Assert.Equal(1, model.Calls);
        var row = Assert.Single(await RowsAsync());
        Assert.Equal((slow, ScreeningKinds.Role, ScreeningStates.Ok), (row.JobId, row.Kind, row.State));
        Assert.NotNull(finished);
        Assert.Equal(1, finished!.RoleCalls);
        Assert.Equal(decimal.Round(finished.SpentUsd, 6), row.CostUsd);
        Assert.True(finished.SpentUsd > 0m);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Worker_exception_starts_no_new_job_and_is_rethrown_after_the_pass()
    {
        await AddJobsAsync(5);   // newest first; the second job's worker throws
        var started = new List<long>();
        var model = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Ok(SoftwareRole));
        _clock.Now = _clock.Now.AddMinutes(1);
        var service = new ScreeningService(_db.ConnectionString, model, Options(concurrency: 1), _clock, (_, _) => Task.CompletedTask)
        {
            BeforeCall = id =>
            {
                started.Add(id);
                if (started.Count == 2) throw new InvalidOperationException("injected");
            },
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RunAsync(Shadow, RunId, new ScreeningLimits(1m, null, ScreeningPasses.All), Ct));

        Assert.Equal(2, started.Count);   // no job after the fault was started, and no later pass ran
        Assert.Single(model.Requests);
        Assert.Single(await RowsAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Quote_check_failure_still_stores_the_paid_row_and_recheck_repairs_it()
    {
        var job = await OneJobAsync();
        await SeedOkAsync(job, ScreeningKinds.Role, SoftwareRole);
        var model = new FakeScreeningModel()
            .Enqueue(ScreeningKinds.ScreenA, FakeScreeningModel.Ok(AJson))
            .Enqueue(ScreeningKinds.ScreenB, FakeScreeningModel.Ok(BJson));   // any later call throws
        _clock.Now = _clock.Now.AddMinutes(1);
        var service = new ScreeningService(_db.ConnectionString, model, Options(), _clock, (_, _) => Task.CompletedTask)
        {
            OnCheck = kind =>
            {
                if (kind == ScreeningKinds.ScreenA) throw new System.Text.RegularExpressions.RegexMatchTimeoutException("posting", "tag", TimeSpan.FromMilliseconds(100));
            },
        };

        var r = await service.RunAsync(Shadow, RunId, new ScreeningLimits(1m, null, ScreeningPasses.Facts), Ct);

        Assert.Equal((2, 0), (r.FactCalls, r.FailedCalls));
        var a = (await RowsAsync()).Single(x => x.Kind == ScreeningKinds.ScreenA);
        Assert.Equal((ScreeningStates.Ok, (string?)null), (a.State, a.ChecksJson));

        var next = await ScreenAsync(model, passes: ScreeningPasses.Facts);

        Assert.Equal((1, 0), (next.Rechecked, next.FactCalls));
        Assert.True(ScreenAAnswer.TryParse(AJson, out var parsedA));
        Assert.Equal(FactChecks.CheckA(parsedA!, ScreeningRequests.Evidence(FieldsFor(Text)), truncated: false).ToJson(),
            (await RowsAsync()).Single(x => x.Kind == ScreeningKinds.ScreenA).ChecksJson);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Recheck_row_whose_checks_throw_is_left_and_the_others_go_on()
    {
        await AddJobsAsync(2);
        var model = new FakeScreeningModel(fallback: req => req.Kind switch
        {
            ScreeningKinds.Role => FakeScreeningModel.Ok(SoftwareRole),
            ScreeningKinds.ScreenA => FakeScreeningModel.Ok(AJson),
            ScreeningKinds.ScreenB => FakeScreeningModel.Ok(BJson),
            _ => throw new InvalidOperationException($"unexpected {req.Kind} call"),
        });
        await ScreenAsync(model, passes: ScreeningPasses.Role | ScreeningPasses.Facts);
        await ExecAsync($"UPDATE Screenings SET ChecksJson = NULL WHERE Kind IN ('screen_a', 'screen_b')");
        var first = (await RowsAsync()).Where(x => x.Kind is ScreeningKinds.ScreenA or ScreeningKinds.ScreenB).MinBy(x => (x.JobId, x.Id))!;
        var checks = 0;
        ScreeningService Throwing() => new(_db.ConnectionString, new FakeScreeningModel(), Options(), _clock, (_, _) => Task.CompletedTask)
        {
            OnCheck = _ =>
            {
                if (checks++ == 0) throw new System.Text.RegularExpressions.RegexMatchTimeoutException("posting", "tag", TimeSpan.FromMilliseconds(100));
            },
        };

        var service = Throwing();
        var n = await service.RecheckAsync(Shadow, Ct);

        Assert.Equal((3, 1), (n, service.RecheckFailed));
        var rows = (await RowsAsync()).Where(x => x.Kind is ScreeningKinds.ScreenA or ScreeningKinds.ScreenB).ToList();
        Assert.Null(rows.Single(x => x.Id == first.Id).ChecksJson);
        Assert.All(rows.Where(x => x.Id != first.Id), x => Assert.NotNull(x.ChecksJson));

        // A run (what screen recheck and screen apply run first) goes on past the row too, and reports it.
        checks = 0;
        _clock.Now = _clock.Now.AddMinutes(1);
        var r = await Throwing().RunAsync(Shadow, RunId, new ScreeningLimits(1m, null, ScreeningPasses.Facts), Ct);

        Assert.Equal((0, 1, 0), (r.Rechecked, r.RecheckFailed, r.FactCalls));
        Assert.Null((await RowsAsync()).Single(x => x.Id == first.Id).ChecksJson);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Max_jobs_caps_role_candidates_newest_first()
    {
        var ids = await AddJobsAsync(3);   // ids[0] is the newest posting
        var model = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Ok(SoftwareRole));

        var r = await ScreenAsync(model, maxJobs: 2);

        Assert.Equal(2, r.RoleCalls);
        Assert.Equal(ids.Take(2), (await RowsAsync()).Select(x => x.JobId).Order());
    }

    private async Task SeedOkAsync(long job, string kind, string json)
    {
        await using var db = _db.NewContext();
        db.Screenings.Add(new ScreeningRow
        {
            JobId = job, Kind = kind, Rule = kind == ScreeningKinds.Verify ? "role" : null, DescriptionHash = Hash,
            Model = ScreeningKey.DefaultModel,
            PromptVersion = kind == ScreeningKinds.Verify ? ScreeningKey.RoleVerifyPromptVersion : ScreeningKey.RolePromptVersion,
            State = ScreeningStates.Ok, CountsAsAttempt = true, StopReason = "end_turn", ResultJson = json, QuoteVerified = true,
            Attempt = 1, CreatedAt = Now,
        });
        await db.SaveChangesAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Max_limits_second_checks()
    {
        var ids = await AddJobsAsync(4);   // ids[0] is the newest posting
        await SeedOkAsync(ids[0], ScreeningKinds.Role, SoftwareRole);
        foreach (var id in ids.Skip(1)) await SeedOkAsync(id, ScreeningKinds.Role, SalesRole);
        var model = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Ok(VerifierNo));

        var r = await ScreenAsync(model, maxJobs: 1);

        Assert.Equal((0, 1), (r.RoleCalls, r.VerifyCalls));
        var verify = Assert.Single(await RowsAsync(), x => x.Kind == ScreeningKinds.Verify);
        Assert.Equal(ids[1], verify.JobId);
    }

    private const string SlowMarker = " SLOW-POSTING";

    [Fact, Trait("Category", "Integration")]
    public async Task In_flight_calls_finish_after_writer_fault()
    {
        var failing = await AddJobAsync(ageDays: 1);
        var slow = await AddJobAsync(Text + SlowMarker, ageDays: 2);
        await PrefilterAsync();
        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectionString = _db.ConnectionString;
        var model = new FakeScreeningModel(fallback: req =>
        {
            if (req.UserContent.Contains(SlowMarker, StringComparison.Ordinal))
            {
                // Still in flight when the failing job's insert faults the writer.
                Assert.True(faulted.Task.Wait(TimeSpan.FromSeconds(30)), "the writer never faulted");
                return FakeScreeningModel.Ok(SoftwareRole);
            }
            // The job is deleted under its own call, so its row fails the foreign key on insert.
            using (var conn = new SqlConnection(connectionString))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM Jobs WHERE Id = @id";
                cmd.Parameters.AddWithValue("@id", failing);
                cmd.ExecuteNonQuery();
            }
            return FakeScreeningModel.Ok(SoftwareRole);
        });

        await Assert.ThrowsAsync<SqlException>(() => ScreenAsync(model, Options(concurrency: 2), onWriterFault: () => faulted.TrySetResult()));

        Assert.Equal(2, model.Requests.Count);
        var row = Assert.Single(await RowsAsync());
        Assert.Equal((slow, ScreeningKinds.Role, ScreeningStates.Ok), (row.JobId, row.Kind, row.State));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Writer_fault_that_heals_on_retry_is_reported_and_keeps_the_rows()
    {
        var failing = await AddJobAsync(ageDays: 1);
        var slow = await AddJobAsync(Text + SlowMarker, ageDays: 2);
        await PrefilterAsync();
        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectionString = _db.ConnectionString;
        void Exec(string sql)
        {
            using var conn = new SqlConnection(connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
        var model = new FakeScreeningModel(fallback: req =>
        {
            if (req.UserContent.Contains(SlowMarker, StringComparison.Ordinal))
            {
                // Once the failing job's first insert has faulted the writer, lift the block so the second try succeeds.
                Assert.True(faulted.Task.Wait(TimeSpan.FromSeconds(30)), "the writer never faulted");
                Exec("ALTER TABLE Screenings DROP CONSTRAINT CK_Test_Block");
                return FakeScreeningModel.Ok(SoftwareRole);
            }
            Exec($"ALTER TABLE Screenings WITH NOCHECK ADD CONSTRAINT CK_Test_Block CHECK (JobId <> {failing})");
            return FakeScreeningModel.Ok(SoftwareRole);
        });

        try
        {
            var r = await ScreenAsync(model, Options(concurrency: 2), onWriterFault: () => faulted.TrySetResult());

            Assert.True(r.WriterFaulted);
            Assert.Equal((2, false), (r.RoleCalls, r.StoppedOnErrors));
            Assert.Equal([failing, slow], (await RowsAsync()).Select(x => x.JobId).Order());
        }
        finally
        {
            Exec("IF OBJECT_ID('CK_Test_Block') IS NOT NULL ALTER TABLE Screenings DROP CONSTRAINT CK_Test_Block");
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Run_without_writer_fault_reports_none()
    {
        await OneJobAsync();
        var r = await ScreenAsync(new FakeScreeningModel(fallback: _ => FakeScreeningModel.Ok(SoftwareRole)));
        Assert.False(r.WriterFaulted);
    }

    // ---- Facts pass and recheck ----

    private static readonly Profile Live = Shadow with { Rules = new RuleSwitches(new HashSet<string>(["role"], StringComparer.Ordinal)) };
    private static string AJson => FactFixtures.AJson();
    private static string BJson => FactFixtures.BJson();
    private static string BVersion => ScreeningKey.ScreenBPromptVersion(Shadow.Stack);

    private static ModelRequest RequestA() => ScreeningRequests.ScreenA(FieldsFor(Text), Options());
    private static ModelRequest RequestB() => ScreeningRequests.ScreenB(FieldsFor(Text), Shadow.Stack, Options());

    /// <summary>Answers every request by its kind: the role and fact fixtures, each fact call charged its worst case.</summary>
    private static FakeScreeningModel AnswersAll(string role = SoftwareRole) => new(fallback: req => req.Kind switch
    {
        ScreeningKinds.Role => FakeScreeningModel.Ok(role),
        ScreeningKinds.ScreenA => Costing(AJson, ModelPricing.WorstCase(FakeScreeningModel.Prices, req)),
        ScreeningKinds.ScreenB => Costing(BJson, ModelPricing.WorstCase(FakeScreeningModel.Prices, req)),
        _ => throw new InvalidOperationException($"unexpected {req.Kind} call"),
    });

    private async Task<long> SeedFactAsync(long job, string kind, string json, string? checksJson, string hash = Hash, string? fieldsHash = null)
    {
        await using var db = _db.NewContext();
        var row = new ScreeningRow
        {
            JobId = job, Kind = kind, Rule = null, DescriptionHash = hash, Model = ScreeningKey.DefaultModel,
            PromptVersion = kind == ScreeningKinds.ScreenA ? ScreeningKey.ScreenAPromptVersion : BVersion,
            State = ScreeningStates.Ok, CountsAsAttempt = true, StopReason = "end_turn", ResultJson = json, ChecksJson = checksJson,
            Attempt = 1, CreatedAt = Now, FieldsHash = fieldsHash,
        };
        db.Screenings.Add(row);
        await db.SaveChangesAsync(Ct);
        return row.Id;
    }

    private static string[] Kinds(FakeScreeningModel model) => [.. model.Requests.Select(q => q.Kind)];

    [Fact, Trait("Category", "Integration")]
    public async Task Pass_job_gets_a_and_b_and_shows_kept()
    {
        var job = await OneJobAsync();
        var model = new FakeScreeningModel()
            .Enqueue(ScreeningKinds.Role, FakeScreeningModel.Ok(SoftwareRole))
            .Enqueue(ScreeningKinds.ScreenA, FakeScreeningModel.Ok(AJson))
            .Enqueue(ScreeningKinds.ScreenB, FakeScreeningModel.Ok(BJson));

        var r = await ScreenAsync(model, passes: ScreeningPasses.All);
        await PrefilterAsync();

        Assert.Equal([ScreeningKinds.Role, ScreeningKinds.ScreenA, ScreeningKinds.ScreenB], Kinds(model));
        Assert.Equal((1, 0, 2, 0, 0, false), (r.RoleCalls, r.VerifyCalls, r.FactCalls, r.FailedCalls, r.LeftForCap, r.StoppedOnErrors));
        var requests = model.Requests.ToArray();
        Assert.Contains("Stack list: " + ScreeningKey.StackListText(Shadow.Stack), requests[2].UserContent, StringComparison.Ordinal);

        var rows = await RowsAsync();
        var a = Assert.Single(rows, x => x.Kind == ScreeningKinds.ScreenA);
        var b = Assert.Single(rows, x => x.Kind == ScreeningKinds.ScreenB);
        Assert.Equal(((string?)null, ScreeningKey.ScreenAPromptVersion, ScreeningStates.Ok, (bool?)null, 1, Hash, (string?)AJson),
            (a.Rule, a.PromptVersion, a.State, a.QuoteVerified, a.Attempt, a.DescriptionHash, a.ResultJson));
        Assert.Equal(((string?)null, BVersion, ScreeningStates.Ok, (bool?)null, 1, Hash, (string?)BJson),
            (b.Rule, b.PromptVersion, b.State, b.QuoteVerified, b.Attempt, b.DescriptionHash, b.ResultJson));
        var evidence = ScreeningRequests.Evidence(FieldsFor(Text));
        Assert.True(ScreenAAnswer.TryParse(AJson, out var parsedA));
        Assert.True(ScreenBAnswer.TryParse(BJson, out var parsedB));
        Assert.Equal(FactChecks.CheckA(parsedA!, evidence, truncated: false).ToJson(), a.ChecksJson);
        Assert.Equal(FactChecks.CheckB(parsedB!, evidence, truncated: false).ToJson(), b.ChecksJson);

        Assert.Equal(VerdictValues.StateKept, (await VerdictAsync(job)).State);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Unsure_job_gets_facts()
    {
        var job = await OneJobAsync();
        var model = AnswersAll(role: SalesRoleUnverified);

        var r = await ScreenAsync(model, passes: ScreeningPasses.All);
        await PrefilterAsync();

        Assert.Equal([ScreeningKinds.Role, ScreeningKinds.ScreenA, ScreeningKinds.ScreenB], Kinds(model));
        Assert.Equal((1, 0, 2), (r.RoleCalls, r.VerifyCalls, r.FactCalls));
        var v = await VerdictAsync(job);
        Assert.Equal(VerdictValues.StateFlagged, v.State);
        Assert.StartsWith("[\"role unsure, read it\"", v.OverrideFlagsJson, StringComparison.Ordinal);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Pending_verifier_job_gets_no_facts()
    {
        var job = await OneJobAsync();
        await SeedOkAsync(job, ScreeningKinds.Role, SalesRole);   // needs a second check, which a facts-only run does not make
        var model = AnswersAll();

        var r = await ScreenAsync(model, passes: ScreeningPasses.Facts);

        Assert.Empty(model.Requests);
        Assert.Equal((0, 0, 0), (r.RoleCalls, r.VerifyCalls, r.FactCalls));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Would_remove_job_gets_no_facts()
    {
        var job = await OneJobAsync();
        var model = new FakeScreeningModel()
            .Enqueue(ScreeningKinds.Role, FakeScreeningModel.Ok(SalesRole))
            .Enqueue(ScreeningKinds.Verify, FakeScreeningModel.Ok(VerifierNo));

        var r = await ScreenAsync(model, passes: ScreeningPasses.All);
        await PrefilterAsync();

        Assert.Equal([ScreeningKinds.Role, ScreeningKinds.Verify], Kinds(model));
        Assert.Equal(0, r.FactCalls);
        Assert.Equal("[\"would remove: not a software role: sales or presales\"]", (await VerdictAsync(job)).OverrideFlagsJson);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Removed_job_gets_no_facts()
    {
        var job = await OneJobAsync();
        var model = new FakeScreeningModel()
            .Enqueue(ScreeningKinds.Role, FakeScreeningModel.Ok(SalesRole))
            .Enqueue(ScreeningKinds.Verify, FakeScreeningModel.Ok(VerifierNo));

        var r = await ScreenAsync(model, passes: ScreeningPasses.All, profile: Live);

        Assert.Equal([ScreeningKinds.Role, ScreeningKinds.Verify], Kinds(model));
        Assert.Equal(0, r.FactCalls);
        await using var conn = new SqlConnection(_db.ConnectionString);
        await conn.OpenAsync(Ct);
        var outcomes = await AiVerdicts.DecideAsync(conn, null, Live, new ScreeningInputs(Options().Model, Options().MaxAttempts), Ct);
        Assert.Equal(RoleOutcomeKind.Removed, outcomes[job].Role.Kind);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Facts_only_pass_skips_role_calls()
    {
        var ids = await AddJobsAsync(2);
        await SeedOkAsync(ids[1], ScreeningKinds.Role, SoftwareRole);   // ids[0] has no role answer yet
        var model = AnswersAll();

        var r = await ScreenAsync(model, passes: ScreeningPasses.Facts);

        Assert.Equal([ScreeningKinds.ScreenA, ScreeningKinds.ScreenB], Kinds(model));
        Assert.Equal((0, 0, 2), (r.RoleCalls, r.VerifyCalls, r.FactCalls));
        Assert.All((await RowsAsync()).Where(x => x.Kind != ScreeningKinds.Role), x => Assert.Equal(ids[1], x.JobId));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Invalid_b_answer_retries_then_exhausts()
    {
        var job = await OneJobAsync();
        await SeedOkAsync(job, ScreeningKinds.Role, SoftwareRole);
        var model = new FakeScreeningModel()
            .Enqueue(ScreeningKinds.ScreenA, FakeScreeningModel.Ok(AJson))
            .Enqueue(ScreeningKinds.ScreenB, FakeScreeningModel.Ok("not json"), FakeScreeningModel.Ok("{\"cloud\":7}"));

        var first = await ScreenAsync(model, passes: ScreeningPasses.Facts);
        Assert.Equal((2, 1), (first.FactCalls, first.FailedCalls));
        var second = await ScreenAsync(model, passes: ScreeningPasses.Facts);
        Assert.Equal((1, 1), (second.FactCalls, second.FailedCalls));
        var third = await ScreenAsync(model, passes: ScreeningPasses.Facts);
        Assert.Equal(0, third.FactCalls);
        await PrefilterAsync();

        Assert.Equal([ScreeningKinds.ScreenA, ScreeningKinds.ScreenB, ScreeningKinds.ScreenB], Kinds(model));
        var bRows = (await RowsAsync()).Where(x => x.Kind == ScreeningKinds.ScreenB).ToList();
        Assert.Equal([1, 2], bRows.Select(x => x.Attempt));
        Assert.All(bRows, x => Assert.Equal((ScreeningStates.Retry, (string?)"invalid answer", true, (string?)null, (bool?)null),
            (x.State, x.Reason, x.CountsAsAttempt, x.ChecksJson, x.QuoteVerified)));
        var v = await VerdictAsync(job);
        Assert.Equal(VerdictValues.StateFlagged, v.State);
        Assert.Contains("facts not read, read it", v.OverrideFlagsJson, StringComparison.Ordinal);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Capped_run_at_concurrency_1_finishes_jobs_before_starting_new_ones()
    {
        // Only one worker: with more, up to Concurrency jobs can be left half read (the next run picks them first, below).
        var ids = await AddJobsAsync(2);   // ids[0] is the newest posting
        foreach (var id in ids) await SeedOkAsync(id, ScreeningKinds.Role, SoftwareRole);
        var worstA = ModelPricing.WorstCase(FakeScreeningModel.Prices, RequestA());
        var worstB = ModelPricing.WorstCase(FakeScreeningModel.Prices, RequestB());
        var model = AnswersAll();

        var r = await ScreenAsync(model, Options(concurrency: 1), passes: ScreeningPasses.Facts, maxUsd: 2 * worstA + worstB);

        Assert.Equal((3, 1), (r.FactCalls, r.LeftForCap));
        Assert.Equal([(ids[0], ScreeningKinds.ScreenA), (ids[0], ScreeningKinds.ScreenB), (ids[1], ScreeningKinds.ScreenA)],
            (await RowsAsync()).Where(x => x.Kind != ScreeningKinds.Role).Select(x => (x.JobId, x.Kind)));

        // A newer job arrives; the half-read job is still picked first, for its B.
        var newer = await AddJobAsync(ageDays: 0);
        await PrefilterAsync();
        await SeedOkAsync(newer, ScreeningKinds.Role, SoftwareRole);
        var next = await ScreenAsync(model, passes: ScreeningPasses.Facts, maxUsd: worstB);

        Assert.Equal((1, 1), (next.FactCalls, next.LeftForCap));
        var last = (await RowsAsync()).Last();
        Assert.Equal((ids[1], ScreeningKinds.ScreenB), (last.JobId, last.Kind));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Max_caps_the_facts_pass_after_filtering()
    {
        var ids = await AddJobsAsync(3);   // ids[0] is the newest posting
        await SeedOkAsync(ids[0], ScreeningKinds.Role, SalesRole);   // needs a second check: not a facts candidate
        await SeedOkAsync(ids[1], ScreeningKinds.Role, SoftwareRole);
        await SeedOkAsync(ids[2], ScreeningKinds.Role, SoftwareRole);
        var model = AnswersAll();

        var r = await ScreenAsync(model, passes: ScreeningPasses.Facts, maxJobs: 1);

        Assert.Equal(2, r.FactCalls);
        Assert.All((await RowsAsync()).Where(x => x.Kind != ScreeningKinds.Role), x => Assert.Equal(ids[1], x.JobId));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Errors_in_role_pass_skip_facts()
    {
        var ids = await AddJobsAsync(3);
        await SeedOkAsync(ids[2], ScreeningKinds.Role, SoftwareRole);   // a facts candidate
        var model = new FakeScreeningModel(fallback: req =>
            req.Kind == ScreeningKinds.Role ? FakeScreeningModel.Failed() : throw new InvalidOperationException("no facts call expected"));

        var r = await ScreenAsync(model, Options(maxConsecutiveErrors: 2), passes: ScreeningPasses.All);

        Assert.Equal([ScreeningKinds.Role, ScreeningKinds.Role], Kinds(model));
        Assert.Equal((2, 0, true), (r.RoleCalls, r.FactCalls, r.StoppedOnErrors));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Recheck_updates_old_check_version_without_calls()
    {
        var job = await OneJobAsync();
        await SeedOkAsync(job, ScreeningKinds.Role, SoftwareRole);
        var oldChecks = new CheckedFacts(FactChecks.Version - 1, new Dictionary<string, bool>(), Truncated: false).ToJson();
        var currentChecks = new CheckedFacts(FactChecks.Version, new Dictionary<string, bool>(), Truncated: false).ToJson();
        await SeedFactAsync(job, ScreeningKinds.ScreenA, AJson, oldChecks);
        await SeedFactAsync(job, ScreeningKinds.ScreenB, BJson, currentChecks);
        await SeedFactAsync(job, ScreeningKinds.ScreenA, AJson, oldChecks, hash: OtherHash);   // an old key: left alone
        var model = new FakeScreeningModel();   // throws on any call

        var r = await ScreenAsync(model, passes: ScreeningPasses.Facts);

        Assert.Empty(model.Requests);
        Assert.Equal((1, 0), (r.Rechecked, r.FactCalls));
        var rows = (await RowsAsync()).Where(x => x.Kind != ScreeningKinds.Role).ToList();
        Assert.True(ScreenAAnswer.TryParse(AJson, out var parsedA));
        Assert.Equal(FactChecks.CheckA(parsedA!, ScreeningRequests.Evidence(FieldsFor(Text)), truncated: false).ToJson(), rows[0].ChecksJson);
        Assert.Equal(currentChecks, rows[1].ChecksJson);
        Assert.Equal(oldChecks, rows[2].ChecksJson);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Role_only_run_makes_no_recheck_or_facts_calls()
    {
        var job = await OneJobAsync();
        await SeedOkAsync(job, ScreeningKinds.Role, SoftwareRole);
        var oldChecks = new CheckedFacts(FactChecks.Version - 1, new Dictionary<string, bool>(), Truncated: false).ToJson();
        await SeedFactAsync(job, ScreeningKinds.ScreenA, AJson, oldChecks);
        var model = new FakeScreeningModel();

        var r = await ScreenAsync(model, passes: ScreeningPasses.Role);

        Assert.Empty(model.Requests);
        Assert.Equal((0, 0), (r.Rechecked, r.FactCalls));
        Assert.Equal(oldChecks, (await RowsAsync()).Single(x => x.Kind == ScreeningKinds.ScreenA).ChecksJson);
    }

    // ---- Rule second checks (RunRuleChecksAsync) ----

    private const string RuleText =
        "Requirements:\n- Must know Fortran well\n- Experience with ExampleCloud or other clouds\n- Five years of Terraform experience required\n";
    private const string LanguageAnswer =
        """{"languages":[{"language":"Fortran","required":true,"alternative_accepted":false,"main_language":"yes","quote":"Must know Fortran well"}]}""";
    private const string CloudAnswer =
        """{"clouds_required":["ExampleCloud"],"alternative_accepted":false,"strength":"core","quote":"Experience with ExampleCloud or other clouds"}""";

    private static readonly Profile RuleProfile = Shadow with
    {
        Prune = new PruneSettings(PruneRules.All,
            new LanguageLists([new StackItem("Fortran", [])], [], []),
            [new StackItem("ExampleCloud", [])], [new StackItem("ExamplePlatform", [])]),
    };

    private static RuleCandidate LanguageCandidate() =>
        new("language", "requires Fortran", RuleCandidates.FactKindB, "languages_required[0]", "must know fortran well", "Fortran", "required");
    private static RuleCandidate CloudCandidate() =>
        new("cloud", "requires ExampleCloud", RuleCandidates.FactKindB, "cloud", "experience with examplecloud or other clouds", "ExampleCloud", null);

    private ScreeningService RuleService(IScreeningModel model, Action<string>? onCheck = null) =>
        new(_db.ConnectionString, model, Options(), _clock, (_, _) => Task.CompletedTask) { OnCheck = onCheck };

    private Task<ScreeningResult> RuleChecksAsync(ScreeningService service, params RuleCheckRequest[] requests) =>
        service.RunRuleChecksAsync(RuleProfile, requests, RunId, new ScreeningLimits(1m, null), Ct);

    [Fact, Trait("Category", "Integration")]
    public async Task Verify_row_stores_checks_against_candidate()
    {
        var job = await AddJobAsync(RuleText);
        var model = new FakeScreeningModel().Enqueue(ScreeningKinds.Verify, FakeScreeningModel.Ok(LanguageAnswer));

        await RuleChecksAsync(RuleService(model), new RuleCheckRequest(job, LanguageCandidate(), 99));

        var row = Assert.Single(await RowsAsync());
        Assert.Equal((ScreeningKinds.Verify, "language", ScreeningKey.RuleVerifyPromptVersion("language"), ScreeningStates.Ok),
            (row.Kind, row.Rule, row.PromptVersion, row.State));
        Assert.Equal(true, row.QuoteVerified);
        var k = VerifyChecks.FromJson(row.ChecksJson)!;
        Assert.Equal((VerifyChecks.CurrentVersion, FactChecks.Version, 99L, "languages_required[0]", "must know fortran well", "Fortran", "required"),
            (k.Version, k.TextVersion, k.AgainstId, k.CandidateKey, k.CandidateQuote, k.Subject, k.Branch));
        Assert.Equal((false, 0, true, true, "required", false, null, false),
            (k.ChecksFailed, k.Item, k.QuoteOk, k.SameSpan, k.Section, k.PreferenceNear, k.ProductQuoteOk, k.Alternatives));
        Assert.Equal(ScreeningPrompts.RuleVerify("language"), model.Requests.Single().SystemPrompt);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Verify_check_that_throws_stores_candidate_with_checks_failed()
    {
        var job = await AddJobAsync(RuleText);
        var model = new FakeScreeningModel().Enqueue(ScreeningKinds.Verify, FakeScreeningModel.Ok(LanguageAnswer));

        await RuleChecksAsync(RuleService(model, _ => throw new InvalidOperationException("boom")),
            new RuleCheckRequest(job, LanguageCandidate(), 99));

        var row = Assert.Single(await RowsAsync());
        Assert.Equal(ScreeningStates.Ok, row.State);
        Assert.Equal(false, row.QuoteVerified);
        var k = VerifyChecks.FromJson(row.ChecksJson)!;
        Assert.Equal((true, 99L, "languages_required[0]", "must know fortran well", "Fortran", "required"),
            (k.ChecksFailed, k.AgainstId, k.CandidateKey, k.CandidateQuote, k.Subject, k.Branch));
        Assert.Equal((false, false, null, false, false), (k.QuoteOk, k.SameSpan, k.Section, k.PreferenceNear, k.Alternatives));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rule_verify_calls_count_as_rule_calls()
    {
        var job = await AddJobAsync(RuleText);
        var model = new FakeScreeningModel().Enqueue(ScreeningKinds.Verify, FakeScreeningModel.Ok(CloudAnswer));

        var r = await RuleChecksAsync(RuleService(model), new RuleCheckRequest(job, CloudCandidate(), 5));

        Assert.Equal((1, 0, 0, 0), (r.RuleCalls, r.VerifyCalls, r.RoleCalls, r.FactCalls));
        Assert.Equal(0, r.FailedCalls);
        Assert.True(r.SpentUsd > 0);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rejections_of_one_rule_do_not_stop_another()
    {
        var jobs = new List<long>();
        for (var i = 0; i < ScreeningService.PreAnswerRejectionLimit + 1; i++) jobs.Add(await AddJobAsync(RuleText + $"Extra line {i} here.\n"));
        var cloudJob = await AddJobAsync(RuleText);
        var model = new FakeScreeningModel(fallback: req => req.SystemPrompt == ScreeningPrompts.RuleVerify("language")
            ? FakeScreeningModel.Failed("bad request", FailureKind.Rejected, 400)
            : FakeScreeningModel.Ok(CloudAnswer));
        var requests = jobs.Select(j => new RuleCheckRequest(j, LanguageCandidate(), 1)).Append(new RuleCheckRequest(cloudJob, CloudCandidate(), 1)).ToArray();

        var r = await RuleChecksAsync(RuleService(model), requests);

        Assert.Equal(["verify:language"], r.RejectedKinds);
        Assert.Equal(ScreeningService.PreAnswerRejectionLimit + 1, r.RuleCalls);
        var cloudRow = Assert.Single(await RowsAsync(), x => x.Rule == "cloud");
        Assert.Equal(ScreeningStates.Ok, cloudRow.State);
        Assert.Equal(cloudJob, cloudRow.JobId);
        Assert.Equal(ScreeningService.PreAnswerRejectionLimit, model.Requests.Count(q => q.SystemPrompt == ScreeningPrompts.RuleVerify("language")));
    }

    // ---- The rules pass and the second-check recheck ----

    /// <summary>The language and clearance rules active, in shadow.</summary>
    private static readonly Profile Rules = Shadow with { Prune = RuleFixtures.Prune() };

    private static string RuleEvidence => ScreeningRequests.Evidence(FieldsFor(RuleFixtures.Text));

    /// <summary>
    /// A job of <see cref="RuleFixtures.Text"/> with a stored role answer and current fact rows: A (with the clearance when
    /// <paramref name="clearance"/>) and B with Fortran required, or an ok B that does not parse (exhausted) without
    /// <paramref name="readB"/>. The caller runs the prefilter.
    /// </summary>
    private async Task<long> RuleJobAsync(int ageDays = 2, bool clearance = false, string role = SoftwareRole, bool readB = true)
    {
        var job = await AddJobAsync(RuleFixtures.Text, ageDays);
        await SeedOkAsync(job, ScreeningKinds.Role, role);
        var a = clearance ? RuleFixtures.ClearanceAJson() : AJson;
        await SeedFactAsync(job, ScreeningKinds.ScreenA, a, RuleFixtures.ChecksA(a, RuleEvidence));
        if (readB) await SeedFactAsync(job, ScreeningKinds.ScreenB, RuleFixtures.FortranBJson(), RuleFixtures.ChecksB(RuleFixtures.FortranBJson(), RuleEvidence));
        else await SeedFactAsync(job, ScreeningKinds.ScreenB, "{}", null);
        return job;
    }

    private async Task<IReadOnlyDictionary<long, (RoleOutcome Role, FactsOutcome Facts, IReadOnlyList<RuleOutcome> Rules)>> DecideAsync(Profile profile)
    {
        await using var conn = new SqlConnection(_db.ConnectionString);
        await conn.OpenAsync(Ct);
        return await AiVerdicts.DecideAsync(conn, null, profile, new ScreeningInputs(Options().Model, Options().MaxAttempts), Ct);
    }

    /// <summary>The job's single candidate and the Id of the fact row it came from.</summary>
    private async Task<(RuleCandidate Candidate, long FactRow)> CandidateAsync(long job, string rule = PruneRules.Language)
    {
        var facts = (await DecideAsync(Rules))[job].Facts;
        var c = Assert.Single(facts.Candidates, x => x.Rule == rule);
        return (c, facts.FactRowId(c)!.Value);
    }

    /// <summary>The checks a second check that agrees with <paramref name="c"/> gets over the posting.</summary>
    private static VerifyChecks AgreeingChecks(RuleCandidate c, long factRow)
    {
        Assert.True(PruneVerifierAnswer.TryParse(c.Rule, RuleFixtures.Agrees(c.Rule), out var answer));
        return VerifyChecks.Compute(c.Rule, answer, c, factRow, RuleEvidence, RuleFixtures.Prune());
    }

    /// <summary>Stores an agreeing second check of <paramref name="c"/> with <paramref name="checks"/> (by default the current ones).</summary>
    private async Task<long> SeedRuleVerifyAsync(long job, RuleCandidate c, long factRow, VerifyChecks? checks = null)
    {
        var k = checks ?? AgreeingChecks(c, factRow);
        await using var db = _db.NewContext();
        var row = new ScreeningRow
        {
            JobId = job, Kind = ScreeningKinds.Verify, Rule = c.Rule, DescriptionHash = Hash, Model = ScreeningKey.DefaultModel,
            PromptVersion = ScreeningKey.RuleVerifyPromptVersion(c.Rule), State = ScreeningStates.Ok, CountsAsAttempt = true,
            StopReason = "end_turn", ResultJson = RuleFixtures.Agrees(c.Rule), QuoteVerified = k.QuoteOk, ChecksJson = k.ToJson(),
            Attempt = 1, CreatedAt = Now,
        };
        db.Screenings.Add(row);
        await db.SaveChangesAsync(Ct);
        return row.Id;
    }

    /// <summary>Answers the facts reads and both rules' second checks; any other call fails the test.</summary>
    private static FakeScreeningModel RuleModel() => new(fallback: r => FakeScreeningModel.Ok(r.Kind switch
    {
        ScreeningKinds.ScreenA => AJson,
        ScreeningKinds.ScreenB => RuleFixtures.FortranBJson(),
        ScreeningKinds.Verify => RuleFixtures.Agrees(RuleOf(r)),
        _ => throw new InvalidOperationException($"unexpected {r.Kind} call"),
    }));

    private static string RuleOf(ModelRequest q) => PruneRules.Checked.Single(rule => ScreeningPrompts.RuleVerify(rule) == q.SystemPrompt);

    private static string[] RulesCalled(FakeScreeningModel model) =>
        [.. model.Requests.Where(q => q.Kind == ScreeningKinds.Verify).Select(RuleOf).Order(StringComparer.Ordinal)];

    private async Task<List<ScreeningRow>> RuleRowsAsync() =>
        [.. (await RowsAsync()).Where(x => x.Kind == ScreeningKinds.Verify && x.Rule != "role")];

    private ScreeningService RulesService(IScreeningModel model, Action<int>? onRecheckRows = null) =>
        new(_db.ConnectionString, model, Options(), _clock, (_, _) => Task.CompletedTask) { OnRecheckRows = onRecheckRows };

    private Task<ScreeningResult> RulesRunAsync(IScreeningModel model, int? maxJobs = null, string? rule = null,
        ScreeningPasses passes = ScreeningPasses.Rules, decimal maxUsd = 1m, Profile? profile = null)
    {
        _clock.Now = _clock.Now.AddMinutes(1);
        return RulesService(model).RunAsync(profile ?? Rules, RunId, new ScreeningLimits(maxUsd, maxJobs, passes, rule), Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rules_pass_calls_each_pending_rule_once()
    {
        var pending = await RuleJobAsync(ageDays: 2, clearance: true);
        var decided = await RuleJobAsync(ageDays: 3);
        await PrefilterAsync();
        Assert.Equal([PruneRules.Language, PruneRules.Clearance], (await DecideAsync(Rules))[pending].Facts.Candidates.Select(c => c.Rule));
        var (c, b) = await CandidateAsync(decided);
        await SeedRuleVerifyAsync(decided, c, b);   // a counting second check: not pending
        var seeded = (await RuleRowsAsync()).Count;
        var model = RuleModel();

        var r = await RulesRunAsync(model);

        Assert.Equal((2, 0, 0, 0), (r.RuleCalls, r.RoleCalls, r.VerifyCalls, r.FactCalls));
        Assert.Equal([PruneRules.Clearance, PruneRules.Language], RulesCalled(model));
        Assert.All((await RuleRowsAsync()).Skip(seeded), row => Assert.Equal(pending, row.JobId));
        Assert.All((await DecideAsync(Rules))[pending].Rules, o => Assert.Equal(RuleOutcomeKind.WouldRemove, o.Kind));

        var again = await RulesRunAsync(model);

        Assert.Equal(0, again.RuleCalls);
        Assert.Equal(2, model.Requests.Count);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rules_pass_skips_jobs_an_enforcing_rule_already_removes()
    {
        var removed = await RuleJobAsync(ageDays: 2, clearance: true);
        var open = await RuleJobAsync(ageDays: 3, clearance: true);
        await PrefilterAsync();
        var (c, b) = await CandidateAsync(removed);
        await SeedRuleVerifyAsync(removed, c, b);   // the language rule agrees for the first job
        // The language rule enforces; the clearance rule stays in shadow.
        var enforcing = Rules with { Rules = new RuleSwitches(new HashSet<string>([PruneRules.Language], StringComparer.Ordinal)) };
        var o = await DecideAsync(enforcing);
        Assert.Contains(o[removed].Rules, r => r.Rule == PruneRules.Language && r.Kind == RuleOutcomeKind.Removed && r.Enforcing);
        Assert.Contains(o[removed].Rules, r => r.Rule == PruneRules.Clearance && r.Kind == RuleOutcomeKind.Pending);
        var model = RuleModel();

        var r = await RulesRunAsync(model, profile: enforcing);

        // Only the job not yet removed is asked about, for both its pending rules.
        Assert.Equal(2, r.RuleCalls);
        Assert.Equal([PruneRules.Clearance, PruneRules.Language], RulesCalled(model));
        Assert.All((await RuleRowsAsync()).Where(row => row.JobId == removed), row => Assert.Equal(PruneRules.Language, row.Rule));
        Assert.Equal(2, (await RuleRowsAsync()).Count(row => row.JobId == open));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rules_pass_skips_jobs_whose_role_is_not_pass_or_unsure()
    {
        var job = await RuleJobAsync(role: SalesRole);   // waits for the role's second check
        await PrefilterAsync();
        var o = (await DecideAsync(Rules))[job];
        Assert.Equal(RoleOutcomeKind.NeedsVerifier, o.Role.Kind);
        Assert.Equal(RuleOutcomeKind.Pending, Assert.Single(o.Rules).Kind);
        var model = RuleModel();

        var r = await RulesRunAsync(model);

        Assert.Equal(0, r.RuleCalls);
        Assert.Empty(model.Requests);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rules_pass_calls_A_rule_when_B_is_exhausted()
    {
        var job = await RuleJobAsync(clearance: true, readB: false);
        await PrefilterAsync();
        var facts = (await DecideAsync(Rules))[job].Facts;
        Assert.Equal(FactKindState.Exhausted, facts.B);
        Assert.Equal(PruneRules.Clearance, Assert.Single(facts.Candidates).Rule);
        var model = RuleModel();

        var r = await RulesRunAsync(model);

        Assert.Equal(1, r.RuleCalls);
        Assert.Equal([PruneRules.Clearance], RulesCalled(model));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rules_pass_runs_before_and_after_facts_in_full_run()
    {
        var read = await RuleJobAsync(ageDays: 3);
        var unread = await AddJobAsync(RuleFixtures.Text, ageDays: 2);
        await SeedOkAsync(unread, ScreeningKinds.Role, SoftwareRole);
        await PrefilterAsync();
        var model = RuleModel();

        var r = await RulesRunAsync(model, passes: ScreeningPasses.All);

        Assert.Equal([ScreeningKinds.Verify, ScreeningKinds.ScreenA, ScreeningKinds.ScreenB, ScreeningKinds.Verify], Kinds(model));
        Assert.Equal((0, 0, 2, 2), (r.RoleCalls, r.VerifyCalls, r.FactCalls, r.RuleCalls));
        Assert.Equal([read, unread], (await RuleRowsAsync()).Select(x => x.JobId));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rules_pass_is_not_starved_by_facts_backlog()
    {
        var read = await RuleJobAsync(ageDays: 9);   // the oldest posting, already read
        var backlog = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            var job = await AddJobAsync(RuleFixtures.Text + $"Extra line {i} here.\n", ageDays: 1 + i);
            await SeedOkAsync(job, ScreeningKinds.Role, SoftwareRole);
            backlog.Add(job);
        }
        await PrefilterAsync();
        var model = RuleModel();

        var r = await RulesRunAsync(model, maxJobs: 1, passes: ScreeningPasses.All);

        Assert.Equal(2, r.FactCalls);   // one job of the backlog per pass
        Assert.Equal([read, backlog[0]], (await RuleRowsAsync()).Select(x => x.JobId));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Max_limits_jobs_not_calls()
    {
        var newest = await RuleJobAsync(ageDays: 1, clearance: true);
        await RuleJobAsync(ageDays: 2, clearance: true);
        await PrefilterAsync();
        var model = RuleModel();

        var r = await RulesRunAsync(model, maxJobs: 1);

        Assert.Equal(2, r.RuleCalls);   // both pending rules of the one job
        Assert.Equal([PruneRules.Clearance, PruneRules.Language], RulesCalled(model));
        Assert.All(await RuleRowsAsync(), row => Assert.Equal(newest, row.JobId));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rules_pass_after_facts_does_not_ask_a_rule_again_in_the_same_run()
    {
        var job = await RuleJobAsync();
        await PrefilterAsync();
        var model = new FakeScreeningModel(fallback: _ => FakeScreeningModel.Failed("timed out", FailureKind.MaybeBilled));

        var r = await RulesRunAsync(model, passes: ScreeningPasses.All);

        Assert.Equal((1, 1), (r.RuleCalls, r.FailedCalls));   // the failed call is retried by the next run, not by the second rules pass
        Assert.Equal(RuleOutcomeKind.Pending, Assert.Single((await DecideAsync(Rules))[job].Rules).Kind);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rule_option_limits_to_one_rule()
    {
        var job = await RuleJobAsync(clearance: true);
        await PrefilterAsync();
        var model = RuleModel();

        var r = await RulesRunAsync(model, rule: PruneRules.Clearance);

        Assert.Equal(1, r.RuleCalls);
        Assert.Equal([PruneRules.Clearance], RulesCalled(model));
        Assert.Equal(job, Assert.Single(await RuleRowsAsync()).JobId);
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("nonsense")]
    [InlineData(PruneRules.Cloud)]   // known, but not in prune.rules
    public async Task Rule_limit_must_name_an_active_rule(string rule)
    {
        await RuleJobAsync(clearance: true);
        await PrefilterAsync();
        var model = RuleModel();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => RulesRunAsync(model, rule: rule));

        Assert.Contains(rule, ex.Message);
        Assert.Empty(model.Requests);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Cap_stops_rules_pass_cleanly()
    {
        await RuleJobAsync(clearance: true);
        await PrefilterAsync();
        var model = RuleModel();

        var r = await RulesRunAsync(model, maxUsd: 0m);

        Assert.Equal((0, 2, 0, false), (r.RuleCalls, r.LeftForCap, r.FailedCalls, r.StoppedOnFailures));
        Assert.Empty(model.Requests);
        Assert.Empty(await RuleRowsAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Recheck_recomputes_matching_verify_checks_without_calls()
    {
        var job = await RuleJobAsync();
        await PrefilterAsync();
        var (c, b) = await CandidateAsync(job);
        var current = AgreeingChecks(c, b);
        var verify = await SeedRuleVerifyAsync(job, c, b,
            current with { TextVersion = FactChecks.Version - 1, QuoteOk = false, SameSpan = false, Section = null });
        // The fact rows are of the old version too, so the candidate exists only once they are rechecked (facts first).
        await ExecAsync($"UPDATE Screenings SET ChecksJson = JSON_MODIFY(ChecksJson, '$.version', {FactChecks.Version - 1}) WHERE Kind IN ('screen_a', 'screen_b')");
        Assert.Empty((await DecideAsync(Rules))[job].Facts.Candidates);
        var model = new FakeScreeningModel();   // throws on any call

        var r = await RulesRunAsync(model);

        Assert.Empty(model.Requests);
        Assert.Equal((3, 0), (r.Rechecked, r.RuleCalls));   // A, B and the second check
        var row = (await RowsAsync()).Single(x => x.Id == verify);
        Assert.Equal(current.ToJson(), row.ChecksJson);
        Assert.Equal(true, row.QuoteVerified);
        Assert.Equal(RuleOutcomeKind.WouldRemove, Assert.Single((await DecideAsync(Rules))[job].Rules).Kind);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Recheck_leaves_verify_row_of_other_candidate_alone()
    {
        var job = await RuleJobAsync();
        await PrefilterAsync();
        var (c, b) = await CandidateAsync(job);
        var old = AgreeingChecks(c, b) with { TextVersion = FactChecks.Version - 1 };
        var otherQuote = await SeedRuleVerifyAsync(job, c, b, old with { CandidateQuote = "another quote entirely" });
        var otherRow = await SeedRuleVerifyAsync(job, c, b, old with { AgainstId = b - 1 });
        var otherBranch = await SeedRuleVerifyAsync(job, c, b, old with { Branch = RuleCandidates.PrimaryBranch });
        var before = (await RowsAsync()).Where(x => x.Kind == ScreeningKinds.Verify).ToDictionary(x => x.Id, x => x.ChecksJson);

        var n = await RulesService(new FakeScreeningModel()).RecheckAsync(Rules, Ct);

        Assert.Equal(0, n);
        foreach (var id in new[] { otherQuote, otherRow, otherBranch })
            Assert.Equal(before[id], (await RowsAsync()).Single(x => x.Id == id).ChecksJson);
        Assert.Equal(RuleOutcomeKind.Pending, Assert.Single((await DecideAsync(Rules))[job].Rules).Kind);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Recheck_fills_checks_failed_rows()
    {
        var job = await RuleJobAsync(clearance: true);
        await PrefilterAsync();
        var (c, a) = await CandidateAsync(job, PruneRules.Clearance);
        var verify = await SeedRuleVerifyAsync(job, c, a, VerifyChecks.CandidateOnly(c, a, checksFailed: true));
        Assert.Equal(RuleOutcomeKind.Unsure,
            (await DecideAsync(Rules))[job].Rules.Single(o => o.Rule == PruneRules.Clearance).Kind);

        var n = await RulesService(new FakeScreeningModel()).RecheckAsync(Rules, Ct);

        Assert.Equal(1, n);
        var row = (await RowsAsync()).Single(x => x.Id == verify);
        Assert.Equal(AgreeingChecks(c, a).ToJson(), row.ChecksJson);
        Assert.False(VerifyChecks.FromJson(row.ChecksJson)!.ChecksFailed);
        Assert.Equal(RuleOutcomeKind.WouldRemove,
            (await DecideAsync(Rules))[job].Rules.Single(o => o.Rule == PruneRules.Clearance).Kind);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Recheck_skips_current_rows_in_sql()
    {
        var job = await RuleJobAsync();
        await PrefilterAsync();
        var (c, b) = await CandidateAsync(job);
        var verify = await SeedRuleVerifyAsync(job, c, b);
        var read = new List<int>();

        var n = await RulesService(new FakeScreeningModel(), read.Add).RecheckAsync(Rules, Ct);

        Assert.Equal(0, n);
        Assert.Equal([0, 0], read);   // nothing to recheck was read: fact rows, then verify rows

        var stale = (AgreeingChecks(c, b) with { Version = VerifyChecks.CurrentVersion + 1 }).ToJson();
        await ExecAsync($"UPDATE Screenings SET ChecksJson = {stale} WHERE Id = {verify}");
        read.Clear();

        n = await RulesService(new FakeScreeningModel(), read.Add).RecheckAsync(Rules, Ct);

        Assert.Equal(1, n);
        Assert.Equal([0, 1], read);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Recheck_recomputes_verify_rows_when_the_keep_clouds_change()
    {
        var job = await RuleJobAsync();
        await PrefilterAsync();
        var (c, b) = await CandidateAsync(job);
        var verify = await SeedRuleVerifyAsync(job, c, b);
        var changed = Rules with { Prune = Rules.Prune with { CloudsKeepWhenNamed = [new StackItem("OtherCloud", [])] } };
        var read = new List<int>();

        var n = await RulesService(new FakeScreeningModel(), read.Add).RecheckAsync(changed, Ct);

        Assert.Equal(1, n);
        Assert.Equal([0, 1], read);
        Assert.Equal(changed.Prune.KeepCloudsKey, VerifyChecks.FromJson((await RowsAsync()).Single(x => x.Id == verify).ChecksJson)!.KeepKey);
    }

    // ---- The ATS fields hash and re-reads ----

    /// <summary>The seniority rule active, in shadow.</summary>
    private static readonly Profile SeniorityShadow = Shadow with { Prune = RuleFixtures.Prune(PruneRules.Seniority) };

    private static readonly Profile SeniorityOn =
        SeniorityShadow with { Rules = new RuleSwitches(new HashSet<string>([PruneRules.Seniority], StringComparer.Ordinal)) };

    private static string ManagerEvidence => ScreeningRequests.Evidence(FieldsFor(RuleFixtures.ManagerText));

    /// <summary>The hash of the ATS fields every job of these tests has (the fields do not depend on the description).</summary>
    private static string JobFieldsHash => PostingBlock.FieldsHash(FieldsFor(""));

    /// <summary>
    /// A job of <see cref="RuleFixtures.ManagerText"/> with a passing role answer, a request A that makes it a people
    /// manager (stored with <paramref name="fieldsHash"/>, null as before this phase) and a read B. Returns the job and A's row.
    /// The caller runs the prefilter.
    /// </summary>
    private async Task<(long Job, long A)> ManagerJobAsync(int ageDays = 2, string? fieldsHash = null)
    {
        var job = await AddJobAsync(RuleFixtures.ManagerText, ageDays);
        await SeedOkAsync(job, ScreeningKinds.Role, SoftwareRole);
        var a = await SeedFactAsync(job, ScreeningKinds.ScreenA, RuleFixtures.ManagerAJson(),
            RuleFixtures.ChecksA(RuleFixtures.ManagerAJson(), ManagerEvidence), fieldsHash: fieldsHash);
        await SeedFactAsync(job, ScreeningKinds.ScreenB, BJson, RuleFixtures.ChecksB(BJson, ManagerEvidence));
        return (job, a);
    }

    /// <summary>Answers a re-read of A with the manager answer and a seniority second check with agreement.</summary>
    private static FakeScreeningModel ManagerModel() => new(fallback: r => FakeScreeningModel.Ok(r.Kind switch
    {
        ScreeningKinds.ScreenA => RuleFixtures.ManagerAJson(),
        ScreeningKinds.Verify => RuleFixtures.Agrees(RuleOf(r)),
        _ => throw new InvalidOperationException($"unexpected {r.Kind} call"),
    }));

    private async Task SeedFailedAAsync(long job)
    {
        await using var db = _db.NewContext();
        db.Screenings.Add(new ScreeningRow
        {
            JobId = job, Kind = ScreeningKinds.ScreenA, DescriptionHash = Hash, Model = ScreeningKey.DefaultModel,
            PromptVersion = ScreeningKey.ScreenAPromptVersion, State = ScreeningStates.Retry, Reason = "invalid answer",
            CountsAsAttempt = true, StopReason = "end_turn", Attempt = 2, CreatedAt = Now,
        });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<RuleOutcome> SeniorityOutcomeAsync(long job, Profile? profile = null) =>
        Assert.Single((await DecideAsync(profile ?? SeniorityShadow))[job].Rules, o => o.Rule == PruneRules.Seniority);

    [Fact, Trait("Category", "Integration")]
    public async Task Every_row_kind_stores_fields_hash()
    {
        var sales = await AddJobAsync();
        await PrefilterAsync();
        await ScreenAsync(new FakeScreeningModel(fallback: r => FakeScreeningModel.Ok(r.Kind == ScreeningKinds.Role ? SalesRole : VerifierNo)));
        var software = await AddJobAsync(ageDays: 5);
        await SeedOkAsync(software, ScreeningKinds.Role, SoftwareRole);
        var (manager, _) = await ManagerJobAsync(ageDays: 6, fieldsHash: JobFieldsHash);
        await PrefilterAsync();
        var seeded = (await RowsAsync()).Select(x => x.Id).ToHashSet();
        var model = new FakeScreeningModel(fallback: r => FakeScreeningModel.Ok(r.Kind switch
        {
            ScreeningKinds.ScreenA => AJson,
            ScreeningKinds.ScreenB => BJson,
            ScreeningKinds.Verify => RuleFixtures.Agrees(RuleOf(r)),
            _ => throw new InvalidOperationException($"unexpected {r.Kind} call"),
        }));

        await RulesRunAsync(model, passes: ScreeningPasses.Facts | ScreeningPasses.Rules, profile: SeniorityShadow);

        var rows = await RowsAsync();
        Assert.Contains(rows, x => x.JobId == sales && x.Kind == ScreeningKinds.Role);
        Assert.Contains(rows, x => x.JobId == sales && x.Kind == ScreeningKinds.Verify && x.Rule == "role");
        Assert.Contains(rows, x => x.JobId == software && x.Kind == ScreeningKinds.ScreenA && !seeded.Contains(x.Id));
        Assert.Contains(rows, x => x.JobId == software && x.Kind == ScreeningKinds.ScreenB && !seeded.Contains(x.Id));
        Assert.Contains(rows, x => x.JobId == manager && x.Kind == ScreeningKinds.Verify && x.Rule == PruneRules.Seniority);
        var called = rows.Where(x => !seeded.Contains(x.Id) || x.JobId == sales).ToList();
        Assert.Equal(5, called.Count);   // role and its second check, A, B and the seniority second check
        Assert.All(called, x => Assert.Equal(JobFieldsHash, x.FieldsHash));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Recheck_never_writes_fields_hash()
    {
        var job = await OneJobAsync();
        await SeedOkAsync(job, ScreeningKinds.Role, SoftwareRole);
        var oldChecks = new CheckedFacts(FactChecks.Version - 1, new Dictionary<string, bool>(), Truncated: false).ToJson();
        var a = await SeedFactAsync(job, ScreeningKinds.ScreenA, AJson, oldChecks);

        var r = await ScreenAsync(new FakeScreeningModel(), passes: ScreeningPasses.Facts | ScreeningPasses.Rules);

        Assert.Equal(1, r.Rechecked);
        var row = (await RowsAsync()).Single(x => x.Id == a);
        Assert.NotEqual(oldChecks, row.ChecksJson);
        Assert.Null(row.FieldsHash);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Facts_pass_rereads_a_for_active_field_rule_candidate()
    {
        var (job, a) = await ManagerJobAsync();
        await PrefilterAsync();
        Assert.Equal(RuleOutcomeKind.NeedsReread, (await SeniorityOutcomeAsync(job)).Kind);
        var model = ManagerModel();

        var r = await RulesRunAsync(model, passes: ScreeningPasses.Facts, profile: SeniorityShadow);

        Assert.Equal([ScreeningKinds.ScreenA], Kinds(model));
        Assert.Equal(1, r.FactCalls);
        var reread = (await RowsAsync()).Single(x => x.Kind == ScreeningKinds.ScreenA && x.Id > a);
        Assert.Equal((JobFieldsHash, 2), (reread.FieldsHash, reread.Attempt));
        Assert.Equal(RuleOutcomeKind.Pending, (await SeniorityOutcomeAsync(job)).Kind);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Facts_pass_does_not_reread_for_inactive_rule()
    {
        await ManagerJobAsync();
        await PrefilterAsync();
        var model = new FakeScreeningModel();

        var r = await RulesRunAsync(model, passes: ScreeningPasses.Facts, profile: Shadow);

        Assert.Empty(model.Requests);
        Assert.Equal(0, r.FactCalls);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Facts_pass_does_not_reread_job_without_candidate()
    {
        var job = await AddJobAsync(RuleFixtures.ManagerText);
        await SeedOkAsync(job, ScreeningKinds.Role, SoftwareRole);
        await SeedFactAsync(job, ScreeningKinds.ScreenA, AJson, RuleFixtures.ChecksA(AJson, ManagerEvidence));   // staff level: no candidate
        await SeedFactAsync(job, ScreeningKinds.ScreenB, BJson, RuleFixtures.ChecksB(BJson, ManagerEvidence));
        await PrefilterAsync();
        Assert.Empty((await DecideAsync(SeniorityShadow))[job].Rules);
        var model = new FakeScreeningModel();

        await RulesRunAsync(model, passes: ScreeningPasses.Facts, profile: SeniorityShadow);

        Assert.Empty(model.Requests);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Facts_pass_does_not_reread_removed_job()
    {
        // The language rule (enforcing, agreeing check) already removes the job; its stale seniority candidate is not re-read.
        var job = await AddJobAsync(RuleFixtures.Text + RuleFixtures.ManagerText);
        await SeedOkAsync(job, ScreeningKinds.Role, SoftwareRole);
        var evidence = ScreeningRequests.Evidence(FieldsFor(RuleFixtures.Text + RuleFixtures.ManagerText));
        await SeedFactAsync(job, ScreeningKinds.ScreenA, RuleFixtures.ManagerAJson(), RuleFixtures.ChecksA(RuleFixtures.ManagerAJson(), evidence));
        var b = await SeedFactAsync(job, ScreeningKinds.ScreenB, RuleFixtures.FortranBJson(), RuleFixtures.ChecksB(RuleFixtures.FortranBJson(), evidence));
        await PrefilterAsync();
        var both = Shadow with
        {
            Prune = RuleFixtures.Prune(PruneRules.Language, PruneRules.Seniority),
            Rules = new RuleSwitches(new HashSet<string>([PruneRules.Language], StringComparer.Ordinal)),
        };
        var c = Assert.Single((await DecideAsync(both))[job].Facts.Candidates, x => x.Rule == PruneRules.Language);
        Assert.True(PruneVerifierAnswer.TryParse(c.Rule, RuleFixtures.LanguageAgrees, out var answer));
        await SeedRuleVerifyAsync(job, c, b, VerifyChecks.Compute(c.Rule, answer, c, b, evidence, both.Prune));
        var o = (await DecideAsync(both))[job].Rules;
        Assert.Contains(o, x => x.Rule == PruneRules.Language && x.Kind == RuleOutcomeKind.Removed);
        Assert.Contains(o, x => x.Rule == PruneRules.Seniority && x.Kind == RuleOutcomeKind.NeedsReread);
        var model = new FakeScreeningModel();

        await RulesRunAsync(model, passes: ScreeningPasses.Facts, profile: both);

        Assert.Empty(model.Requests);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Facts_pass_stops_rereading_after_failed_attempts()
    {
        var (job, _) = await ManagerJobAsync();
        await SeedFailedAAsync(job);
        await PrefilterAsync();
        Assert.Equal(RuleOutcomeKind.NeedsReread, (await SeniorityOutcomeAsync(job)).Kind);
        await SeedFailedAAsync(job);
        var o = await SeniorityOutcomeAsync(job);
        Assert.Equal((RuleOutcomeKind.Unsure, "seniority unsure, read it"), (o.Kind, o.Flag));
        var model = new FakeScreeningModel();

        await RulesRunAsync(model, passes: ScreeningPasses.Facts | ScreeningPasses.Rules, profile: SeniorityShadow);

        Assert.Empty(model.Requests);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rereads_respect_spend_cap_and_max()
    {
        await ManagerJobAsync(ageDays: 2);
        await ManagerJobAsync(ageDays: 3);
        await ManagerJobAsync(ageDays: 4);
        await PrefilterAsync();

        var capped = new FakeScreeningModel();
        var none = await RulesRunAsync(capped, passes: ScreeningPasses.Facts, profile: SeniorityShadow, maxUsd: 0m);
        Assert.Empty(capped.Requests);
        Assert.Equal(3, none.LeftForCap);

        var model = ManagerModel();
        var two = await RulesRunAsync(model, maxJobs: 2, passes: ScreeningPasses.Facts, profile: SeniorityShadow);
        Assert.Equal(2, two.FactCalls);
        Assert.Equal([ScreeningKinds.ScreenA, ScreeningKinds.ScreenA], Kinds(model));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rules_pass_never_calls_a_needs_reread_rule()
    {
        var (job, _) = await ManagerJobAsync();
        await PrefilterAsync();
        Assert.Equal(RuleOutcomeKind.NeedsReread, (await SeniorityOutcomeAsync(job, SeniorityOn)).Kind);
        var model = new FakeScreeningModel();

        var r = await RulesRunAsync(model, profile: SeniorityOn);

        Assert.Empty(model.Requests);
        Assert.Equal(0, r.RuleCalls);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Retitled_job_with_agreeing_seniority_check_goes_to_pending_not_removed()
    {
        var (job, a) = await ManagerJobAsync(fieldsHash: JobFieldsHash);
        await PrefilterAsync();
        var model = ManagerModel();
        await RulesRunAsync(model, profile: SeniorityOn);
        Assert.Equal(RuleOutcomeKind.Removed, (await SeniorityOutcomeAsync(job, SeniorityOn)).Kind);
        await PrefilterAsync(profile: SeniorityOn);
        Assert.Equal((VerdictValues.StateRemoved, PruneRules.Seniority), ((await VerdictAsync(job)).State, (await VerdictAsync(job)).RemovedBy));

        await ExecAsync($"UPDATE Jobs SET Title = 'Senior Software Engineer II' WHERE Id = {job}");
        await PrefilterAsync(profile: SeniorityOn);

        Assert.Equal(RuleOutcomeKind.NeedsReread, (await SeniorityOutcomeAsync(job, SeniorityOn)).Kind);
        var v = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StatePendingRecheck, VerdictValues.StatePendingRecheck, (string?)null),
            (v.State, v.OverrideState, v.RemovedBy));

        // A "Remote" label appearing changes the fields the same way.
        await ExecAsync($"UPDATE Jobs SET Title = 'Senior Software Engineer', LocationLabelsJson = '[\"Remote\"]' WHERE Id = {job}");
        Assert.Equal(RuleOutcomeKind.NeedsReread, (await SeniorityOutcomeAsync(job, SeniorityOn)).Kind);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Reread_with_same_fields_restores_removal_after_new_check_only()
    {
        var (job, _) = await ManagerJobAsync(fieldsHash: JobFieldsHash);
        await PrefilterAsync();
        var model = ManagerModel();
        await RulesRunAsync(model, profile: SeniorityOn);
        await ExecAsync($"UPDATE Jobs SET Title = 'Engineering Manager' WHERE Id = {job}");
        Assert.Equal(RuleOutcomeKind.NeedsReread, (await SeniorityOutcomeAsync(job, SeniorityOn)).Kind);

        // The facts pass re-reads A under the new fields; the old second check (other fields, older than the new A row) never counts.
        await RulesRunAsync(model, passes: ScreeningPasses.Facts, profile: SeniorityOn);
        Assert.Equal(RuleOutcomeKind.Pending, (await SeniorityOutcomeAsync(job, SeniorityOn)).Kind);
        var verifies = (await RuleRowsAsync()).Count;

        await RulesRunAsync(model, profile: SeniorityOn);

        Assert.Equal(verifies + 1, (await RuleRowsAsync()).Count);
        Assert.Equal(PostingBlock.FieldsHash(FieldsFor("") with { Title = "Engineering Manager" }), (await RuleRowsAsync()).Last().FieldsHash);
        Assert.Equal(RuleOutcomeKind.Removed, (await SeniorityOutcomeAsync(job, SeniorityOn)).Kind);
    }

    // ---- The location and salary second checks ----

    private const string AustinText = "Location:\nThis role is on site in Austin, Texas.\nThe base salary is $95,000 to $115,000 per year.\nWe offer snacks.\n";
    private const string AustinA_LocationQuote = "on site in Austin";
    private const string AustinA_PayQuote = "base salary is $95,000 to $115,000";

    private static string AustinAJson()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(AJson)!;
        node["location_options"] = System.Text.Json.Nodes.JsonNode.Parse(
            $$"""[{"kind":"onsite","places":["Austin, TX"],"country":"US","allowed_states":[],"excluded_states":[],"quote":"{{AustinA_LocationQuote}}"}]""");
        node["salary"] = System.Text.Json.Nodes.JsonNode.Parse(
            $$"""[{"min":95000,"max":115000,"currency":"USD","period":"year","kind":"base","places":[],"quote":"{{AustinA_PayQuote}}"}]""");
        node["ote_not_base"]!["value"] = "no";
        var json = node.ToJsonString();
        Assert.True(ScreenAAnswer.TryParse(json, out _));
        return json;
    }

    private const string LocationAgrees =
        """{"arrangements":[{"kind":"onsite","places":["Austin, TX"],"country":"US","allowed_states":[],"excluded_states":[],"quote":"on site in Austin, Texas"}]}""";
    private const string SalaryAgrees =
        """{"ranges":[{"min":95000,"max":115000,"currency":"USD","period":"year","kind":"base","places":[],"quote":"base salary is $95,000"}]}""";

    private static Profile LocSal(bool enabled = false, double? floor = null) => Shadow with
    {
        Prune = new PruneSettings([PruneRules.Location, PruneRules.Salary], new LanguageLists([], [], []), [], []),
        Rules = new RuleSwitches(new HashSet<string>(enabled ? [PruneRules.Location, PruneRules.Salary] : [], StringComparer.Ordinal)),
        Salary = floor is { } f ? Shadow.Salary with { FloorUsd = f } : Shadow.Salary,
    };

    private static FakeScreeningModel AustinModel() => new(fallback: r => FakeScreeningModel.Ok(r.Kind switch
    {
        ScreeningKinds.ScreenA => AustinAJson(),
        ScreeningKinds.ScreenB => BJson,
        ScreeningKinds.Verify when RuleOf(r) == PruneRules.Location => LocationAgrees,
        ScreeningKinds.Verify when RuleOf(r) == PruneRules.Salary => SalaryAgrees,
        _ => throw new InvalidOperationException($"unexpected {r.Kind} call"),
    }));

    /// <summary>An on-site Austin job with no structured pay and a short description (step 2 keeps it), its facts read by the fake model.</summary>
    private async Task<long> AustinJobAsync(FakeScreeningModel model)
    {
        var job = await AddJobAsync(AustinText);
        await ExecAsync($"UPDATE Jobs SET Location = 'Austin, TX', Workplace = 'Onsite' WHERE Id = {job}");
        await SeedOkAsync(job, ScreeningKinds.Role, SoftwareRole);
        await PrefilterAsync(profile: LocSal());
        await RulesRunAsync(model, passes: ScreeningPasses.Facts, profile: LocSal());
        await PrefilterAsync(profile: LocSal());
        return job;
    }

    private async Task<RuleOutcome?> OutcomeAsync(long job, string rule, Profile profile) =>
        (await DecideAsync(profile))[job].Rules.SingleOrDefault(o => o.Rule == rule);

    [Fact, Trait("Category", "Integration")]
    public async Task Location_agreeing_check_removes_only_when_enabled()
    {
        var model = AustinModel();
        var job = await AustinJobAsync(model);
        Assert.Equal(("ineligible", "open"), ((await VerdictAsync(job)).GroupLocation, (await VerdictAsync(job)).PayBasis));
        Assert.Equal(RuleOutcomeKind.Pending, (await OutcomeAsync(job, PruneRules.Location, LocSal()))!.Kind);

        await RulesRunAsync(model, profile: LocSal(), rule: PruneRules.Location);

        Assert.Equal(RuleOutcomeKind.WouldRemove, (await OutcomeAsync(job, PruneRules.Location, LocSal()))!.Kind);
        await PrefilterAsync(profile: LocSal());
        var shadow = await VerdictAsync(job);
        Assert.NotEqual(VerdictValues.StateRemoved, shadow.State);
        Assert.Contains("would remove: location not eligible", shadow.OverrideFlagsJson);

        var calls = model.Requests.Count;
        await PrefilterAsync(profile: LocSal(enabled: true));
        var on = await VerdictAsync(job);
        Assert.Equal((VerdictValues.StateRemoved, PruneRules.Location, "location not eligible"), (on.State, on.RemovedBy, on.RemovedReason));
        Assert.Equal(calls, model.Requests.Count);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Salary_profile_floor_change_rejudges_without_calls()
    {
        var model = AustinModel();
        var job = await AustinJobAsync(model);
        await RulesRunAsync(model, profile: LocSal(), rule: PruneRules.Salary);
        var calls = model.Requests.Count;
        var o = (await OutcomeAsync(job, PruneRules.Salary, LocSal()))!;
        Assert.Equal((RuleOutcomeKind.WouldRemove, "pay below floor"), (o.Kind, o.Reason));

        // A floor below the top: no candidate. A floor just above it again: the same candidate, and the stored check counts.
        Assert.Null(await OutcomeAsync(job, PruneRules.Salary, LocSal(floor: 110_000)));
        Assert.Equal(RuleOutcomeKind.WouldRemove, (await OutcomeAsync(job, PruneRules.Salary, LocSal(floor: 116_000)))!.Kind);
        await PrefilterAsync(profile: LocSal(enabled: true, floor: 116_000));
        Assert.Equal((VerdictValues.StateRemoved, PruneRules.Salary), ((await VerdictAsync(job)).State, (await VerdictAsync(job)).RemovedBy));
        await PrefilterAsync(profile: LocSal(enabled: true, floor: 110_000));
        Assert.NotEqual(VerdictValues.StateRemoved, (await VerdictAsync(job)).State);
        Assert.Equal(calls, model.Requests.Count);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Location_check_written_under_other_fields_does_not_count()
    {
        var job = await AustinJobAsync(AustinModel());
        var facts = (await DecideAsync(LocSal()))[job].Facts;
        Assert.True(facts.AFieldsCurrent);
        var c = Assert.Single(facts.Candidates, x => x.Rule == PruneRules.Location);
        var factRow = facts.FactRowId(c)!.Value;
        Assert.True(PruneVerifierAnswer.TryParse(PruneRules.Location, LocationAgrees, out var answer));
        var checks = VerifyChecks.Compute(PruneRules.Location, answer, c, factRow, ScreeningRequests.Evidence(FieldsFor(AustinText)), LocSal().Prune);
        Assert.True(checks.QuoteOk);

        async Task SeedAsync(string fieldsHash)
        {
            await using var db = _db.NewContext();
            db.Screenings.Add(new ScreeningRow
            {
                JobId = job, Kind = ScreeningKinds.Verify, Rule = PruneRules.Location, DescriptionHash = Hash, Model = ScreeningKey.DefaultModel,
                PromptVersion = ScreeningKey.RuleVerifyPromptVersion(PruneRules.Location), State = ScreeningStates.Ok, CountsAsAttempt = true,
                StopReason = "end_turn", ResultJson = LocationAgrees, QuoteVerified = true, ChecksJson = checks.ToJson(), Attempt = 1,
                CreatedAt = Now, FieldsHash = fieldsHash,
            });
            await db.SaveChangesAsync(Ct);
        }

        await SeedAsync("0000000000000000");
        Assert.Equal(RuleOutcomeKind.Pending, (await OutcomeAsync(job, PruneRules.Location, LocSal()))!.Kind);
        await SeedAsync("ffffffffffffffff");
        await SeedAsync("eeeeeeeeeeeeeeee");
        Assert.Equal(RuleOutcomeKind.Pending, (await OutcomeAsync(job, PruneRules.Location, LocSal()))!.Kind);   // no attempt used either

        var current = (await RowsAsync()).Single(x => x.Id == factRow).FieldsHash!;
        await SeedAsync(current);
        Assert.Equal(RuleOutcomeKind.WouldRemove, (await OutcomeAsync(job, PruneRules.Location, LocSal()))!.Kind);
    }

    // ---------------------------------------------------------------- the spend budget and an explicit job set

    /// <summary>A failed (retry) row of the unused audit kind that cost <paramref name="cost"/>, created at <paramref name="at"/>.</summary>
    private async Task AddCostAsync(long job, decimal cost, DateTimeOffset at)
    {
        await using var db = _db.NewContext();
        db.Screenings.Add(new ScreeningRow
        {
            JobId = job, Kind = ScreeningKinds.Audit, DescriptionHash = Hash, Model = ScreeningKey.DefaultModel, PromptVersion = "audit-v0",
            State = ScreeningStates.Retry, CountsAsAttempt = false, CostUsd = cost, CreatedAt = at,
        });
        await db.SaveChangesAsync(Ct);
    }

    private Task<ScreeningResult> ScreenOnlyAsync(IScreeningModel model, IReadOnlyCollection<long>? only, ScreeningOptions? options = null, decimal maxUsd = 1m)
    {
        _clock.Now = _clock.Now.AddMinutes(1);
        return new ScreeningService(_db.ConnectionString, model, options ?? Options(), _clock, (_, _) => Task.CompletedTask)
            .RunAsync(Shadow, RunId, new ScreeningLimits(maxUsd, null, ScreeningPasses.Role, OnlyJobs: only), Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Two_runs_on_one_service_keep_their_own_job_sets()
    {
        var jobs = await AddJobsAsync(3);
        var service = new ScreeningService(_db.ConnectionString, WorstCaseSoftwareModel(), Options(), _clock, (_, _) => Task.CompletedTask);

        var first = service.RunAsync(Shadow, RunId, new ScreeningLimits(1m, null, ScreeningPasses.Role, OnlyJobs: [jobs[0]]), Ct);
        var second = service.RunAsync(Shadow, RunId, new ScreeningLimits(1m, null, ScreeningPasses.Role, OnlyJobs: [jobs[1]]), Ct);
        await Task.WhenAll(first, second);

        var screened = (await RowsAsync()).Where(r => r.Kind == ScreeningKinds.Role).Select(r => r.JobId).Order().ToList();
        Assert.Equal([jobs[0], jobs[1]], screened);
    }

    private static decimal WorstRole => ModelPricing.WorstCase(FakeScreeningModel.Prices, ScreeningRequests.Role(FieldsFor(Text), Options()));

    private static FakeScreeningModel WorstCaseSoftwareModel() =>
        new(fallback: req => Costing(SoftwareRole, ModelPricing.WorstCase(FakeScreeningModel.Prices, req)));

    [Fact, Trait("Category", "Integration")]
    public async Task Spent_counts_failed_calls_with_cost()
    {
        var job = await OneJobAsync();
        await AddCostAsync(job, 0.25m, Now);
        await AddCostAsync(job, 0.125m, Now.AddHours(1));
        await AddCostAsync(job, 1m, Now.AddDays(-40));
        await using var conn = new SqlConnection(_db.ConnectionString);
        await conn.OpenAsync(Ct);
        Assert.Equal(0.375m, await SpendBudget.SpentAsync(conn, SpendBudget.RunDayStart(Now), Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Budget_spent_today_lowers_the_cap()
    {
        var jobs = await AddJobsAsync(5);
        const decimal daily = 0.05m;
        var seeded = decimal.Round(daily - 2 * WorstRole, 6);   // the column holds six decimals
        await AddCostAsync(jobs[0], seeded, Now.AddMinutes(-5));
        var options = Options();
        options.DailyBudgetUsd = daily;

        var r = await ScreenOnlyAsync(WorstCaseSoftwareModel(), null, options);

        Assert.Equal((2, 3), (r.RoleCalls, r.LeftForCap));
        Assert.Equal((daily - seeded, "daily budget"), (r.CapUsd, r.CapLimit));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rows_before_run_day_start_do_not_count()
    {
        var jobs = await AddJobsAsync(2);
        // Ten dollars at 09:59 is yesterday's run day: the daily budget of 5 is untouched, and the month has 20 left.
        await AddCostAsync(jobs[0], 10m, new DateTimeOffset(2026, 11, 20, 9, 59, 0, TimeSpan.Zero));

        var r = await ScreenOnlyAsync(WorstCaseSoftwareModel(), null);

        Assert.Equal((2, 0), (r.RoleCalls, r.LeftForCap));
        Assert.Equal((1m, "run cap"), (r.CapUsd, r.CapLimit));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Budget_used_up_makes_no_call()
    {
        var jobs = await AddJobsAsync(3);
        var options = Options();
        options.MonthlyBudgetUsd = 0.5m;
        await AddCostAsync(jobs[0], 0.5m, new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero));
        var model = WorstCaseSoftwareModel();

        var r = await ScreenOnlyAsync(model, null, options);

        Assert.Empty(model.Requests);
        Assert.Equal((0, 3), (r.RoleCalls, r.LeftForCap));
        Assert.Equal((0m, "monthly budget"), (r.CapUsd, r.CapLimit));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Only_jobs_screens_a_prefilter_removed_job()
    {
        var job = await OneJobAsync();
        await ExecAsync($"UPDATE Verdicts SET PrefilterRemovedBy = 'title', PrefilterReason = 'title', State = 'removed', RemovedBy = 'title', RemovedReason = 'title' WHERE JobId = {job}");
        var model = WorstCaseSoftwareModel();

        Assert.Equal(0, (await ScreenOnlyAsync(model, null)).RoleCalls);
        var r = await ScreenOnlyAsync(model, [job]);

        Assert.Equal(1, r.RoleCalls);
        Assert.Single(await RowsAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Only_jobs_skips_jobs_outside_the_set()
    {
        var jobs = await AddJobsAsync(3);

        var r = await ScreenOnlyAsync(WorstCaseSoftwareModel(), [jobs[1]]);

        Assert.Equal((1, 0), (r.RoleCalls, r.NoDescription));
        Assert.Equal(jobs[1], Assert.Single(await RowsAsync()).JobId);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Only_jobs_reuses_stored_rows_without_calls()
    {
        var job = await OneJobAsync();
        var model = WorstCaseSoftwareModel();
        Assert.Equal(1, (await ScreenOnlyAsync(model, [job])).RoleCalls);

        var r = await ScreenOnlyAsync(model, [job]);

        Assert.Equal(0, r.RoleCalls);
        Assert.Single(model.Requests);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Only_jobs_ignores_closed_jobs()
    {
        var job = await OneJobAsync();
        await ExecAsync($"UPDATE Jobs SET Status = 'closed' WHERE Id = {job}");
        var model = WorstCaseSoftwareModel();

        var r = await ScreenOnlyAsync(model, [job]);

        Assert.Equal(0, r.RoleCalls);
        Assert.Empty(model.Requests);
    }
}
