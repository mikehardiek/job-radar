using System.Net;
using System.Text;
using JobRadar.Core.Ingest;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Ingest;

/// <summary>Fake HTTP only: no test reaches a real Workday host.</summary>
public sealed class WorkdayLookupServiceTests : IClassFixture<SqlFixture>
{
    private const string A = "a.wd1.myworkdayjobs.com";
    private const string B = "b.wd5.myworkdayjobs.com";
    private const string OkJson = """{"jobPostingInfo": {"location": "Plano, TX", "additionalLocations": ["Austin, TX"], "remoteType": "Remote", "startDate": "2026-11-20"}}""";
    private static readonly DateTimeOffset Start = new(2026, 11, 24, 3, 0, 0, TimeSpan.Zero);

    private readonly SqlFixture _db;
    private readonly ManualClock _clock = new(Start);
    private readonly FakeHandler _http;
    private readonly List<TimeSpan> _delays = [];
    private readonly Dictionary<long, long> _jobIdBySeq = [];
    private int _seq;

    public WorkdayLookupServiceTests(SqlFixture db)
    {
        _db = db;
        _http = new FakeHandler(_clock);
        using var ctx = db.NewContext();
        ctx.Database.ExecuteSqlRaw("DELETE FROM WorkdayDetails; DELETE FROM VerdictChanges; DELETE FROM Verdicts; DELETE FROM JobDescriptions; DELETE FROM Jobs;");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WorkdayLookupOptions Options(Action<WorkdayLookupOptions>? edit = null)
    {
        var o = new WorkdayLookupOptions();
        edit?.Invoke(o);
        return o;
    }

    private WorkdayLookupService Service(WorkdayLookupOptions? options = null)
        => new(_db.ConnectionString, _http, options ?? Options(), _clock, (ts, _) =>
        {
            lock (_delays) _delays.Add(ts);
            _clock.Advance(ts);
            return Task.CompletedTask;
        });

    private async Task<long> SeedAsync(
        string host, string? location = "2 Locations", DateTimeOffset? posted = null, DateTimeOffset? firstSeen = null,
        string ats = "workday", string status = JobStatus.Open, string verdict = VerdictValues.StateNotScreened, string? url = null)
    {
        var n = ++_seq;
        await using var ctx = _db.NewContext();
        var job = new JobRow
        {
            AtsType = ats,
            AtsId = $"job-{n}",
            Tenant = host + "/careers",
            Url = url ?? $"https://{host}/Careers/job/City/Engineer_R{n}",
            Company = "Example Co",
            CompanyNorm = "example co",
            Title = "Senior Software Engineer",
            TitleNorm = "senior software engineer",
            Location = location,
            Workplace = Workplace.Unknown,
            PostedAt = posted,
            FirstSeen = firstSeen ?? Start.AddDays(-10),
            StapplyLastSeen = Start,
            StapplyLastSeenSnapshot = Start,
            Status = status,
            RowHash = new string('a', 64),
        };
        ctx.Jobs.Add(job);
        await ctx.SaveChangesAsync(Ct);
        ctx.Verdicts.Add(new VerdictRow
        {
            JobId = job.Id,
            State = verdict,
            RemovedBy = verdict == VerdictValues.StateRemoved ? "title" : null,
            RemovedReason = verdict == VerdictValues.StateRemoved ? "title" : null,
            UpdatedAt = Start,
        });
        await ctx.SaveChangesAsync(Ct);
        _jobIdBySeq[n] = job.Id;
        return job.Id;
    }

    private async Task<Dictionary<long, WorkdayDetailRow>> RowsAsync()
    {
        await using var ctx = _db.NewContext();
        return await ctx.WorkdayDetails.AsNoTracking().ToDictionaryAsync(r => r.JobId, Ct);
    }

    private async Task<long[]> SeedManyAsync(string host, int count, DateTimeOffset newest)
    {
        var ids = new long[count];
        for (var i = 0; i < count; i++) ids[i] = await SeedAsync(host, posted: newest.AddDays(-i));
        return ids;
    }

    // ------------------------------------------------------------------ selection

    [Fact, Trait("Category", "Integration")]
    public async Task Selects_only_open_survivor_workday_jobs_with_count_or_empty_location_and_no_detail()
    {
        var older = await SeedAsync(A, "3 Locations", posted: Start.AddDays(-5));
        var newest = await SeedAsync(A, "2 Locations", posted: Start.AddDays(-1));
        var empty = await SeedAsync(A, "", posted: Start.AddDays(-3));
        var undatedNew = await SeedAsync(A, null, posted: null, firstSeen: Start.AddDays(-1));
        var undatedOld = await SeedAsync(A, null, posted: null, firstSeen: Start.AddDays(-9));
        await SeedAsync(A, "Denver, CO", posted: Start);
        await SeedAsync(A, "2 Locations", posted: Start, status: JobStatus.Closed);
        await SeedAsync(A, "2 Locations", posted: Start, verdict: VerdictValues.StateRemoved);
        await SeedAsync(A, "2 Locations", posted: Start, ats: "greenhouse");
        var cached = await SeedAsync(A, "2 Locations", posted: Start);
        await using (var ctx = _db.NewContext())
        {
            ctx.WorkdayDetails.Add(new WorkdayDetailRow { JobId = cached, Status = "ok", HttpStatus = 200, LocationsJson = "[]", SourceLocation = "2 Locations", Attempts = 1, FetchedAt = Start.AddDays(-30) });
            await ctx.SaveChangesAsync(Ct);
        }
        _http.Respond = _ => (HttpStatusCode.OK, OkJson);

        var result = await Service().RunAsync(100, Ct);

        Assert.Equal(5, result.Selected);
        Assert.Equal(5, result.Ok);
        Assert.Equal([newest, empty, older, undatedNew, undatedOld], _http.Requests.Select(r => IdOf(r.Url)).ToArray());
        var rows = await RowsAsync();
        Assert.Equal(6, rows.Count);
        Assert.Equal(Start.AddDays(-30), rows[cached].FetchedAt);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Workday_lookup_selects_flagged_jobs()
    {
        var flagged = await SeedAsync(A, null, posted: Start.AddDays(-1), verdict: VerdictValues.StateFlagged);
        var pending = await SeedAsync(A, "2 Locations", posted: Start.AddDays(-2), verdict: VerdictValues.StatePendingRecheck);
        var aiRemoved = await SeedAsync(A, "2 Locations", posted: Start.AddDays(-3));
        await using (var ctx = _db.NewContext())
        {
            await ctx.Database.ExecuteSqlAsync(
                $"UPDATE Verdicts SET State = 'removed', RemovedBy = 'role', RemovedReason = N'not a software role: qa manual' WHERE JobId = {aiRemoved}", Ct);
        }
        _http.Respond = _ => (HttpStatusCode.OK, OkJson);

        var result = await Service().RunAsync(100, Ct);

        Assert.Equal(2, result.Selected);
        Assert.Equal([flagged, pending], _http.Requests.Select(r => IdOf(r.Url)).ToArray());
    }

    /// <summary>The job id behind a request URL (the URL ends in <c>_R{seed number}</c>).</summary>
    private long IdOf(string url) => _jobIdBySeq[long.Parse(url[(url.LastIndexOf("_R", StringComparison.Ordinal) + 2)..])];

    [Fact, Trait("Category", "Integration")]
    public async Task Unreadable_urls_get_a_terminal_row_and_do_not_starve_the_host()
    {
        var bad1 = await SeedAsync(A, posted: Start.AddDays(-1), url: $"https://{A}/Careers/details/x1");
        var bad2 = await SeedAsync(A, posted: Start.AddDays(-2), url: $"https://{A}/Careers/details/x2");
        var good = await SeedManyAsync(A, 2, Start.AddDays(-5));
        _http.Respond = _ => (HttpStatusCode.OK, OkJson);
        var options = Options(o => { o.MaxPerHost = 2; o.MaxAttempts = 3; });

        var first = await Service(options).RunAsync(100, Ct);
        Assert.Equal((2, 0, 2, 0), (first.Selected, first.Ok, first.Failed, first.Skipped));
        Assert.Empty(_http.Requests);
        var rows = await RowsAsync();
        Assert.All(new[] { bad1, bad2 }, id =>
            Assert.Equal(("failed", (int?)null, 3, "[]"), (rows[id].Status, rows[id].HttpStatus, rows[id].Attempts, rows[id].LocationsJson)));

        _clock.Advance(TimeSpan.FromDays(30));
        var second = await Service(options).RunAsync(100, Ct);
        Assert.Equal((2, 2), (second.Selected, second.Ok));
        Assert.Equal(good.OrderBy(x => x), _http.Requests.Select(r => IdOf(r.Url)).OrderBy(x => x));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Ok_row_is_reselected_when_the_stored_location_changed()
    {
        var changed = await SeedAsync(A, "3 Locations", posted: Start.AddDays(-1));
        var same = await SeedAsync(A, "2 Locations", posted: Start.AddDays(-2));
        await using (var ctx = _db.NewContext())
        {
            ctx.WorkdayDetails.AddRange(
                new WorkdayDetailRow { JobId = changed, Status = "ok", HttpStatus = 200, LocationsJson = "[\"Pune, India\"]", SourceLocation = "2 Locations", Attempts = 1, FetchedAt = Start.AddHours(-1) },
                new WorkdayDetailRow { JobId = same, Status = "ok", HttpStatus = 200, LocationsJson = "[\"Pune, India\"]", SourceLocation = "2 Locations", Attempts = 1, FetchedAt = Start.AddHours(-1) });
            await ctx.SaveChangesAsync(Ct);
        }
        _http.Respond = _ => (HttpStatusCode.OK, OkJson);

        var result = await Service().RunAsync(100, Ct);

        Assert.Equal(1, result.Selected);
        Assert.Equal(changed, IdOf(Assert.Single(_http.Requests).Url));
        var rows = await RowsAsync();
        Assert.Equal(("ok", "3 Locations", 2, Start), (rows[changed].Status, rows[changed].SourceLocation, rows[changed].Attempts, rows[changed].FetchedAt));
        Assert.Equal("2 Locations", rows[same].SourceLocation);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task At_most_MaxParallelHosts_hosts_are_in_flight()
    {
        foreach (var host in new[] { A, B, "c.wd2.myworkdayjobs.com", "d.wd3.myworkdayjobs.com" })
            await SeedManyAsync(host, 2, Start.AddDays(-1));
        var inFlight = 0;
        var max = 0;
        _http.While = async _ =>
        {
            var now = Interlocked.Increment(ref inFlight);
            lock (_http) max = Math.Max(max, now);
            await Task.Delay(50, Ct);
            Interlocked.Decrement(ref inFlight);
        };
        _http.Respond = _ => (HttpStatusCode.OK, OkJson);

        var result = await Service(Options(o => o.MaxParallelHosts = 2)).RunAsync(100, Ct);

        Assert.Equal(8, result.Ok);
        Assert.Equal(2, max);
    }

    // ------------------------------------------------------------------ statuses

    [Fact, Trait("Category", "Integration")]
    public async Task Ok_404_and_500_are_stored_as_ok_failed_failed()
    {
        var ok = await SeedAsync(A, posted: Start.AddDays(-1));
        var missing = await SeedAsync(A, posted: Start.AddDays(-2));
        var broken = await SeedAsync(A, posted: Start.AddDays(-3));
        _http.Respond = r => IdOf(r.Url) == ok ? (HttpStatusCode.OK, OkJson)
            : IdOf(r.Url) == missing ? (HttpStatusCode.NotFound, "") : (HttpStatusCode.InternalServerError, "");

        var result = await Service().RunAsync(100, Ct);
        Assert.Equal((3, 1, 0, 2, 0), (result.Selected, result.Ok, result.Gone, result.Failed, result.Skipped));

        var rows = await RowsAsync();
        Assert.Equal("ok", rows[ok].Status);
        Assert.Equal(200, rows[ok].HttpStatus);
        Assert.Equal("""["Plano, TX","Austin, TX"]""", rows[ok].LocationsJson);
        Assert.Equal("Remote", rows[ok].RemoteType);
        Assert.Equal(new DateOnly(2026, 11, 20), rows[ok].PostedOn);
        Assert.Equal("2 Locations", rows[ok].SourceLocation);
        Assert.Equal(1, rows[ok].Attempts);
        Assert.Equal(0, rows[ok].NotFoundCount);
        Assert.Equal(Start, rows[ok].FetchedAt);

        Assert.Equal(("failed", 404, 1, 1, "[]"), (rows[missing].Status, rows[missing].HttpStatus, rows[missing].NotFoundCount, rows[missing].Attempts, rows[missing].LocationsJson));
        Assert.Equal(("failed", 500, 0, 1, "[]"), (rows[broken].Status, rows[broken].HttpStatus, rows[broken].NotFoundCount, rows[broken].Attempts, rows[broken].LocationsJson));

        // Not retried before RetryAfterDays.
        _clock.Advance(TimeSpan.FromDays(6));
        Assert.Equal(0, (await Service().RunAsync(100, Ct)).Selected);

        // A second 404 after RetryAfterDays makes the job gone.
        _clock.Advance(TimeSpan.FromDays(2));
        _http.Respond = _ => (HttpStatusCode.NotFound, "");
        var second = await Service().RunAsync(100, Ct);
        Assert.Equal((2, 0, 1, 1), (second.Selected, second.Ok, second.Gone, second.Failed));
        rows = await RowsAsync();
        Assert.Equal(("gone", 404, 2, 2), (rows[missing].Status, rows[missing].HttpStatus, rows[missing].NotFoundCount, rows[missing].Attempts));
        Assert.Equal(("failed", 404, 1, 2), (rows[broken].Status, rows[broken].HttpStatus, rows[broken].NotFoundCount, rows[broken].Attempts));

        // Gone is never selected again.
        _clock.Advance(TimeSpan.FromDays(30));
        _http.Requests.Clear();
        await Service().RunAsync(100, Ct);
        Assert.DoesNotContain(_http.Requests, r => IdOf(r.Url) == missing);
        Assert.Contains(_http.Requests, r => IdOf(r.Url) == broken);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Failed_is_retried_after_RetryAfterDays_up_to_MaxAttempts()
    {
        var id = await SeedAsync(A, posted: Start.AddDays(-1));
        _http.Respond = _ => (HttpStatusCode.ServiceUnavailable, "");
        var options = Options(o => { o.MaxAttempts = 3; o.RetryAfterDays = 7; });

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            Assert.Equal(1, (await Service(options).RunAsync(100, Ct)).Selected);
            Assert.Equal(attempt, (await RowsAsync())[id].Attempts);
            Assert.Equal(0, (await Service(options).RunAsync(100, Ct)).Selected);
            _clock.Advance(TimeSpan.FromDays(7.5));
        }

        Assert.Equal(0, (await Service(options).RunAsync(100, Ct)).Selected);
        Assert.Equal(("failed", 503, 3), ((await RowsAsync())[id].Status, (await RowsAsync())[id].HttpStatus, (await RowsAsync())[id].Attempts));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Ok_without_job_posting_info_is_failed()
    {
        var id = await SeedAsync(A);
        _http.Respond = _ => (HttpStatusCode.OK, "{}");
        var result = await Service().RunAsync(100, Ct);
        Assert.Equal(1, result.Failed);
        Assert.Equal(("failed", 200, "[]"), ((await RowsAsync())[id].Status, (await RowsAsync())[id].HttpStatus, (await RowsAsync())[id].LocationsJson));
    }

    // ------------------------------------------------------------------ host stops

    [Fact, Trait("Category", "Integration")]
    public async Task Host_returning_429_stops_for_the_run()
    {
        var a = await SeedManyAsync(A, 3, Start.AddDays(-1));
        var b = await SeedManyAsync(B, 2, Start.AddDays(-1));
        _http.Respond = r => r.Host == A ? ((HttpStatusCode)429, "") : (HttpStatusCode.OK, OkJson);

        var result = await Service().RunAsync(100, Ct);

        Assert.Single(_http.Requests, r => r.Host == A);
        Assert.Equal(2, _http.Requests.Count(r => r.Host == B));
        Assert.Equal([A], result.StoppedHosts);
        Assert.Equal((5, 2, 0, 1, 2), (result.Selected, result.Ok, result.Gone, result.Failed, result.Skipped));
        var rows = await RowsAsync();
        Assert.Equal(("failed", 429, 1), (rows[a[0]].Status, rows[a[0]].HttpStatus, rows[a[0]].Attempts));
        Assert.False(rows.ContainsKey(a[1]));
        Assert.False(rows.ContainsKey(a[2]));
        Assert.All(b, id => Assert.Equal("ok", rows[id].Status));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Three_consecutive_403_stop_the_host()
    {
        var a = await SeedManyAsync(A, 5, Start.AddDays(-1));
        _http.Respond = _ => (HttpStatusCode.Forbidden, "");

        var result = await Service().RunAsync(100, Ct);

        Assert.Equal(3, _http.Requests.Count);
        Assert.Equal([A], result.StoppedHosts);
        Assert.Equal((5, 3, 2), (result.Selected, result.Failed, result.Skipped));
        var rows = await RowsAsync();
        Assert.Equal(3, rows.Count);
        Assert.All(a.Take(3), id => Assert.Equal(("failed", 403), (rows[id].Status, rows[id].HttpStatus)));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_success_resets_the_consecutive_count()
    {
        await SeedManyAsync(A, 5, Start.AddDays(-1));
        var n = 0;
        _http.Respond = _ => ++n == 3 ? (HttpStatusCode.OK, OkJson) : (HttpStatusCode.Forbidden, "");

        var result = await Service().RunAsync(100, Ct);

        Assert.Equal(5, _http.Requests.Count);
        Assert.Empty(result.StoppedHosts);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Three_consecutive_timeouts_stop_the_host()
    {
        await SeedManyAsync(A, 5, Start.AddDays(-1));
        await SeedManyAsync(B, 1, Start.AddDays(-1));
        _http.Throw = r => r.Host == A ? new TaskCanceledException("timeout", new TimeoutException()) : null;
        _http.Respond = _ => (HttpStatusCode.OK, OkJson);

        var result = await Service().RunAsync(100, Ct);

        Assert.Equal(3, _http.Requests.Count(r => r.Host == A));
        Assert.Equal([A], result.StoppedHosts);
        Assert.Equal((6, 1, 3, 2), (result.Selected, result.Ok, result.Failed, result.Skipped));
        var rows = await RowsAsync();
        Assert.Equal(3, rows.Values.Count(r => r.Status == "failed" && r.HttpStatus is null));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Network_errors_count_toward_the_stop()
    {
        await SeedManyAsync(A, 4, Start.AddDays(-1));
        _http.Throw = _ => new HttpRequestException("connection refused");

        var result = await Service().RunAsync(100, Ct);

        Assert.Equal(3, _http.Requests.Count);
        Assert.Equal([A], result.StoppedHosts);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Blocked_host_with_more_jobs_than_max_does_not_starve_others()
    {
        await SeedManyAsync(A, 10, Start.AddDays(-1));
        await SeedManyAsync(B, 3, Start.AddDays(-20));
        _http.Respond = _ => (HttpStatusCode.OK, OkJson);

        var result = await Service(Options(o => o.MaxPerHost = 2)).RunAsync(4, Ct);

        Assert.Equal(4, result.Selected);
        Assert.Equal(2, _http.Requests.Count(r => r.Host == A));
        Assert.Equal(2, _http.Requests.Count(r => r.Host == B));
    }

    // ------------------------------------------------------------------ time and spacing

    [Fact, Trait("Category", "Integration")]
    public async Task Time_budget_stops_the_lookup()
    {
        await SeedManyAsync(A, 5, Start.AddDays(-1));
        _http.Respond = _ => (HttpStatusCode.OK, OkJson);
        var options = Options(o => { o.TimeBudgetMinutes = 1; o.PerHostDelayMs = 40_000; });

        var result = await Service(options).RunAsync(100, Ct);

        Assert.True(result.TimeBudgetHit);
        Assert.Equal(2, _http.Requests.Count);
        Assert.Equal((5, 2, 3), (result.Selected, result.Ok, result.Skipped));
        Assert.Equal(2, (await RowsAsync()).Count);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Requests_to_one_host_are_spaced()
    {
        await SeedManyAsync(A, 3, Start.AddDays(-1));
        await SeedManyAsync(B, 3, Start.AddDays(-1));
        _http.Respond = _ => (HttpStatusCode.OK, OkJson);
        var options = Options(o => o.PerHostDelayMs = 750);

        var result = await Service(options).RunAsync(100, Ct);

        Assert.Equal(6, result.Ok);
        Assert.False(result.TimeBudgetHit);
        Assert.All(_delays, d => Assert.True(d >= TimeSpan.FromMilliseconds(750)));
        foreach (var host in new[] { A, B })
        {
            var times = _http.Requests.Where(r => r.Host == host).Select(r => r.At).ToList();
            Assert.Equal(3, times.Count);
            for (var i = 1; i < times.Count; i++)
                Assert.True(times[i] - times[i - 1] >= TimeSpan.FromMilliseconds(750), $"{host}: {times[i] - times[i - 1]}");
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Sends_json_accept_and_the_user_agent_to_the_api_url()
    {
        var id = await SeedAsync(A, url: $"https://{A}/en-US/Careers/job/City/Engineer_R1/apply?source=x");
        _http.Respond = _ => (HttpStatusCode.OK, OkJson);

        await Service().RunAsync(100, Ct);

        var r = Assert.Single(_http.Requests);
        Assert.Equal($"https://{A}/wday/cxs/a/Careers/job/City/Engineer_R1", r.Url);
        Assert.Equal("application/json", r.Accept);
        Assert.Equal("JobRadar/0.1", r.UserAgent);
        Assert.Equal("ok", (await RowsAsync())[id].Status);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Respects_max_jobs()
    {
        await SeedManyAsync(A, 5, Start.AddDays(-1));
        _http.Respond = _ => (HttpStatusCode.OK, OkJson);

        var result = await Service().RunAsync(3, Ct);

        Assert.Equal(3, result.Selected);
        Assert.Equal(3, _http.Requests.Count);
        Assert.Equal(3, (await RowsAsync()).Count);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Disabled_does_nothing()
    {
        await SeedManyAsync(A, 2, Start.AddDays(-1));
        var result = await Service(Options(o => o.Enabled = false)).RunAsync(100, Ct);
        Assert.Equal(0, result.Selected);
        Assert.Empty(_http.Requests);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Writes_more_than_one_batch()
    {
        await SeedManyAsync(A, 230, Start.AddDays(-1));
        _http.Respond = _ => (HttpStatusCode.OK, OkJson);

        var result = await Service(Options(o => o.PerHostDelayMs = 0)).RunAsync(1000, Ct);

        Assert.Equal(230, result.Ok);
        Assert.Equal(230, (await RowsAsync()).Count);
    }

    // ------------------------------------------------------------------ fakes

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private readonly Lock _gate = new();
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate) return _now;
        }

        public void Advance(TimeSpan by)
        {
            lock (_gate) _now += by;
        }
    }

    internal sealed record Request(string Host, string Url, DateTimeOffset At, string? Accept, string? UserAgent);

    private sealed class FakeHandler(TimeProvider clock) : HttpMessageHandler
    {
        private readonly List<Request> _requests = [];

        public Func<Request, (HttpStatusCode Status, string Body)> Respond { get; set; } = _ => (HttpStatusCode.NotFound, "");
        public Func<Request, Exception?> Throw { get; set; } = _ => null;
        public Func<Request, Task>? While { get; set; }

        public List<Request> Requests
        {
            get { lock (_requests) return _requests; }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var r = new Request(uri.Host, uri.ToString(), clock.GetUtcNow(),
                string.Join(",", request.Headers.Accept.Select(a => a.ToString())),
                string.Join(" ", request.Headers.UserAgent.Select(a => a.ToString())));
            lock (_requests) _requests.Add(r);
            if (While is { } w) await w(r);
            if (Throw(r) is { } ex) throw ex;
            var (status, body) = Respond(r);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
