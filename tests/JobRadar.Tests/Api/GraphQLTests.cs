using System.Net;
using System.Text.Json;
using JobRadar.Data.Entities;
using JobRadar.Tests.App;
using Microsoft.EntityFrameworkCore;
using static JobRadar.Tests.Api.GraphQLClient;

namespace JobRadar.Tests.Api;

[Trait("Category", "Integration")]
public sealed class GraphQLTests(ApiFactory api) : AppWorldBase(api.Sql), IClassFixture<ApiFactory>
{
    private const string InboxQuery = """
        query Inbox($first: Int, $after: String) {
          inbox(first: $first, after: $after) {
            edges { cursor node { jobId score title company } }
            nodes { jobId }
            pageInfo { hasNextPage endCursor }
          }
        }
        """;

    // One of each operation the schema offers; every one must be refused without a session.
    private static readonly string[] Operations =
    [
        "{ inbox { nodes { jobId } } }",
        "{ job(id: 1) { url } }",
        "{ shortlist { jobId } }",
        "{ applications { pending { id } } }",
        "{ application(id: 1) { url } }",
        "{ upcomingRounds { overdue } }",
        "{ lastRun { latest { id } latestSucceeded { id } } }",
        "{ lastBackup { at } }",
        "{ __typename }",
        "mutation { markInterested(jobId: 1) { undoToken } }",
        "mutation { pass(jobId: 1, excludeCompany: true) { undoToken } }",
        "mutation { undoAction(jobId: 1, undoToken: \"00000000000000000000000000000001\") { undone } }",
        "mutation { notForMe(jobId: 1) { undoToken } }",
    ];

    private async Task<HttpClient> SignedInAsync()
    {
        var client = api.NewClient();
        await api.SignInAsync(client);
        return client;
    }

