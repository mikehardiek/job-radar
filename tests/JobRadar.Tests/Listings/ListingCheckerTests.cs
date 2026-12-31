using System.Net;
using System.Text;
using JobRadar.Core.Workday;
using JobRadar.Ingest;
using JobRadar.Ingest.Listings;

namespace JobRadar.Tests.Listings;

/// <summary>The per-source listing checkers over a fake HTTP handler: no test reaches a real host.</summary>
public sealed class ListingCheckerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string WdUrl = "https://acme.wd5.myworkdayjobs.com/en-US/External/job/Work-At-Home-Texas/Senior-Software-Development-Engineer_R1094746";
    private const string WdPath = "/job/Work-At-Home-Texas/Senior-Software-Development-Engineer_R1094746";

    private static ListingJob Job(string ats, string url, string atsId = "x", string? tenant = null) => new(1, ats, atsId, url, tenant);

    private static async Task<(ListingProbe Probe, FakeHttp Http)> CheckAsync(
        IListingChecker checker, ListingJob job, Func<HttpRequestMessage, string?, (HttpStatusCode, string)> respond)
    {
        var fake = new FakeHttp(respond);
        using var http = new ListingHttp(fake, new WorkdayLookupOptions());
        var target = checker.TargetOf(job) ?? throw new InvalidOperationException("not checkable");
        return (await checker.CheckAsync(target, http, Ct), fake);
    }

    // ------------------------------------------------------------------ Workday: requisition id

    [Theory]
    [InlineData("Remote-USA/Engineer_JR116177", "JR116177")]
    [InlineData("Work-At-Home-Texas/Senior-Software-Development-Engineer_R1094746", "R1094746")]
    [InlineData("Austin-TX/Senior-Engineer_R-106705", "R-106705")]
    [InlineData("Evendale-OH/Staff-Engineer_R5041493-1", "R5041493-1")]
    [InlineData("Remote/Senior_Software_Engineer_R77", "R77")]
    public void Requisition_id_is_the_last_segment_after_the_last_underscore(string path, string expected)
        => Assert.Equal(expected, new WorkdayJobRef("a.wd1.myworkdayjobs.com", "a", "Careers", path).RequisitionId);

    [Theory]
    [InlineData("Remote-USA/Engineer-JR116177")]
    [InlineData("Remote-USA/Engineer_")]
    [InlineData("Remote_USA/Engineer")]
    public void Path_without_a_requisition_id_has_none(string path)
        => Assert.Null(new WorkdayJobRef("a.wd1.myworkdayjobs.com", "a", "Careers", path).RequisitionId);

    [Fact]
    public void Workday_job_without_a_requisition_id_is_not_checkable()
    {
        Assert.Null(new WorkdayListingChecker().TargetOf(Job("workday", "https://acme.wd5.myworkdayjobs.com/External/job/Remote/Engineer")));
        Assert.Null(new WorkdayListingChecker().TargetOf(Job("workday", "https://example.com/careers/123")));
    }

    [Fact]
    public void Search_url_and_external_path()
    {
        Assert.True(WorkdayUrl.TryParse(WdUrl, out var job));
        Assert.Equal("https://acme.wd5.myworkdayjobs.com/wday/cxs/acme/External/jobs", job.SearchUrl);
        Assert.Equal(WdPath, job.ExternalPath);
    }

    // ------------------------------------------------------------------ Workday: classification

    [Fact]
    public async Task Workday_listed_when_a_posting_has_the_exact_path()
    {
        var (probe, http) = await CheckAsync(new WorkdayListingChecker(), Job("workday", WdUrl), (_, _) => (HttpStatusCode.OK,
            $$"""{"total":2,"jobPostings":[{"title":"Other","externalPath":"/job/Austin/Other_R1"},{"title":"SDE","externalPath":"{{WdPath}}"}]}"""));

        Assert.Equal(ListingState.Listed, probe.State);
        Assert.Equal(200, probe.HttpStatus);
        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://acme.wd5.myworkdayjobs.com/wday/cxs/acme/External/jobs", request.Url);
        Assert.Contains("\"searchText\":\"R1094746\"", request.Body);
        Assert.Contains("\"appliedFacets\":{}", request.Body);
        Assert.Contains("application/json", request.Accept);
        Assert.Equal("JobRadar/0.1", request.UserAgent);
    }

    [Fact]
    public async Task Workday_not_listed_when_the_search_finds_nothing()
    {
        var (probe, _) = await CheckAsync(new WorkdayListingChecker(), Job("workday", WdUrl),
            (_, _) => (HttpStatusCode.OK, """{"total":0,"jobPostings":[]}"""));
        Assert.Equal(ListingState.NotListed, probe.State);
    }

    [Fact]
    public async Task Workday_another_posting_for_the_same_search_text_is_not_a_match()
    {
        var (probe, _) = await CheckAsync(new WorkdayListingChecker(), Job("workday", WdUrl), (_, _) => (HttpStatusCode.OK,
            """{"total":1,"jobPostings":[{"title":"SDE","externalPath":"/job/Remote-Canada/Senior-Software-Development-Engineer_R1094746"}]}"""));
        Assert.Equal(ListingState.NotListed, probe.State);
    }

    private static string SearchText(string? body) => System.Text.Json.JsonDocument.Parse(body!).RootElement.GetProperty("searchText").GetString()!;

    [Fact]
    public async Task Workday_requisition_id_with_a_suffix_is_found_by_the_id_without_it()
    {
        // Workday's search does not match "JR1636-1" but does match "JR1636" (seen on real career sites).
        const string url = "https://ulse.wd5.myworkdayjobs.com/ulricareers/job/Remote/Lead-Software-Engineer-I--Data-and-Visualization-Team_JR1636-1";
        const string path = "/job/Remote/Lead-Software-Engineer-I--Data-and-Visualization-Team_JR1636-1";

        var (probe, http) = await CheckAsync(new WorkdayListingChecker(), Job("workday", url), (_, body) => SearchText(body) == "JR1636"
            ? (HttpStatusCode.OK, $$"""{"total":1,"jobPostings":[{"title":"Lead","externalPath":"{{path}}"}]}""")
            : (HttpStatusCode.OK, """{"total":0,"jobPostings":[]}"""));

        Assert.Equal(ListingState.Listed, probe.State);
        Assert.Equal(["JR1636-1", "JR1636"], http.Requests.Select(r => SearchText(r.Body)));
    }

    [Fact]
    public async Task Workday_posting_the_id_search_misses_is_found_by_its_title()
    {
        var (probe, http) = await CheckAsync(new WorkdayListingChecker(), Job("workday", WdUrl), (_, body) =>
            SearchText(body) == "Senior Software Development Engineer"
                ? (HttpStatusCode.OK, $$"""{"total":3,"jobPostings":[{"title":"A","externalPath":"/job/X/A_R1"},{"title":"SDE","externalPath":"{{WdPath}}"}]}""")
                : (HttpStatusCode.OK, """{"total":0,"jobPostings":[]}"""));

        Assert.Equal(ListingState.Listed, probe.State);
        Assert.Equal(["R1094746", "Senior Software Development Engineer"], http.Requests.Select(r => SearchText(r.Body)));
    }

    [Fact]
    public async Task Workday_taken_down_only_when_every_search_is_complete_without_it()
    {
        const string url = "https://ge.wd5.myworkdayjobs.com/ge_externalsite/job/Grand-Rapids/Senior-Cloud---Web-Software-Engineer_R5041493-1";
        var (probe, http) = await CheckAsync(new WorkdayListingChecker(), Job("workday", url),
            (_, _) => (HttpStatusCode.OK, """{"total":0,"jobPostings":[]}"""));

        Assert.Equal(ListingState.NotListed, probe.State);
        Assert.Equal(["R5041493-1", "R5041493", "Senior Cloud Web Software Engineer"], http.Requests.Select(r => SearchText(r.Body)));
    }

    private static int Offset(string? body) => System.Text.Json.JsonDocument.Parse(body!).RootElement.GetProperty("offset").GetInt32();

    private static string Page(int total, int from, int count, string? ownPathAt = null, int ownIndex = -1)
        => $$"""{"total":{{total}},"jobPostings":[{{string.Join(",", Enumerable.Range(from, count).Select(i =>
            $$"""{"title":"T","externalPath":"{{(i == ownIndex ? ownPathAt : $"/job/X/Other_R{i}")}}"}"""))}}]}""";

    [Fact]
    public async Task Workday_generic_title_reads_later_pages_and_decides_taken_down()
    {
        // A "Software Engineer" title matches 26 postings: 20 on page one, 6 on page two, none of them this job.
        var (probe, http) = await CheckAsync(new WorkdayListingChecker(), Job("workday", WdUrl), (_, body) =>
            SearchText(body) == "R1094746" ? (HttpStatusCode.OK, """{"total":0,"jobPostings":[]}""")
            : Offset(body) == 0 ? (HttpStatusCode.OK, Page(26, 0, 20)) : (HttpStatusCode.OK, Page(26, 20, 6)));

        Assert.Equal(ListingState.NotListed, probe.State);
        Assert.Equal([0, 0, 20], http.Requests.Select(r => Offset(r.Body)));
    }

    [Fact]
    public async Task Workday_job_on_a_later_page_of_the_title_search_is_listed()
    {
        var (probe, _) = await CheckAsync(new WorkdayListingChecker(), Job("workday", WdUrl), (_, body) =>
            SearchText(body) == "R1094746" ? (HttpStatusCode.OK, """{"total":0,"jobPostings":[]}""")
            : Offset(body) == 0 ? (HttpStatusCode.OK, Page(30, 0, 20)) : (HttpStatusCode.OK, Page(30, 20, 10, WdPath, 25)));

        Assert.Equal(ListingState.Listed, probe.State);
    }

    [Fact]
    public async Task Workday_title_search_with_more_results_than_returned_is_unknown()
    {
        var (probe, _) = await CheckAsync(new WorkdayListingChecker(), Job("workday", WdUrl), (_, body) =>
            SearchText(body) == "R1094746"
                ? (HttpStatusCode.OK, """{"total":0,"jobPostings":[]}""")
                : (HttpStatusCode.OK, """{"total":40,"jobPostings":[{"title":"A","externalPath":"/job/X/A_R1"}]}"""));

        Assert.Equal(ListingState.Unknown, probe.State);
    }

    [Fact]
    public async Task Workday_more_results_than_returned_without_a_match_is_unknown()
    {
        var (probe, _) = await CheckAsync(new WorkdayListingChecker(), Job("workday", WdUrl), (_, _) => (HttpStatusCode.OK,
            """{"total":45,"jobPostings":[{"title":"SDE","externalPath":"/job/Remote/Other_R1"}]}"""));
        Assert.Equal(ListingState.Unknown, probe.State);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "not json", ListingHttpKind.Other)]
    [InlineData(HttpStatusCode.OK, """{"errorCode":"x"}""", ListingHttpKind.Other)]
    [InlineData(HttpStatusCode.Forbidden, "", ListingHttpKind.Blocked)]
    [InlineData(HttpStatusCode.InternalServerError, "", ListingHttpKind.Blocked)]
    [InlineData(HttpStatusCode.TooManyRequests, "", ListingHttpKind.RateLimited)]
    [InlineData(HttpStatusCode.NotFound, "", ListingHttpKind.NotFound)]
    [InlineData(HttpStatusCode.BadRequest, "", ListingHttpKind.Other)]
    public async Task Workday_errors_are_unknown(HttpStatusCode status, string body, ListingHttpKind kind)
    {
        var (probe, _) = await CheckAsync(new WorkdayListingChecker(), Job("workday", WdUrl), (_, _) => (status, body));
        Assert.Equal((ListingState.Unknown, kind), (probe.State, probe.Kind));
    }

    [Fact]
    public async Task Network_errors_and_timeouts_are_unknown_and_blocked()
    {
        var fake = new FakeHttp((_, _) => throw new HttpRequestException("down"));
        using var http = new ListingHttp(fake, new WorkdayLookupOptions());
        var checker = new WorkdayListingChecker();
        var probe = await checker.CheckAsync(checker.TargetOf(Job("workday", WdUrl))!, http, Ct);
        Assert.Equal((ListingState.Unknown, ListingHttpKind.Blocked, (int?)null), (probe.State, probe.Kind, probe.HttpStatus));

        var slow = new FakeHttp((_, _) => throw new TaskCanceledException("timeout"));
        using var http2 = new ListingHttp(slow, new WorkdayLookupOptions());
        var timedOut = await checker.CheckAsync(checker.TargetOf(Job("workday", WdUrl))!, http2, Ct);
        Assert.Equal((ListingState.Unknown, ListingHttpKind.Blocked), (timedOut.State, timedOut.Kind));
    }

    // ------------------------------------------------------------------ Greenhouse

    [Theory]
    [InlineData("https://job-boards.greenhouse.io/zocdoc/jobs/8415009", "https://boards-api.greenhouse.io/v1/boards/zocdoc/jobs/8415009")]
    [InlineData("https://boards.greenhouse.io/zocdoc/jobs/8415009?gh_src=x", "https://boards-api.greenhouse.io/v1/boards/zocdoc/jobs/8415009")]
    [InlineData("https://boards.greenhouse.io/embed/job_app?for=zocdoc&token=8415009", "https://boards-api.greenhouse.io/v1/boards/zocdoc/jobs/8415009")]
    public void Greenhouse_target_from_the_url(string url, string api)
    {
        var target = new GreenhouseListingChecker().TargetOf(Job("greenhouse", url));
        Assert.NotNull(target);
        Assert.Equal("boards-api.greenhouse.io", target.Host);
        Assert.Equal(api, ((ApiTarget)target).Url);
    }

    [Fact]
    public void Greenhouse_custom_domain_uses_the_tenant_and_a_numeric_ats_id()
    {
        var checker = new GreenhouseListingChecker();
        var target = checker.TargetOf(Job("greenhouse", "https://careers.example.com/jobs?gh_jid=123", atsId: "123", tenant: "example"));
        Assert.Equal("https://boards-api.greenhouse.io/v1/boards/example/jobs/123", ((ApiTarget)target!).Url);
        Assert.Null(checker.TargetOf(Job("greenhouse", "https://careers.example.com/jobs?gh_jid=123", atsId: "abc", tenant: "example")));
        Assert.Null(checker.TargetOf(Job("greenhouse", "https://careers.example.com/jobs?gh_jid=123", atsId: "123", tenant: null)));
        Assert.Null(checker.TargetOf(Job("greenhouse", "https://job-boards.eu.greenhouse.io/acme/jobs/123", atsId: "123", tenant: null)));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, ListingState.Listed)]
    [InlineData(HttpStatusCode.NotFound, ListingState.NotListed)]
    [InlineData(HttpStatusCode.InternalServerError, ListingState.Unknown)]
    [InlineData(HttpStatusCode.Forbidden, ListingState.Unknown)]
    [InlineData(HttpStatusCode.TooManyRequests, ListingState.Unknown)]
    [InlineData(HttpStatusCode.Found, ListingState.Unknown)]
    public async Task Greenhouse_status_decides(HttpStatusCode status, ListingState expected)
    {
        var (probe, http) = await CheckAsync(new GreenhouseListingChecker(), Job("greenhouse", "https://job-boards.greenhouse.io/zocdoc/jobs/8415009"),
            (_, _) => (status, "{}"));
        Assert.Equal(expected, probe.State);
        Assert.Equal(HttpMethod.Get, Assert.Single(http.Requests).Method);
    }

    // ------------------------------------------------------------------ Lever

    [Theory]
    [InlineData("https://jobs.lever.co/acme/5f2b8e4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b", "api.lever.co", "https://api.lever.co/v0/postings/acme/5f2b8e4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData("https://jobs.lever.co/acme/5f2b8e4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b/apply", "api.lever.co", "https://api.lever.co/v0/postings/acme/5f2b8e4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData("https://jobs.eu.lever.co/acme/5f2b8e4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b", "api.eu.lever.co", "https://api.eu.lever.co/v0/postings/acme/5f2b8e4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    public void Lever_target_from_the_url(string url, string host, string api)
    {
        var target = new LeverListingChecker().TargetOf(Job("lever", url));
        Assert.Equal((host, api), (target!.Host, ((ApiTarget)target).Url));
    }

    [Fact]
    public void Lever_url_without_a_posting_id_is_not_checkable()
        => Assert.Null(new LeverListingChecker().TargetOf(Job("lever", "https://jobs.lever.co/acme")));

    [Theory]
    [InlineData(HttpStatusCode.OK, ListingState.Listed)]
    [InlineData(HttpStatusCode.NotFound, ListingState.NotListed)]
    [InlineData(HttpStatusCode.BadGateway, ListingState.Unknown)]
    public async Task Lever_status_decides(HttpStatusCode status, ListingState expected)
    {
        var (probe, _) = await CheckAsync(new LeverListingChecker(), Job("lever", "https://jobs.lever.co/acme/5f2b8e4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b"),
            (_, _) => (status, "{}"));
        Assert.Equal(expected, probe.State);
    }

    // ------------------------------------------------------------------ Ashby

    private const string AshbyId = "b636a61d-5725-4f4b-8336-1f489d7382c6";

    [Fact]
    public void Ashby_target_from_the_url()
    {
        var target = new AshbyListingChecker().TargetOf(Job("ashby", $"https://jobs.ashbyhq.com/watney/{AshbyId}/application"));
        Assert.Equal("api.ashbyhq.com", target!.Host);
        Assert.Null(new AshbyListingChecker().TargetOf(Job("ashby", "https://jobs.ashbyhq.com/watney")));
    }

    [Fact]
    public async Task Ashby_listed_iff_the_board_has_the_id_and_the_board_is_fetched_once()
    {
        var fake = new FakeHttp((_, _) => (HttpStatusCode.OK,
            $$"""{"apiVersion":"1","jobs":[{"id":"{{AshbyId.ToUpperInvariant()}}","title":"SDE"},{"id":"00000000-0000-0000-0000-000000000001"}]}"""));
        using var http = new ListingHttp(fake, new WorkdayLookupOptions());
        var checker = new AshbyListingChecker();

        var listed = await checker.CheckAsync(checker.TargetOf(Job("ashby", $"https://jobs.ashbyhq.com/watney/{AshbyId}"))!, http, Ct);
        var gone = await checker.CheckAsync(checker.TargetOf(Job("ashby", "https://jobs.ashbyhq.com/watney/11111111-2222-3333-4444-555555555555"))!, http, Ct);

        Assert.Equal((ListingState.Listed, false), (listed.State, listed.Cached));
        Assert.Equal((ListingState.NotListed, true), (gone.State, gone.Cached));
        Assert.Equal("https://api.ashbyhq.com/posting-api/job-board/watney", Assert.Single(fake.Requests).Url);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, """{"apiVersion":"1"}""")]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.InternalServerError, "")]
    public async Task Ashby_errors_are_unknown(HttpStatusCode status, string body)
    {
        var (probe, _) = await CheckAsync(new AshbyListingChecker(), Job("ashby", $"https://jobs.ashbyhq.com/watney/{AshbyId}"), (_, _) => (status, body));
        Assert.Equal(ListingState.Unknown, probe.State);
    }

    // ------------------------------------------------------------------ Rippling

    private const string RipplingId = "0f8e3c1a-1111-2222-3333-444455556666";
    private const string RipplingApi = $"https://api.rippling.com/platform/api/ats/v1/board/acme/jobs/{RipplingId}";
    private const string RipplingUrl = $"https://ats.rippling.com/acme/jobs/{RipplingId}";

    [Theory]
    [InlineData(RipplingUrl)]
    [InlineData(RipplingUrl + "/")]
    [InlineData(RipplingUrl + "?src=x")]
    public void Rippling_target_from_posting_url(string url)
    {
        var target = new RipplingListingChecker().TargetOf(Job("rippling", url));
        Assert.NotNull(target);
        Assert.Equal("api.rippling.com", target.Host);
        Assert.Equal(RipplingApi, ((ApiTarget)target).Url);
    }

    [Fact]
    public void Rippling_target_from_tenant_and_uuid()
    {
        var checker = new RipplingListingChecker();
        var target = checker.TargetOf(Job("rippling", "https://careers.example.com/x", atsId: RipplingId, tenant: "acme"));
        Assert.Equal(RipplingApi, ((ApiTarget)target!).Url);
        Assert.Null(checker.TargetOf(Job("rippling", "https://careers.example.com/x", atsId: RipplingId, tenant: null)));
        Assert.Null(checker.TargetOf(Job("rippling", "https://careers.example.com/x", atsId: "123", tenant: "acme")));
        Assert.Null(checker.TargetOf(Job("rippling", "https://ats.rippling.com/acme/jobs")));
    }

    [Fact]
    public async Task Rippling_200_is_listed_with_role_then_company_html()
    {
        var (probe, http) = await CheckAsync(new RipplingListingChecker(), Job("rippling", RipplingUrl),
            (_, _) => (HttpStatusCode.OK, """{"uuid":"x","description":{"company":"<p>Co</p>","role":"<p>Role</p>"}}"""));
        Assert.Equal(ListingState.Listed, probe.State);
        Assert.Equal("<p>Role</p><p>Co</p>", probe.Html);
        Assert.Equal(RipplingApi, Assert.Single(http.Requests).Url);
    }

    [Theory]
    [InlineData("""{"description":{"role":"<p>Role</p>"}}""", "<p>Role</p>")]
    [InlineData("""{"description":{"role":"<p>Role</p>","company":null}}""", "<p>Role</p>")]
    [InlineData("""{"description":{"company":"<p>Co</p>","role":"  "}}""", "<p>Co</p>")]
    [InlineData("""{"description":{"role":"","company":""}}""", null)]
    [InlineData("""{"description":"flat"}""", null)]
    [InlineData("""{"uuid":"x"}""", null)]
    public async Task Rippling_200_with_one_part_or_none(string body, string? html)
    {
        var (probe, _) = await CheckAsync(new RipplingListingChecker(), Job("rippling", RipplingUrl), (_, _) => (HttpStatusCode.OK, body));
        Assert.Equal(ListingState.Listed, probe.State);
        Assert.Equal(html, probe.Html);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "", ListingState.NotListed)]
    [InlineData(HttpStatusCode.Gone, "", ListingState.NotListed)]
    [InlineData(HttpStatusCode.InternalServerError, "", ListingState.Unknown)]
    [InlineData(HttpStatusCode.OK, "not json", ListingState.Unknown)]
    [InlineData(HttpStatusCode.OK, "[]", ListingState.Unknown)]
    public async Task Rippling_status_and_body_decide(HttpStatusCode status, string body, ListingState expected)
    {
        var (probe, _) = await CheckAsync(new RipplingListingChecker(), Job("rippling", RipplingUrl), (_, _) => (status, body));
        Assert.Equal(expected, probe.State);
        Assert.Null(probe.Html);
    }

    // ------------------------------------------------------------------ fake

    internal sealed record Sent(HttpMethod Method, string Url, string? Body, string Accept, string UserAgent);

    internal sealed class FakeHttp(Func<HttpRequestMessage, string?, (HttpStatusCode Status, string Body)> respond) : HttpMessageHandler
    {
        private readonly List<Sent> _requests = [];

        public List<Sent> Requests
        {
            get { lock (_requests) return [.. _requests]; }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (_requests)
                _requests.Add(new Sent(request.Method, request.RequestUri!.ToString(), body,
                    string.Join(",", request.Headers.Accept.Select(a => a.ToString())), request.Headers.UserAgent.ToString()));
            var (status, text) = respond(request, body);
            return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }
}
