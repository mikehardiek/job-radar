using System.Net;
using JobRadar.App.Actions;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Ingest.Listings;
using JobRadar.Tests.App;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Listings;

/// <summary>Which jobs the listing check picks, what it stores and how it stays polite. Fake HTTP only.</summary>
public sealed class ListingCheckServiceTests : AppWorldBase, IClassFixture<SqlFixture>
{
    private readonly List<TimeSpan> _delays = [];

    public ListingCheckServiceTests(SqlFixture db) : base(db)
    {
    }

    private static string LeverUrl(long job) => $"https://jobs.lever.co/acme/00000000-0000-4000-8000-{job:D12}";
    private static string LeverApi(long job) => $"https://api.lever.co/v0/postings/acme/00000000-0000-4000-8000-{job:D12}";

    private ListingCheckService Service(ListingCheckerTests.FakeHttp http, WorkdayLookupOptions? options = null)
        => new(Db.ConnectionString, http, options ?? new WorkdayLookupOptions(), Clock, ListingCheckers.All(), (ts, _) =>
        {
            lock (_delays) _delays.Add(ts);
            return Task.CompletedTask;
        });

    /// <summary>An inbox job whose URL is a Lever posting (checkable).</summary>
    private async Task<long> AddLeverAsync(int score)
    {
        var job = await AddKeptAsync(score: score, hash: $"h{score}");
        await ExecAsync($"UPDATE Jobs SET AtsType = 'lever', Url = {LeverUrl(job)} WHERE Id = {job}");
        return job;
    }