    [Fact]
    public async Task Every_operation_requires_auth()
    {
        var job = await AddKeptAsync();
        using var anonymous = api.NewClient();

        foreach (var operation in Operations)
        {
            var response = await PostAsync(anonymous, operation.Replace("jobId: 1", $"jobId: {job}", StringComparison.Ordinal), ct: Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            Assert.DoesNotContain("\"data\"", await response.Content.ReadAsStringAsync(Ct));
        }

        // Nothing was written by any of them.
        await using var db = Db.NewContext();
        Assert.Equal(0, await db.JobActions.CountAsync(Ct));
        Assert.Equal(0, await db.Applications.CountAsync(Ct));
    }

    [Fact]
    public async Task Only_the_triage_mutations_remain()
    {
        using var client = await SignedInAsync();

        // Every other change is made through Claude's connector; the web app triages and signs in only.
        var mutation = (await DataAsync(client, "{ __type(name: \"Mutation\") { fields { name } } }", ct: Ct)).GetProperty("__type");
        Assert.Equal(["markInterested", "notForMe", "pass", "undoAction"],
            mutation.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()).Order(StringComparer.Ordinal));
        var query = (await DataAsync(client, "{ __type(name: \"Query\") { fields { name } } }", ct: Ct)).GetProperty("__type");
        Assert.DoesNotContain("runStatus", query.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Introspection_requires_auth()
    {
        const string query = "{ __schema { queryType { name } mutationType { name } subscriptionType { name } } }";
        using var anonymous = api.NewClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(anonymous, query, ct: Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(anonymous, "{ __type(name: \"Query\") { name } }", ct: Ct)).StatusCode);

        using var client = await SignedInAsync();
        var schema = (await DataAsync(client, query, ct: Ct)).GetProperty("__schema");
        Assert.Equal("Query", schema.GetProperty("queryType").GetProperty("name").GetString());
        Assert.Equal("Mutation", schema.GetProperty("mutationType").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, schema.GetProperty("subscriptionType").ValueKind);
    }

    [Fact]
    public async Task Depth_over_8_rejected()
    {
        using var client = await SignedInAsync();

        // Depth 8 passes; depth 9 is refused before it runs.
        const string eight = "{ __schema { types { fields { type { ofType { ofType { ofType { name } } } } } } } }";
        const string nine = "{ __schema { types { fields { type { ofType { ofType { ofType { ofType { name } } } } } } } } }";
        await DataAsync(client, eight, ct: Ct);
        var errors = await ErrorsAsync(client, nine, ct: Ct);
        Assert.Contains("depth", Messages(errors), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Page_over_100_rejected()
    {
        await AddKeptAsync();
        using var client = await SignedInAsync();

        var ok = await DataAsync(client, InboxQuery, new { first = 100 }, Ct);
        Assert.Single(ok.GetProperty("inbox").GetProperty("nodes").EnumerateArray());

        var errors = await ErrorsAsync(client, InboxQuery, new { first = 101 }, Ct);
        Assert.Contains("maximum allowed items per page", Messages(errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Batching_refused()
    {
        using var client = await SignedInAsync();

        // A request batch (a JSON array of operations) and a variable batch (an array of variable sets) are both refused.
        var batch = await client.PostAsync("/graphql", JsonContent("""[{"query":"{ __typename }"},{"query":"{ __typename }"}]"""), Ct);
        Assert.NotEqual(HttpStatusCode.OK, batch.StatusCode);
        var variables = await client.PostAsync("/graphql",
            JsonContent("""{"query":"query($first: Int) { inbox(first: $first) { nodes { jobId } } }","variables":[{"first":1},{"first":2}]}"""), Ct);
        Assert.NotEqual(HttpStatusCode.OK, variables.StatusCode);
    }

    [Fact]
    public async Task Request_over_1_mb_refused()
    {
        using var client = await SignedInAsync();
        var padding = new string(' ', 1024 * 1024);
        var response = await PostAsync(client, "{ __typename }" + padding, ct: Ct);
        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, "{ __typename }", ct: Ct)).StatusCode);
    }

    [Fact]
    public async Task Inbox_query_returns_items()
    {
        var low = await AddKeptAsync(score: 30, hash: "g1", title: "Backend Engineer");
        var high = await AddKeptAsync(score: 70, hash: "g2", title: "Platform Engineer");
        var mid = await AddKeptAsync(score: 50, hash: "g3", title: "Software Engineer");
        using var client = await SignedInAsync();

        var first = (await DataAsync(client, InboxQuery, new { first = 2 }, Ct)).GetProperty("inbox");
        var edges = first.GetProperty("edges").EnumerateArray().ToList();
        Assert.Equal([high, mid], edges.Select(e => e.GetProperty("node").GetProperty("jobId").GetInt64()));
        Assert.Equal("Platform Engineer", edges[0].GetProperty("node").GetProperty("title").GetString());
        Assert.Equal(70, edges[0].GetProperty("node").GetProperty("score").GetInt32());
        Assert.All(edges, e => Assert.False(string.IsNullOrEmpty(e.GetProperty("cursor").GetString())));
        var info = first.GetProperty("pageInfo");
        Assert.True(info.GetProperty("hasNextPage").GetBoolean());
        var end = info.GetProperty("endCursor").GetString();
        Assert.Equal(edges[^1].GetProperty("cursor").GetString(), end);

        var second = (await DataAsync(client, InboxQuery, new { first = 2, after = end }, Ct)).GetProperty("inbox");
        Assert.Equal([low], second.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("jobId").GetInt64()));
        Assert.False(second.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());

        // The detail of one job, and a missing job is null rather than an error.
        var detail = await DataAsync(client, $"{{ job(id: {mid}) {{ item {{ jobId title }} url descriptionHtml reasons {{ text points }} facts {{ label value }} }} missing: job(id: -1) {{ url }} }}", ct: Ct);
        Assert.Equal(mid, detail.GetProperty("job").GetProperty("item").GetProperty("jobId").GetInt64());
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("missing").ValueKind);
    }

    [Fact]
    public async Task Job_detail_and_shortlist_carry_the_taken_down_time()
    {
        var job = await AddKeptAsync(score: 70);
        var at = new DateTimeOffset(2026, 11, 20, 9, 15, 0, TimeSpan.Zero);
        await ExecAsync($"INSERT INTO ListingChecks (JobId, Listed, CheckedAt, HttpStatus) VALUES ({job}, {false}, {at}, {404})");
        using var client = await SignedInAsync();

        var detail = await DataAsync(client, $"{{ job(id: {job}) {{ item {{ takenDownAt closed }} }} }}", ct: Ct);
        var taken = detail.GetProperty("job").GetProperty("item").GetProperty("takenDownAt").GetString();
        Assert.Equal(at, DateTimeOffset.Parse(taken!, System.Globalization.CultureInfo.InvariantCulture));

        // Hidden from the inbox, still on the shortlist once marked.
        var inbox = await DataAsync(client, "{ inbox { nodes { jobId } } }", ct: Ct);
        Assert.Empty(inbox.GetProperty("inbox").GetProperty("nodes").EnumerateArray());
        await DataAsync(client, $"mutation {{ markInterested(jobId: {job}) {{ undoToken }} }}", ct: Ct);
        var shortlist = await DataAsync(client, "{ shortlist { jobId takenDownAt } }", ct: Ct);
        Assert.Equal(JsonValueKind.String, shortlist.GetProperty("shortlist")[0].GetProperty("takenDownAt").ValueKind);
    }

    [Fact]
    public async Task Mutations_round_trip()
    {
        var liked = await AddKeptAsync(score: 60, hash: "m1", company: "Invented Robotics");
        var passed = await AddKeptAsync(score: 50, hash: "m2", company: "Sample Widgets");
        var other = await AddKeptAsync(score: 40, hash: "m3", company: "Example Co");
        using var client = await SignedInAsync();

        // Interested, then the shortlist shows it.
        Assert.False(string.IsNullOrEmpty((await DataAsync(client, $"mutation {{ markInterested(jobId: {liked}) {{ undoToken }} }}", ct: Ct))
            .GetProperty("markInterested").GetProperty("undoToken").GetString()));
        var shortlist = (await DataAsync(client, "{ shortlist { jobId action } }", ct: Ct)).GetProperty("shortlist");
        Assert.Equal(liked, Assert.Single(shortlist.EnumerateArray()).GetProperty("jobId").GetInt64());

        // Pass with "never show this company" writes the exclude; undo removes it again.
        var token = (await DataAsync(client, $"mutation {{ pass(jobId: {passed}, excludeCompany: true) {{ undoToken }} }}", ct: Ct))
            .GetProperty("pass").GetProperty("undoToken").GetString();
        await using (var db = Db.NewContext()) Assert.Equal(1, await db.Decisions.CountAsync(Ct));
        var undoMutation = $"mutation {{ undoAction(jobId: {passed}, undoToken: \"{token}\") {{ undone decisionRemoved }} }}";
        var undo = (await DataAsync(client, undoMutation, ct: Ct)).GetProperty("undoAction");
        Assert.True(undo.GetProperty("undone").GetBoolean());
        Assert.True(undo.GetProperty("decisionRemoved").GetBoolean());
        // A retried undo (lost response) changes nothing.
        Assert.False((await DataAsync(client, undoMutation, ct: Ct)).GetProperty("undoAction").GetProperty("undone").GetBoolean());
        Assert.Equal("BAD_INPUT", Codes(await ErrorsAsync(client, $"mutation {{ undoAction(jobId: {passed}, undoToken: \"nope\") {{ undone }} }}", ct: Ct)));
        await using (var db = Db.NewContext()) Assert.Equal(0, await db.Decisions.CountAsync(Ct));
        await DataAsync(client, $"mutation {{ notForMe(jobId: {other}) {{ undoToken }} }}", ct: Ct);
        var inbox = (await DataAsync(client, "{ inbox { nodes { jobId } } }", ct: Ct)).GetProperty("inbox").GetProperty("nodes");
        Assert.Equal([passed], inbox.EnumerateArray().Select(n => n.GetProperty("jobId").GetInt64()));

        // A missing application is null; a missing job is NOT_FOUND.
        Assert.Equal(JsonValueKind.Null, (await DataAsync(client, "{ application(id: -1) { url } }", ct: Ct)).GetProperty("application").ValueKind);
        Assert.Equal("NOT_FOUND", Codes(await ErrorsAsync(client, "mutation { markInterested(jobId: -1) { undoToken } }", ct: Ct)));
    }

    [Fact]
    public async Task Mark_interested_twice_is_idempotent_over_http()
    {
        var job = await AddKeptAsync(hash: "twice");
        using var phone = await SignedInAsync();
        var mutation = $"mutation {{ markInterested(jobId: {job}) {{ undoToken }} }}";

        // A double tap: two requests at once, then a retry after a flaky connection.
        var taps = await Task.WhenAll(PostAsync(phone, mutation, ct: Ct), PostAsync(phone, mutation, ct: Ct));
        Assert.All(taps, t => Assert.Equal(HttpStatusCode.OK, t.StatusCode));
        await DataAsync(phone, mutation, ct: Ct);

        await using var db = Db.NewContext();
        Assert.Equal(1, await db.JobActions.CountAsync(a => a.JobId == job && a.Action == JobActionKinds.Interested, Ct));
        Assert.Equal(1, await db.PostingCopies.CountAsync(Ct));
    }

    [Fact]
    public async Task Triage_needs_the_preflight_header()
    {
        var job = await AddKeptAsync(hash: "preflight");
        var mark = $"mutation {{ markInterested(jobId: {job}) {{ undoToken }} }}";

        // Without the preflight header (a cross-site form), nothing is written.
        using var bare = api.NewClient(preflight: false);
        await api.SignInAsync(bare);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(bare, mark, ct: Ct)).StatusCode);
        await using (var db = Db.NewContext()) Assert.Equal(0, await db.JobActions.CountAsync(Ct));

