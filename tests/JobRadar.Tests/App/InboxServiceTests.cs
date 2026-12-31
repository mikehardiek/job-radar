using System.Text.Json;
using JobRadar.App.Actions;
using JobRadar.App.Applications;
using JobRadar.App.Inbox;
using JobRadar.Core.Screening;
using JobRadar.Data.Entities;
using JobRadar.Tests.Data;

namespace JobRadar.Tests.App;

public sealed class InboxServiceTests : AppWorldBase, IClassFixture<SqlFixture>
{
    private static readonly InboxFilter All = new(false, false, false, null, []);

    public InboxServiceTests(SqlFixture db) : base(db)
    {
    }

    private InboxService Inbox => new(Db.ConnectionString, Clock);
    private ActionService Actions => new(Db.ConnectionString, Clock);

    private async Task<long[]> IdsAsync(InboxFilter? filter = null) =>
        [.. (await Inbox.ListAsync(filter ?? All, 100, null, Ct)).Items.Select(i => i.JobId)];

    [Fact, Trait("Category", "Integration")]
    public async Task Kept_flagged_and_rule_pending_jobs_listed_by_score()
    {
        var kept = await AddKeptAsync(score: 40);
        var flagged = await AddKeptAsync(score: 60, state: VerdictValues.StateFlagged, flagsJson: """["remote unclear"]""");
        var pending = await AddKeptAsync(score: 50, state: VerdictValues.StatePendingRecheck);

        var page = await Inbox.ListAsync(All, 10, null, Ct);

        Assert.Equal([flagged, pending, kept], page.Items.Select(i => i.JobId));
        Assert.Equal([60, 50, 40], page.Items.Select(i => i.Score));
        Assert.Equal(["remote unclear"], page.Items[0].Flags);
        Assert.All(page.Items, i => Assert.Null(i.Action));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Role_pending_removed_closed_and_unscored_jobs_not_listed()
    {
        var kept = await AddKeptAsync(score: 40);
        await AddRemovedAsync();
        var closed = await AddKeptAsync(score: 90);
        await SetStatusAsync(closed, JobStatus.Closed);
        var unscored = await AddJobAsync();
        await using (var db = Db.NewContext())
        {
            db.Verdicts.Add(new VerdictRow { JobId = unscored, State = VerdictValues.StatePendingRecheck, Score = null, UpdatedAt = Now });
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal([kept], await IdsAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Acted_job_and_its_true_copies_leave_the_inbox()
    {
        var a = await AddKeptAsync(score: 90, hash: "h1");
        var copy = await AddKeptAsync(score: 80, hash: "h1", location: "Austin, TX");
        var otherText = await AddKeptAsync(score: 70, hash: "h2");
        var noHash = await AddKeptAsync(score: 60, hash: null);
        var other = await AddKeptAsync(score: 50, title: "Backend Engineer", hash: "h1");

        await Actions.MarkInterestedAsync(a, Ct);

        Assert.Equal([otherText, noHash, other], await IdsAsync());
        Assert.DoesNotContain(copy, await IdsAsync());

        // A mark with no hash covers only its own job.
        await Actions.PassAsync(noHash, false, Ct);
        var twin = await AddKeptAsync(score: 55, hash: null);
        Assert.Equal([otherText, twin, other], await IdsAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Applied_key_hides_copies()
    {
        var shown = await AddKeptAsync(score: 70, hash: "h9");
        var copy = await AddKeptAsync(score: 80, hash: "h5", location: "Austin, TX");
        var distinct = await AddKeptAsync(score: 60, hash: "h6");
        await using (var db = Db.NewContext())
        {
            var posting = new PostingCopyRow
            {
                Title = "Senior Software Engineer", Company = "Example Co", CompanyNorm = JobRadar.Core.Text.Normalize.Company("Example Co"),
                TitleNorm = JobRadar.Core.Text.Normalize.Title("Senior Software Engineer"), Url = "https://example.test/j", DescriptionText = "x",
                DescriptionHash = H("h5"), CapturedAt = Now, Source = PostingCopySources.Manual,
            };
            db.PostingCopies.Add(posting);
            await db.SaveChangesAsync(Ct);
            db.Applications.Add(new ApplicationRow
            {
                Company = "Example Co", CompanyNorm = posting.CompanyNorm, Title = "Senior Software Engineer", TitleNorm = posting.TitleNorm,
                Status = ApplicationStatus.Applied, PostingCopyId = posting.Id, Source = "ui",
            });
            await db.SaveChangesAsync(Ct);
        }

        var ids = await IdsAsync();
        Assert.DoesNotContain(copy, ids);
        Assert.Contains(shown, ids);
        Assert.Contains(distinct, ids);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Excluded_company_hidden_at_once()
    {
        var a = await AddKeptAsync(score: 90, company: "Acme Widgets", title: "Staff Engineer", hash: "x1");
        var b = await AddKeptAsync(score: 80, company: "Acme Widgets", title: "Platform Engineer", hash: "x2");
        var c = await AddKeptAsync(score: 70, company: "Other Co");

        await Actions.PassAsync(a, true, Ct);

        Assert.Equal([c], await IdsAsync());
        Assert.DoesNotContain(b, await IdsAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task New_is_first_seen_after_previous_successful_run()
    {
        await AddSnapshotAsync(Now.AddDays(-5));
        await AddSnapshotAsync(Now.AddDays(-1));
        var old = await AddKeptAsync(score: 50, firstSeen: Now.AddDays(-6));
        var between = await AddKeptAsync(score: 60, firstSeen: Now.AddDays(-3));
        var fresh = await AddKeptAsync(score: 70, firstSeen: Now.AddHours(-12));

        var items = (await Inbox.ListAsync(All, 10, null, Ct)).Items;

        Assert.Equal([fresh, between, old], items.Select(i => i.JobId));
        Assert.Equal([true, true, false], items.Select(i => i.IsNew));
        Assert.Equal([fresh, between], await IdsAsync(All with { NewOnly = true }));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Stack_filter_matches_grouped_reasons()
    {
        var grouped = await AddKeptAsync(score: 12, reasonsJson: """["stack: Go (+12)"]""");
        var ungrouped = await AddKeptAsync(score: 24, reasonsJson: """["stack hits 2 (+24)"]""");
        await AddKeptAsync(score: 5, reasonsJson: """["salary published (+5)"]""");
        Assert.Equal([ungrouped, grouped], await IdsAsync(All with { StackHit = true }));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Filters_apply()
    {
        var plain = await AddKeptAsync(score: 10);
        var pay = await AddKeptAsync(score: 20, reasonsJson: """["salary published (+5)"]""");
        await AddPayAsync(pay, 120_000, 140_000);
        var stack = await AddKeptAsync(score: 30, reasonsJson: """["stack hits 2 (+24)"]""");
        var flagged = await AddKeptAsync(score: 40, state: VerdictValues.StateFlagged, flagsJson: """["remote unclear","description truncated"]""");
        var agency = await AddKeptAsync(score: 50, hash: Hash);
        await SeedAsync(agency, ScreeningKinds.ScreenA, AJson(employer: "agency_named_client"), Checks(), minutes: 1);
        // A board summary that cannot be read as a yearly pay is not "has pay"; only a resolved yearly pay is.
        var salaried = await AddKeptAsync(score: 60);
        await ExecAsync($"UPDATE Jobs SET SalarySummary = '120k to 140k' WHERE Id = {salaried}");
        await using (var db = Db.NewContext())
        {
            db.JobPay.Add(new JobPayRow { JobId = salaried, Status = "unreadable", UnreadableWhy = "no figures" });
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal([pay], await IdsAsync(All with { HasPay = true }));
        Assert.Equal([stack], await IdsAsync(All with { StackHit = true }));
        Assert.Equal([agency], await IdsAsync(All with { EmployerType = "agency_named_client" }));
        Assert.Equal([flagged], await IdsAsync(All with { Flags = ["remote unclear"] }));
        Assert.Equal([flagged], await IdsAsync(All with { Flags = ["remote unclear", "description truncated"] }));
        Assert.Empty(await IdsAsync(All with { Flags = ["remote unclear", "missing flag"] }));
        Assert.Equal(6, (await IdsAsync()).Length);
        Assert.Contains(plain, await IdsAsync());

        // The count reads every page under the same membership and filters as the list.
        Assert.Equal(6, await Inbox.CountAsync(All, Ct));
        Assert.Equal(1, await Inbox.CountAsync(All with { HasPay = true }, Ct));
        Assert.Equal(1, await Inbox.CountAsync(All with { EmployerType = "agency_named_client" }, Ct));
        Assert.Equal(1, await Inbox.CountAsync(All with { Flags = ["remote unclear", "description truncated"] }, Ct));
        Assert.Equal(0, await Inbox.CountAsync(All with { Flags = ["remote unclear", "missing flag"] }, Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Every_item_has_a_cursor_that_resumes_after_it()
    {
        var ids = new List<long>();
        for (var i = 0; i < 4; i++) ids.Add(await AddKeptAsync(score: 50 - i, hash: $"c{i}"));

        var page = await Inbox.ListAsync(All, 3, null, Ct);

        Assert.Equal(3, page.Cursors.Count);
        Assert.Equal(page.EndCursor, page.Cursors[^1]);
        for (var i = 0; i < 3; i++)
        {
            var next = await Inbox.ListAsync(All, 1, page.Cursors[i], Ct);
            Assert.Equal(ids[i + 1], Assert.Single(next.Items).JobId);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Paging_is_stable()
    {
        // Equal scores and equal dates fall back to the job id, so no row repeats or drops between pages.
        var ids = new List<long>();
        for (var i = 0; i < 5; i++) ids.Add(await AddKeptAsync(score: i < 3 ? 50 : 40, hash: $"p{i}", posted: Now.AddDays(-2)));

        var first = await Inbox.ListAsync(All, 2, null, Ct);
        Assert.True(first.HasMore);
        var second = await Inbox.ListAsync(All, 2, first.EndCursor, Ct);
        Assert.True(second.HasMore);
        var third = await Inbox.ListAsync(All, 2, second.EndCursor, Ct);
        Assert.False(third.HasMore);

        var seen = first.Items.Concat(second.Items).Concat(third.Items).Select(i => i.JobId).ToList();
        Assert.Equal(ids, seen);

        // A row added between pages does not shift the next page.
        var newcomer = await AddKeptAsync(score: 99, hash: "pn");
        var again = await Inbox.ListAsync(All, 2, first.EndCursor, Ct);
        Assert.Equal(second.Items.Select(i => i.JobId), again.Items.Select(i => i.JobId));
        Assert.DoesNotContain(newcomer, again.Items.Select(i => i.JobId));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Detail_has_sanitized_description_with_stack_terms_marked_and_score_reasons()
    {
        var job = await AddKeptAsync(
            score: 41, hash: Hash, reasonsJson: """["stack hits 2 (+24)","IaC mentioned (-6)","salary published"]""",
            text: "<p onclick=\"x()\">About the team.</p><script>alert(1)</script><p>You will build services for the platform team on Kubernetes.</p>");
        await SeedAsync(job, ScreeningKinds.Role, BackendRole);
        await SeedAsync(job, ScreeningKinds.ScreenA, AJson(employer: "direct"), Checks(), minutes: 1);
        await SeedAsync(job, ScreeningKinds.ScreenB, BJson(), Checks(), minutes: 2);

        var detail = await Inbox.DetailAsync(job, Ct);

        Assert.NotNull(detail);
        Assert.DoesNotContain("<script", detail.DescriptionHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick", detail.DescriptionHtml);
        Assert.Contains("You will build services for the platform team on <mark>Kubernetes</mark>.", detail.DescriptionHtml);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(detail.DescriptionHtml, "<mark>"));
        Assert.Equal(41, detail.Item.Score);
        Assert.Equal(["stack hits 2 (+24)", "IaC mentioned (-6)", "salary published"], detail.Reasons.Select(r => r.Text));
        Assert.Equal([24, -6, (int?)null], detail.Reasons.Select(r => r.Points));
        Assert.Contains(detail.Facts, f => f.Label == "Employer" && f.Value == "direct");
        Assert.Contains("gh_jid=", detail.Url);
        Assert.Null(await Inbox.DetailAsync(job + 1000, Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task The_role_quote_is_not_marked()
    {
        var job = await AddKeptAsync(hash: Hash, text: "<p>You will build services for the team.</p>");
        await SeedAsync(job, ScreeningKinds.Role, BackendRole);

        var detail = await Inbox.DetailAsync(job, Ct);

        Assert.NotNull(detail);
        Assert.DoesNotContain("<mark", detail.DescriptionHtml);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_job_with_many_locations_shows_only_the_one_that_fits_in_the_list_and_detail()
    {
        var job = await AddKeptAsync(hash: Hash);
        string[] labels = ["Work At Home-Texas", "Work At Home-Minnesota", "Remote - US"];
        await ExecAsync($"UPDATE Jobs SET Location = {string.Join(" | ", labels)}, LocationLabelsJson = {JsonSerializer.Serialize(labels)}, Workplace = 'Remote' WHERE Id = {job}");

        var item = Assert.Single((await Inbox.ListAsync(All, 10, null, Ct)).Items);
        var detail = await Inbox.DetailAsync(job, Ct);

        Assert.Equal("Work At Home-Minnesota", item.Location);
        Assert.NotNull(detail);
        Assert.Equal("Work At Home-Minnesota", detail.Item.Location);
        Assert.Contains(detail.Facts, f => f.Label == "Location" && f.Value == "Work At Home-Minnesota");
    }

    private const string FormattedHtml =
        "<div><body><p style=\"font-size:11pt\">Who we are</p><ul><li>Item one</li></ul><script>z()</script></body></div>";

    private Task AddFormatAsync(long job, string html, string hash) =>
        ExecAsync($"INSERT INTO PostingFormats (JobId, Html, DescriptionHash, FetchedAt) VALUES ({job}, {html}, {H(hash)}, {Now})");

    [Fact, Trait("Category", "Integration")]
    public async Task Detail_shows_the_formatted_posting_when_its_hash_matches()
    {
        var job = await AddKeptAsync(hash: Hash, text: "Flat text only. Who we are Item one");
        await AddFormatAsync(job, FormattedHtml, Hash);

        var detail = await Inbox.DetailAsync(job, Ct);

        Assert.NotNull(detail);
        Assert.Contains("<ul><li>Item one</li></ul>", detail.DescriptionHtml);
        Assert.DoesNotContain("style", detail.DescriptionHtml);
        Assert.DoesNotContain("<script", detail.DescriptionHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Flat text only", detail.DescriptionHtml);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Detail_ignores_a_format_fetched_for_an_older_description()
    {
        var job = await AddKeptAsync(hash: Hash, text: "Flat text only.");
        await AddFormatAsync(job, FormattedHtml, "older");

        var detail = await Inbox.DetailAsync(job, Ct);

        Assert.NotNull(detail);
        Assert.Contains("Flat text only.", detail.DescriptionHtml);
        Assert.DoesNotContain("Item one", detail.DescriptionHtml);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Detail_highlights_stack_terms_in_the_formatted_posting()
    {
        var job = await AddKeptAsync(hash: Hash, text: "About the team. You will build services in Go.");
        await AddFormatAsync(job, "<h3>About the team</h3><ul><li>You will build services in Go.</li></ul>", Hash);
        await SeedAsync(job, ScreeningKinds.Role, BackendRole);

        var detail = await Inbox.DetailAsync(job, Ct);

        Assert.NotNull(detail);
        Assert.Contains("<h3>", detail.DescriptionHtml);
        Assert.Contains("<li>You will build services in <mark>Go</mark>.</li>", detail.DescriptionHtml);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_description_over_300_KB_shows_as_plain_text_without_highlights()
    {
        var hostile = "<script>alert(1)</script><p>You will build services in Go here.</p>" + new string('a', (300 * 1024) + 10);
        var job = await AddKeptAsync(hash: Hash, text: hostile);
        await SeedAsync(job, ScreeningKinds.Role, BackendRole);

        var detail = await Inbox.DetailAsync(job, Ct);

        Assert.NotNull(detail);
        Assert.DoesNotContain("<script", detail.DescriptionHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<mark", detail.DescriptionHtml);
        Assert.Contains("&lt;script&gt;", detail.DescriptionHtml);
    }

    private async Task AddPayAsync(long job, int min, int max, string shape = "range", string source = "board", string choice = "board",
        string currency = "USD", string period = "YEAR", decimal? statedMin = null, decimal? statedMax = null, string? extras = null,
        bool conflict = false, string kind = "base")
    {
        await using var db = Db.NewContext();
        db.JobPay.Add(new JobPayRow
        {
            JobId = job, Status = "ok", YearMin = min, YearMax = max, Currency = currency, Shape = shape, Kind = kind, Source = source,
            Choice = choice, ChoiceDetail = "Minneapolis", StatedMin = statedMin ?? min, StatedMax = statedMax ?? max, StatedPeriod = period,
            HasBonus = extras?.Contains("bonus", StringComparison.Ordinal) == true, HasEquity = extras?.Contains("equity", StringComparison.Ordinal) == true,
            ExtrasJson = extras, Conflict = conflict,
        });
        await db.SaveChangesAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_board_pay_text_that_cannot_be_read_is_still_shown()
    {
        var job = await AddKeptAsync(score: 30, hash: "m1");
        await ExecAsync($"UPDATE Jobs SET SalaryMin = 87000, SalaryMax = 163000, SalaryCurrency = 'USD', SalarySummary = 'Multiple Ranges' WHERE Id = {job}");
        await using (var db = Db.NewContext())
        {
            db.JobPay.Add(new JobPayRow { JobId = job, Status = "unreadable", UnreadableWhy = "tier marker", Source = "board" });
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal("Multiple Ranges", Assert.Single((await Inbox.ListAsync(All, 10, null, Ct)).Items).Pay);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task The_inbox_and_the_detail_show_the_resolved_pay()
    {
        var hourly = await AddKeptAsync(score: 30, hash: Hash);
        await AddPayAsync(hourly, 114_400, 135_200, source: "text", choice: "metro", period: "HOUR", statedMin: 55, statedMax: 65,
            extras: """[{"type":"annual_bonus","percent":15,"amount":null,"source":"text","quote":null},{"type":"equity","percent":null,"amount":null,"source":"ai","quote":"RSUs"}]""",
            conflict: true);
        var cad = await AddKeptAsync(score: 20, hash: "h2");
        await AddPayAsync(cad, 110_000, 140_000, currency: "CAD");
        var none = await AddKeptAsync(score: 10, hash: "h3");

        var items = (await Inbox.ListAsync(All, 10, null, Ct)).Items.ToDictionary(i => i.JobId);
        Assert.Equal("$114.4k–$135.2k + bonus 15%, equity", items[hourly].Pay);
        Assert.Equal("CAD 110k–140k", items[cad].Pay);
        Assert.Null(items[none].Pay);

        var detail = await Inbox.DetailAsync(hourly, Ct);
        Assert.NotNull(detail);
        var facts = detail.Facts.ToDictionary(f => f.Label, f => f.Value);
        Assert.Equal("$114.4k–$135.2k", facts["Pay (yearly)"]);
        Assert.Equal("$55–$65 an hour", facts["As stated"]);
        Assert.Equal("description, Minneapolis", facts["Pay basis"]);
        Assert.Equal("annual 15%", facts["Bonus"]);
        Assert.Equal("yes", facts["Equity"]);
        Assert.Equal("sources differ", facts["Pay flags"]);
        Assert.NotNull(detail.PayDetail);
        Assert.Equal(("ok", 114_400, 135_200, true), (detail.PayDetail.Status, detail.PayDetail.YearMin, detail.PayDetail.YearMax, detail.PayDetail.Conflict));
        Assert.Equal(2, detail.PayDetail.Extras.Count);

        var cadDetail = await Inbox.DetailAsync(cad, Ct);
        Assert.Contains(cadDetail!.Facts, f => f.Label == "Pay flags" && f.Value == "pay not in USD");
        Assert.Null((await Inbox.DetailAsync(none, Ct))!.PayDetail);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Facts_come_only_from_answers_of_the_current_model_and_prompt_versions()
    {
        var job = await AddKeptAsync(hash: Hash, text: "<p>You will build services.</p>");
        await SeedAsync(job, ScreeningKinds.ScreenA, AJson(employer: "agency_named_client"), Checks(), minutes: 1);
        await SeedAsync(job, ScreeningKinds.ScreenB, BJson(), Checks(), minutes: 2);

        var current = Assert.Single((await Inbox.ListAsync(All, 10, null, Ct)).Items);
        Assert.Equal(2, current.StackHits.Count);
        Assert.Equal([job], await IdsAsync(All with { EmployerType = "agency_named_client" }));

        await ExecAsync($"UPDATE Screenings SET PromptVersion = 'screen-a-v0' WHERE JobId = {job} AND Kind = 'screen_a'");
        await ExecAsync($"UPDATE Screenings SET Model = 'old-model' WHERE JobId = {job} AND Kind = 'screen_b'");

        var stale = Assert.Single((await Inbox.ListAsync(All, 10, null, Ct)).Items);
        Assert.Empty(stale.StackHits);
        Assert.Empty(await IdsAsync(All with { EmployerType = "agency_named_client" }));
        var detail = await Inbox.DetailAsync(job, Ct);
        Assert.NotNull(detail);
        Assert.DoesNotContain(detail.Facts, f => f.Label is "Employer" or "Stack");
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_marked_job_whose_own_text_changes_stays_marked_and_its_key_still_hides_copies()
    {
        var a = await AddKeptAsync(score: 90, hash: "t1");
        var copy = await AddKeptAsync(score: 80, hash: "t1", location: "Austin, TX");
        var other = await AddKeptAsync(score: 70, hash: "t2");
        await Actions.MarkInterestedAsync(a, Ct);

        await ExecAsync($"UPDATE JobDescriptions SET DescriptionHash = {H("t9")} WHERE JobId = {a}");

        Assert.Equal([other], await IdsAsync());
        Assert.DoesNotContain(copy, await IdsAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Highlighting_is_skipped_when_it_would_make_more_than_500_marks()
    {
        var text = string.Concat(Enumerable.Repeat("<p>You will build services in Go.</p>", 600));
        var job = await AddKeptAsync(hash: Hash, text: text);
        await SeedAsync(job, ScreeningKinds.Role, BackendRole);

        var detail = await Inbox.DetailAsync(job, Ct);

        Assert.NotNull(detail);
        Assert.DoesNotContain("<mark", detail.DescriptionHtml);
        Assert.Contains("You will build services in Go.", detail.DescriptionHtml);
    }

    private async Task SetListingAsync(long job, bool listed, DateTimeOffset at)
    {
        await ExecAsync($"DELETE FROM ListingChecks WHERE JobId = {job}");
        await ExecAsync($"INSERT INTO ListingChecks (JobId, Listed, CheckedAt, HttpStatus) VALUES ({job}, {listed}, {at}, {(listed ? 200 : 404)})");
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Taken_down_job_leaves_the_inbox_until_a_check_finds_it_listed()
    {
        var gone = await AddKeptAsync(score: 90, hash: "h1");
        var listed = await AddKeptAsync(score: 80, hash: "h2");
        var unchecked_ = await AddKeptAsync(score: 70, hash: "h3");
        await SetListingAsync(gone, listed: false, Now.AddHours(-1));
        await SetListingAsync(listed, listed: true, Now.AddHours(-1));

        Assert.Equal([listed, unchecked_], await IdsAsync());

        await SetListingAsync(gone, listed: true, Now);
        Assert.Equal([gone, listed, unchecked_], await IdsAsync());
        Assert.All((await Inbox.ListAsync(All, 10, null, Ct)).Items, i => Assert.Null(i.TakenDownAt));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Shortlist_keeps_a_taken_down_job_and_marks_it()
    {
        var gone = await AddKeptAsync(score: 90, hash: "h1");
        var fine = await AddKeptAsync(score: 80, hash: "h2");
        await Actions.MarkInterestedAsync(gone, Ct);
        await Actions.MarkInterestedAsync(fine, Ct);
        var at = Now.AddHours(-2);
        await SetListingAsync(gone, listed: false, at);

        var list = await Inbox.ShortlistAsync(Ct);

        Assert.Equal([gone, fine], list.Select(i => i.JobId));
        Assert.Equal(at, list[0].TakenDownAt);
        Assert.Null(list[1].TakenDownAt);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Detail_says_when_the_posting_was_found_taken_down()
    {
        var job = await AddKeptAsync(score: 90);
        var at = Now.AddHours(-3);
        await SetListingAsync(job, listed: false, at);

        var detail = await Inbox.DetailAsync(job, Ct);

        Assert.Equal(at, detail!.Item.TakenDownAt);
    }
    [Fact, Trait("Category", "Integration")]
    public async Task A_removed_application_stops_counting_as_applied()
    {
        var apps = new ApplicationService(Db.ConnectionString, Clock, new ApplicationOptions { DeadAfterDays = 21 });
        var a = await AddKeptAsync(score: 90, hash: "ra1");
        var b = await AddKeptAsync(score: 80, hash: "rb1", title: "Backend Engineer");
        await Actions.MarkInterestedAsync(a, Ct);
        var appA = (await apps.ApplyToJobAsync(a, new AppliedInput("Backend", new DateOnly(2026, 11, 19)), "test", Ct)).Application.Id;
        var appB = (await apps.ApplyToJobAsync(b, new AppliedInput("Backend", new DateOnly(2026, 11, 19)), "test", Ct)).Application.Id;
        Assert.DoesNotContain(a, (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));
        Assert.DoesNotContain(b, await IdsAsync());

        await ExecAsync($"UPDATE Applications SET DeletedAt = SYSUTCDATETIME() WHERE Id IN ({appA}, {appB})");

        Assert.Contains(a, (await Inbox.ShortlistAsync(Ct)).Select(i => i.JobId));
        Assert.Contains(b, await IdsAsync());
        var detail = await Inbox.DetailAsync(a, Ct);
        Assert.Equal(JobState.Interested, detail!.State);
        Assert.Null(detail.ApplicationId);

        await ExecAsync($"UPDATE Applications SET DeletedAt = NULL WHERE Id IN ({appA}, {appB})");

        Assert.Equal(JobState.Applied, (await Inbox.DetailAsync(a, Ct))!.State);
        Assert.Equal(JobState.Applied, (await Inbox.DetailAsync(b, Ct))!.State);
    }
    [Fact, Trait("Category", "Integration")]
    public async Task A_repost_of_a_job_whose_application_is_still_linked_counts_as_applied()
    {
        var apps = new ApplicationService(Db.ConnectionString, Clock, new ApplicationOptions());
        var job = await AddKeptAsync(score: 90, hash: "lr1");
        var app = (await apps.ApplyToJobAsync(job, new AppliedInput(null, new DateOnly(2026, 11, 19)), "test", Ct)).Application.Id;

        var repost = await AddKeptAsync(score: 80, hash: "lr1", location: "Austin, TX");

        Assert.DoesNotContain(repost, await IdsAsync());
        var detail = await Inbox.DetailAsync(repost, Ct);
        Assert.Equal(JobState.Applied, detail!.State);
        Assert.Equal(app, detail.ApplicationId);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_tracker_copy_with_no_job_makes_a_matching_repost_count_as_applied()
    {
        var repost = await AddKeptAsync(score: 80, hash: "tc1");
        var other = await AddKeptAsync(score: 70, hash: "tc2");
        long app;
        await using (var db = Db.NewContext())
        {
            var posting = new PostingCopyRow
            {
                Title = "Senior Software Engineer", Company = "Example Co", CompanyNorm = JobRadar.Core.Text.Normalize.Company("Example Co"),
                TitleNorm = JobRadar.Core.Text.Normalize.Title("Senior Software Engineer"), Url = "https://example.test/t", DescriptionText = "x",
                DescriptionHash = H("tc1"), CapturedAt = Now, Source = PostingCopySources.Tracker,
            };
            db.PostingCopies.Add(posting);
            await db.SaveChangesAsync(Ct);
            var row = new ApplicationRow
            {
                Company = "Example Co", CompanyNorm = posting.CompanyNorm, Title = "Senior Software Engineer", TitleNorm = posting.TitleNorm,
                Status = ApplicationStatus.Applied, PostingCopyId = posting.Id, Source = "tracker",
            };
            db.Applications.Add(row);
            await db.SaveChangesAsync(Ct);
            app = row.Id;
        }

        var ids = await IdsAsync();
        Assert.DoesNotContain(repost, ids);
        Assert.Contains(other, ids);
        var detail = await Inbox.DetailAsync(repost, Ct);
        Assert.Equal(JobState.Applied, detail!.State);
        Assert.Equal(app, detail.ApplicationId);
    }
}