    private async Task SeedCheckAsync(long job, bool listed, DateTimeOffset at)
    {
        await using var db = Db.NewContext();
        db.ListingChecks.Add(new ListingCheckRow { JobId = job, Listed = listed, CheckedAt = at, HttpStatus = listed ? 200 : 404 });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<Dictionary<long, ListingCheckRow>> ChecksAsync()
    {
        await using var db = Db.NewContext();
        return await db.ListingChecks.AsNoTracking().ToDictionaryAsync(r => r.JobId, Ct);
    }

    private static ListingCheckerTests.FakeHttp Respond(Func<string, HttpStatusCode> status)
        => new((r, _) => (status(r.RequestUri!.ToString()), "{}"));

    [Fact, Trait("Category", "Integration")]
    public async Task Checks_due_inbox_and_interested_jobs_best_first_and_skips_the_rest()
    {
        var top = await AddLeverAsync(90);
        var mid = await AddLeverAsync(70);
        var low = await AddLeverAsync(30);
        var fresh = await AddLeverAsync(80);
        await SeedCheckAsync(fresh, listed: true, Now.AddHours(-19));
        var stale = await AddLeverAsync(60);
        await SeedCheckAsync(stale, listed: true, Now.AddHours(-21));
        var hidden = await AddLeverAsync(50);
        await SeedCheckAsync(hidden, listed: false, Now.AddHours(-21));
        var interested = await AddLeverAsync(40);
        var passed = await AddLeverAsync(95);
        await new ActionService(Db.ConnectionString, Clock).MarkInterestedAsync(interested, Ct);
        await new ActionService(Db.ConnectionString, Clock).PassAsync(passed, excludeCompany: false, Ct);
        var closed = await AddLeverAsync(99);
        await SetStatusAsync(closed, JobStatus.Closed);
        var notCheckable = await AddKeptAsync(score: 85, hash: "hx"); // a Greenhouse custom-domain URL with a non-numeric id
        var http = Respond(_ => HttpStatusCode.OK);

        var result = await Service(http).RunAsync(100, Ct);

        Assert.Equal([LeverApi(top), LeverApi(mid), LeverApi(stale), LeverApi(hidden), LeverApi(interested), LeverApi(low)],
            http.Requests.Select(r => r.Url));
        Assert.Equal((6, 6, 0, 0, 1), (result.Selected, result.Listed, result.Gone, result.Unknown, result.NotCheckable));
        var rows = await ChecksAsync();
        Assert.True(rows[hidden].Listed);
        Assert.Equal(Now, rows[hidden].CheckedAt);
        Assert.Equal(Now.AddHours(-19), rows[fresh].CheckedAt);
        Assert.False(rows.ContainsKey(notCheckable));
        Assert.False(rows.ContainsKey(passed));
        Assert.False(rows.ContainsKey(closed));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_capped_run_checks_the_top_of_the_inbox()
    {
        var a = await AddLeverAsync(90);
        var b = await AddLeverAsync(80);
        await AddLeverAsync(70);
        await AddKeptAsync(score: 95, hash: "hx"); // not checkable: does not take a slot
        var http = Respond(_ => HttpStatusCode.OK);

        var result = await Service(http).RunAsync(2, Ct);

        Assert.Equal([LeverApi(a), LeverApi(b)], http.Requests.Select(r => r.Url));
        Assert.Equal((2, 2), (result.Selected, result.Listed));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Stores_listed_and_taken_down_but_nothing_for_an_error()
    {
        var listed = await AddLeverAsync(90);
        var gone = await AddLeverAsync(80);
        var error = await AddLeverAsync(70);
        var errorWithOld = await AddLeverAsync(60);
        await SeedCheckAsync(errorWithOld, listed: false, Now.AddDays(-2));
        var http = Respond(u => u == LeverApi(listed) ? HttpStatusCode.OK : u == LeverApi(gone) ? HttpStatusCode.NotFound : HttpStatusCode.BadRequest);

        var result = await Service(http).RunAsync(100, Ct);

        Assert.Equal((4, 1, 1, 2), (result.Selected, result.Listed, result.Gone, result.Unknown));
        Assert.Equal("listings check: 4 checked, 1 listed, 1 taken down, 2 unknown, 0 not checkable", result.Summary);
        var rows = await ChecksAsync();
        Assert.Equal((true, 200), (rows[listed].Listed, rows[listed].HttpStatus));
        Assert.Equal((false, 404), (rows[gone].Listed, rows[gone].HttpStatus));
        Assert.False(rows.ContainsKey(error));
        Assert.Equal(Now.AddDays(-2), rows[errorWithOld].CheckedAt);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Three_errors_in_a_row_stop_the_host_and_a_429_stops_it_at_once()
    {
        for (var i = 0; i < 5; i++) await AddLeverAsync(90 - i);
        var http = Respond(_ => HttpStatusCode.ServiceUnavailable);

        var result = await Service(http).RunAsync(100, Ct);

        Assert.Equal(3, http.Requests.Count);
        Assert.Equal((5, 3, 2), (result.Selected, result.Unknown, result.Skipped));
        Assert.Equal(["api.lever.co"], result.StoppedHosts);
        Assert.Contains("2 skipped", result.Summary);
        Assert.Contains("stopped hosts: api.lever.co", result.Summary);

        var limited = Respond(_ => HttpStatusCode.TooManyRequests);
        var again = await Service(limited).RunAsync(100, Ct);
        Assert.Single(limited.Requests);
        Assert.Equal(4, again.Skipped);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Waits_between_two_requests_to_a_host()
    {
        await AddLeverAsync(90);
        await AddLeverAsync(80);
        var http = Respond(_ => HttpStatusCode.OK);

        await Service(http, new WorkdayLookupOptions { PerHostDelayMs = 500 }).RunAsync(100, Ct);

        Assert.Equal([TimeSpan.FromMilliseconds(500)], _delays);
    }

    // ------------------------------------------------------------------ formatted postings

    private const string RipplingBody = """{"description":{"role":"<p>Role</p>","company":"<p>Co</p>"}}""";

    /// <summary>An inbox job whose URL is a Rippling posting (checkable; a 200 carries the formatted posting).</summary>
    private async Task<long> AddRipplingAsync(int score, string hash)
    {
        var job = await AddKeptAsync(score: score, hash: hash);
        await ExecAsync($"UPDATE Jobs SET AtsType = 'rippling', Url = {$"https://ats.rippling.com/acme/jobs/00000000-0000-4000-8000-{job:D12}"} WHERE Id = {job}");
        return job;
    }

    private ListingCheckService ServiceAt(ListingCheckerTests.FakeHttp http, DateTimeOffset at)
        => new(Db.ConnectionString, http, new WorkdayLookupOptions { PerHostDelayMs = 0 }, new FixedTime(at), ListingCheckers.All());

    private async Task<List<PostingFormatRow>> FormatsAsync()
    {
        await using var db = Db.NewContext();
        return await db.PostingFormats.AsNoTracking().ToListAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Listed_probe_with_html_stores_the_format_with_the_current_description_hash()
    {
        var job = await AddRipplingAsync(90, "fmt");

        await Service(new ListingCheckerTests.FakeHttp((_, _) => (HttpStatusCode.OK, RipplingBody))).RunAsync(100, Ct);

        var row = Assert.Single(await FormatsAsync());
        Assert.Equal((job, "<p>Role</p><p>Co</p>", H("fmt"), Now), (row.JobId, row.Html, row.DescriptionHash, row.FetchedAt));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_later_listed_probe_replaces_the_format()
    {
        var job = await AddRipplingAsync(90, "fmt");
        await ServiceAt(new ListingCheckerTests.FakeHttp((_, _) => (HttpStatusCode.OK, RipplingBody)), Now).RunAsync(100, Ct);
        await ExecAsync($"UPDATE JobDescriptions SET DescriptionHash = {H("fmt2")} WHERE JobId = {job}");

        await ServiceAt(new ListingCheckerTests.FakeHttp((_, _) => (HttpStatusCode.OK, """{"description":{"role":"<p>New</p>"}}""")),
            Now.AddHours(21)).RunAsync(100, Ct);

        var row = Assert.Single(await FormatsAsync());
        Assert.Equal(("<p>New</p>", H("fmt2"), Now.AddHours(21)), (row.Html, row.DescriptionHash, row.FetchedAt));
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData(HttpStatusCode.OK, """{"uuid":"x"}""")]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.InternalServerError, "")]
    public async Task Listed_without_html_taken_down_or_unknown_leave_the_format_alone(HttpStatusCode status, string body)
    {
        await AddRipplingAsync(90, "fmt");
        await ServiceAt(new ListingCheckerTests.FakeHttp((_, _) => (HttpStatusCode.OK, RipplingBody)), Now).RunAsync(100, Ct);

        await ServiceAt(new ListingCheckerTests.FakeHttp((_, _) => (status, body)), Now.AddHours(21)).RunAsync(100, Ct);

        var row = Assert.Single(await FormatsAsync());
        Assert.Equal(("<p>Role</p><p>Co</p>", Now), (row.Html, row.FetchedAt));
    }
}