        using var pc = await SignedInAsync();
        await DataAsync(pc, mark, ct: Ct);
        Assert.Equal([job], (await DataAsync(pc, "{ shortlist { jobId } }", ct: Ct)).GetProperty("shortlist").EnumerateArray().Select(e => e.GetProperty("jobId").GetInt64()));
    }

    [Fact]
    public async Task Removed_rows_are_hidden_in_every_view()
    {
        using var pc = await SignedInAsync();
        var today = DateOnly.FromDateTime(DateTime.Now);
        var job = await AddKeptAsync(hash: "removed-views");
        await DataAsync(pc, $"mutation {{ markInterested(jobId: {job}) {{ undoToken }} }}", ct: Ct);
        var apps = new JobRadar.App.Applications.ApplicationService(Db.ConnectionString, TimeProvider.System, new JobRadar.App.Applications.ApplicationOptions());
        var id = (await apps.ApplyToJobAsync(job, new JobRadar.App.Applications.AppliedInput(null, today), "test", Ct)).Application.Id;
        var (note, _) = await apps.AddNoteOnceAsync(id, today, "Called Dana Example.", "test", Ct);
        var answer = Assert.Single((await apps.AddAnswersAsync(id, [new JobRadar.App.Applications.AnswerPair("Why us?", "The work.")], "test", Ct)).Added);
        var (contact, _) = await apps.AddContactAsync(id,
            new JobRadar.App.Applications.ContactInput("Dana Example", null, ContactRelationships.Recruiter, null, null, null), "test", Ct);
        var file = (await apps.AddFileOnceAsync(id, ApplicationFileKinds.Resume, "resume.pdf", new MemoryStream(TestFiles.Pdf()), "test", Ct)).File!;
        await apps.AddRoundAsync(id,
            new JobRadar.App.Applications.RoundInput(today.AddDays(2), null, RoundKinds.Other, null, null, null, null, null, null, null, null, null, null, null), "test", Ct);
        const string upcoming = "{ upcomingRounds { round { applicationId } } }";
        IEnumerable<long> UpcomingApps(JsonElement data) =>
            data.GetProperty("upcomingRounds").EnumerateArray().Select(u => u.GetProperty("round").GetProperty("applicationId").GetInt64());

        await apps.RemoveNoteAsync(id, note.Id, "test", Ct);
        await apps.RemoveAnswerAsync(id, answer.Id, "test", Ct);
        await apps.RemoveContactAsync(id, contact.Id, "test", Ct);
        await apps.RemoveFileAsync(id, file.Id, "test", Ct);

        var detail = (await DataAsync(pc, $"{{ application(id: {id}) {{ notes {{ id }} answers {{ id }} contacts {{ id }} files {{ id }} rounds {{ prepNotes }} }} }}", ct: Ct))
            .GetProperty("application");
        foreach (var list in new[] { "answers", "contacts", "files" })
        {
            Assert.Empty(detail.GetProperty(list).EnumerateArray());
        }
        // The round moved the status and wrote its own note; the removed note is gone.
        Assert.DoesNotContain(note.Id, detail.GetProperty("notes").EnumerateArray().Select(n => n.GetProperty("id").GetInt64()));
        Assert.Single(detail.GetProperty("rounds").EnumerateArray());
        Assert.Equal([id], UpcomingApps(await DataAsync(pc, upcoming, ct: Ct)));

        // The application itself removed: gone from every list, and the job is back on the shortlist.
        await apps.DeleteApplicationAsync(id, "test", Ct);

        var sections = (await DataAsync(pc, "{ applications { inMotion { id } pending { id } concluded { id } } }", ct: Ct)).GetProperty("applications");
        Assert.All(new[] { "inMotion", "pending", "concluded" }, s => Assert.Empty(sections.GetProperty(s).EnumerateArray()));
        Assert.Equal(JsonValueKind.Null, (await DataAsync(pc, $"{{ application(id: {id}) {{ url }} }}", ct: Ct)).GetProperty("application").ValueKind);
        Assert.Empty(UpcomingApps(await DataAsync(pc, upcoming, ct: Ct)));
        Assert.Equal("INTERESTED", (await DataAsync(pc, $"{{ job(id: {job}) {{ state }} }}", ct: Ct)).GetProperty("job").GetProperty("state").GetString());
    }

    [Fact]
    public async Task Application_still_loads_when_the_prep_document_cannot_be_rendered_as_markdown()
    {
        using var pc = await SignedInAsync();
        var today = DateOnly.FromDateTime(DateTime.Now);
        var apps = new JobRadar.App.Applications.ApplicationService(Db.ConnectionString, TimeProvider.System, new JobRadar.App.Applications.ApplicationOptions());
        var id = (await apps.CreateManualAsync(
            new JobRadar.App.Applications.ManualApplicationInput("Invented Labs", "Platform Engineer", "https://example.test/p", "AI", today, "Plain posting text."), "test", Ct))
            .Application.Id;
        await apps.SetPrepAsync(id, new string('>', 5000) + " x", "test", Ct);

        var app = (await DataAsync(pc, $"{{ application(id: {id}) {{ prepLength prepHtml }} }}", ct: Ct)).GetProperty("application");

        Assert.Equal(5002, app.GetProperty("prepLength").GetInt32());
        Assert.StartsWith("<pre>", app.GetProperty("prepHtml").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Application_returns_contacts_rounds_and_prep_and_upcoming_rounds_lists_overdue_and_soon()
    {
        using var pc = await SignedInAsync();
        var today = DateOnly.FromDateTime(DateTime.Now);
        var apps = new JobRadar.App.Applications.ApplicationService(Db.ConnectionString, TimeProvider.System, new JobRadar.App.Applications.ApplicationOptions());
        var id = (await apps.CreateManualAsync(
            new JobRadar.App.Applications.ManualApplicationInput("Invented Labs", "Platform Engineer", "https://example.test/p", "AI", today, "Plain posting text."), "test", Ct))
            .Application.Id;
        var empty = (await DataAsync(pc, $"{{ application(id: {id}) {{ contacts {{ id }} rounds {{ wentWell }} prepHtml prepLength }} }}", ct: Ct)).GetProperty("application");
        Assert.Empty(empty.GetProperty("contacts").EnumerateArray());
        Assert.Empty(empty.GetProperty("rounds").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("prepHtml").ValueKind);
        Assert.Equal(0, empty.GetProperty("prepLength").GetInt32());

        await apps.SetPrepAsync(id, "# Plan\n\nAsk about **scale**.", "test", Ct);
        long contact;
        await using (var db = Db.NewContext())
        {
            var person = new ApplicationContactRow { ApplicationId = id, Name = "Dana Example", Role = "Recruiter", Relationship = ContactRelationships.Recruiter, CreatedAt = Now, UpdatedAt = Now };
            db.ApplicationContacts.Add(person);
            await db.SaveChangesAsync(Ct);
            contact = person.Id;
            var overdue = new InterviewRoundRow { ApplicationId = id, On = today.AddDays(-2), Kind = RoundKinds.Other, CreatedAt = Now, UpdatedAt = Now };
            var soon = new InterviewRoundRow
            {
                ApplicationId = id, On = today.AddDays(2), At = new TimeOnly(14, 30), Kind = RoundKinds.Other, LengthMinutes = 45, WentWell = "Warm", CreatedAt = Now, UpdatedAt = Now,
            };
            var far = new InterviewRoundRow { ApplicationId = id, On = today.AddDays(30), Kind = RoundKinds.Other, CreatedAt = Now, UpdatedAt = Now };
            db.InterviewRounds.AddRange(overdue, soon, far);
            await db.SaveChangesAsync(Ct);
            db.InterviewRoundContacts.Add(new InterviewRoundContactRow { RoundId = soon.Id, ContactId = person.Id });
            await db.SaveChangesAsync(Ct);
        }

        var app = (await DataAsync(pc,
            $"{{ application(id: {id}) {{ contacts {{ id name role relationship }} prepHtml prepLength rounds {{ summary {{ on at lengthMinutes status with {{ id name }} }} wentWell }} }} }}", ct: Ct))
            .GetProperty("application");
        var person1 = Assert.Single(app.GetProperty("contacts").EnumerateArray());
        Assert.Equal(contact, person1.GetProperty("id").GetInt64());
        Assert.Equal("Dana Example", person1.GetProperty("name").GetString());
        Assert.Contains("<strong>scale</strong>", app.GetProperty("prepHtml").GetString());
        Assert.Equal("# Plan\n\nAsk about **scale**.".Length, app.GetProperty("prepLength").GetInt32());
        var rounds = app.GetProperty("rounds").EnumerateArray().ToList();
        Assert.Equal(3, rounds.Count);
        var second = rounds[1];
        Assert.Equal(today.AddDays(2).ToString("yyyy-MM-dd"), second.GetProperty("summary").GetProperty("on").GetString());
        Assert.Equal("14:30", second.GetProperty("summary").GetProperty("at").GetString());
        Assert.Equal("Warm", second.GetProperty("wentWell").GetString());
        Assert.Equal("Dana Example", Assert.Single(second.GetProperty("summary").GetProperty("with").EnumerateArray()).GetProperty("name").GetString());

        var upcoming = (await DataAsync(pc,
            "{ upcomingRounds { company title overdue round { on at } } }", ct: Ct)).GetProperty("upcomingRounds").EnumerateArray().ToList();
        Assert.Equal([true, false], upcoming.Select(u => u.GetProperty("overdue").GetBoolean()));
        Assert.All(upcoming, u => Assert.Equal("Invented Labs", u.GetProperty("company").GetString()));
        var wide = (await DataAsync(pc, "{ upcomingRounds(days: 60) { overdue } }", ct: Ct)).GetProperty("upcomingRounds");
        Assert.Equal(3, wide.GetArrayLength());
        Assert.True((await ErrorsAsync(pc, "{ upcomingRounds(days: 61) { overdue } }", ct: Ct)).GetArrayLength() > 0);
    }

    private static StringContent JsonContent(string json) => new(json, System.Text.Encoding.UTF8, "application/json");
}
