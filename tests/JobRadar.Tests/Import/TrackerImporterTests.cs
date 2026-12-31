using System.Text;
using JobRadar.Data.Entities;
using JobRadar.Data.Export;
using JobRadar.Data.Import;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Import;

public class TrackerImporterTests(SqlFixture fixture) : IClassFixture<SqlFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MemoryStream Json(string text) => new(Encoding.UTF8.GetBytes(text));

    private const string Valid = """
        [
          { "company": "Acme Widgets, Inc.", "title": "Senior Engineer", "status": "applied", "appliedOn": "2026-11-02", "statusChangedOn": "2026-11-03", "resumeVariant": "Backend", "url": "https://example.test/a", "notes": "synthetic note" },
          { "company": "Globex LLC", "title": "Staff Engineer", "status": "no_response", "appliedOn": null, "statusChangedOn": null, "resumeVariant": null, "url": null, "notes": null },
          { "company": "Initech", "title": "Platform Engineer", "status": "job_filled" }
        ]
        """;

    private async Task ResetAsync()
    {
        await using var db = fixture.NewContext();
        await db.Applications.IgnoreQueryFilters().ExecuteDeleteAsync(Ct);
    }

    private async Task<int> CountAsync()
    {
        await using var db = fixture.NewContext();
        return await db.Applications.CountAsync(Ct);
    }

    private async Task<ImportResult> RunAsync(string json)
    {
        await using var db = fixture.NewContext();
        return await TrackerImporter.ImportAsync(db, Json(json), Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Interested_is_rejected_with_a_row_error_and_nothing_is_written()
    {
        await ResetAsync();
        var result = await RunAsync(
            """[ { "company": "Umbrella", "title": "Engineer", "status": "applied" }, { "company": "Hooli", "title": "Dev", "status": "interested" } ]""");

        Assert.Equal(0, result.Added);
        var error = Assert.Single(result.Errors);
        Assert.Contains("tracker[1]", error);
        Assert.Contains("interested is no longer an application status", error);
        Assert.Equal(0, await CountAsync());
    }

    [Fact]
    public void Exporter_has_no_interested_status_to_write()
    {
        var names = Enum.GetNames<ApplicationStatus>();
        Assert.DoesNotContain("Interested", names);
        Assert.All(Enum.GetValues<ApplicationStatus>(), s => Assert.NotEqual("interested", ApplicationExporter.StatusToString(s)));
    }

    private async Task<byte[]> ExportBytesAsync()
    {
        await using var db = fixture.NewContext();
        using var ms = new MemoryStream();
        await ApplicationExporter.ExportAsync(db, ms, Ct);
        return ms.ToArray();
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Imports_rows_with_status_dates_and_normalized_fields()
    {
        await ResetAsync();
        var result = await RunAsync(Valid);
        Assert.Equal(3, result.Added);
        Assert.Empty(result.Errors);

        await using var db = fixture.NewContext();
        var rows = await db.Applications.OrderBy(a => a.Id).ToListAsync(Ct);
        Assert.All(rows, r => Assert.Equal("tracker-import", r.Source));
        Assert.Equal("acme widgets", rows[0].CompanyNorm);
        Assert.Equal("senior engineer", rows[0].TitleNorm);
        Assert.Equal(ApplicationStatus.Applied, rows[0].Status);
        Assert.Equal(new DateOnly(2026, 11, 2), rows[0].AppliedOn);
        Assert.Equal(new DateOnly(2026, 11, 3), rows[0].StatusChangedOn);
        Assert.Equal("Backend", rows[0].ResumeVariant);
        Assert.Equal(ApplicationStatus.NoResponse, rows[1].Status);
        Assert.Null(rows[1].AppliedOn);
        Assert.Equal(ApplicationStatus.JobFilled, rows[2].Status);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Second_import_is_refused()
    {
        await ResetAsync();
        await RunAsync(Valid);
        var result = await RunAsync(Valid);
        Assert.Equal(["3 tracker-import rows already exist. The tracker import is one-time."], result.Errors);
        Assert.Equal(0, result.Added);
        Assert.Equal(3, await CountAsync());
    }

    private async Task<List<(string Company, string Source, long? JobId)>> RowsAsync()
    {
        await using var db = fixture.NewContext();
        var rows = await db.Applications.OrderBy(a => a.Id).Select(a => new { a.Company, a.Source, a.JobId }).ToListAsync(Ct);
        return [.. rows.Select(r => (r.Company, r.Source, r.JobId))];
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Export_import_export_is_byte_identical()
    {
        await ResetAsync();
        await RunAsync(Valid);
        var first = await ExportBytesAsync();
        Assert.NotEqual(0xEF, first[0]);

        await ResetAsync();
        var result = await RunAsync(Encoding.UTF8.GetString(first));
        Assert.Empty(result.Errors);
        var second = await ExportBytesAsync();
        Assert.Equal(first, second);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Lead_round_trips_through_export_and_import()
    {
        await ResetAsync();
        var result = await RunAsync(Valid.TrimEnd().TrimEnd(']').TrimEnd()
            + ",\n  { \"company\": \"Sample Staffing\", \"title\": \"Contract Engineer\", \"status\": \"lead\", \"appliedOn\": null, \"statusChangedOn\": \"2026-11-05\" }\n]");
        Assert.Empty(result.Errors);
        Assert.Equal(4, result.Added);
        await using (var db = fixture.NewContext())
        {
            var lead = await db.Applications.OrderBy(a => a.Id).LastAsync(Ct);
            Assert.Equal(ApplicationStatus.Lead, lead.Status);
            Assert.Null(lead.AppliedOn);
        }

        var first = await ExportBytesAsync();
        Assert.Contains("\"status\": \"lead\"", Encoding.UTF8.GetString(first), StringComparison.Ordinal);
        await ResetAsync();
        Assert.Empty((await RunAsync(Encoding.UTF8.GetString(first))).Errors);
        Assert.Equal(first, await ExportBytesAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Not_submitted_round_trips_through_export_and_import()
    {
        await ResetAsync();
        var result = await RunAsync(Valid.TrimEnd().TrimEnd(']').TrimEnd()
            + ",\n  { \"company\": \"Invented Labs\", \"title\": \"Platform Engineer\", \"status\": \"not_submitted\", \"appliedOn\": null, \"statusChangedOn\": \"2026-11-06\" }\n]");
        Assert.Empty(result.Errors);
        Assert.Equal(4, result.Added);
        await using (var db = fixture.NewContext())
        {
            var last = await db.Applications.OrderBy(a => a.Id).LastAsync(Ct);
            Assert.Equal(ApplicationStatus.NotSubmitted, last.Status);
        }

        var first = await ExportBytesAsync();
        Assert.Contains("\"status\": \"not_submitted\"", Encoding.UTF8.GetString(first), StringComparison.Ordinal);
        await ResetAsync();
        Assert.Empty((await RunAsync(Encoding.UTF8.GetString(first))).Errors);
        Assert.Equal(first, await ExportBytesAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Bad_status_date_and_missing_company_fail_everything_listing_each_index()
    {
        await ResetAsync();
        var result = await RunAsync("""
            [
              { "company": "Acme", "title": "Engineer", "status": "applied" },
              { "company": "Globex", "title": "Engineer", "status": "ghosted" },
              { "company": "Initech", "title": "Engineer", "status": "applied", "appliedOn": "11/02/2026" },
              { "title": "Engineer", "status": "applied" }
            ]
            """);
        Assert.Equal(0, result.Added);
        Assert.Contains(result.Errors, e => e.StartsWith("tracker[1]:"));
        Assert.Contains(result.Errors, e => e.StartsWith("tracker[2]:"));
        Assert.Contains(result.Errors, e => e.StartsWith("tracker[3]:"));
        Assert.Equal(0, await CountAsync());
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("\"applied_on\": \"2026-11-02\"", "unknown key 'applied_on'")]
    [InlineData("\"AppliedOn\": \"2026-11-02\"", "unknown key 'AppliedOn'")]
    [InlineData("\"notes\": 123", "'notes' must be a string")]
    [InlineData("\"url\": [\"x\"]", "'url' must be a string")]
    [InlineData("\"resumeVariant\": 5", "'resumeVariant' must be a string")]
    [InlineData("\"appliedOn\": 20261102", "'appliedOn' must be a string")]
    public async Task Unknown_key_or_non_string_value_fails_naming_index_and_key_and_writes_nothing(string extra, string expected)
    {
        await ResetAsync();
        var result = await RunAsync($$"""
            [
              { "company": "Acme", "title": "Engineer", "status": "applied" },
              { "company": "Globex", "title": "Engineer", "status": "applied", {{extra}} }
            ]
            """);
        Assert.Equal(0, result.Added);
        var error = Assert.Single(result.Errors);
        Assert.StartsWith("tracker[1]: ", error);
        Assert.Contains(expected, error);
        Assert.Equal(0, await CountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Non_string_required_field_reports_one_error_not_also_missing()
    {
        await ResetAsync();
        var result = await RunAsync("""[ { "company": 42, "title": "Engineer", "status": "applied" } ]""");
        var error = Assert.Single(result.Errors);
        Assert.Equal("tracker[0]: 'company' must be a string or null, not Number.", error);
    }

    private async Task<(int Code, string Err)> RunCliAsync(string json, params string[] extra)
    {
        var file = Path.Combine(Path.GetTempPath(), $"jobradar-tracker-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(file, json, Ct);
        try
        {
            var (code, _, err) = TestCli.Run(["import", "tracker", "--file", file, .. extra, "--connection", fixture.ConnectionString]);
            return (code, err);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Cli_replace_is_an_unknown_option_and_changes_nothing()
    {
        await ResetAsync();
        await RunAsync(Valid);
        var before = await RowsAsync();

        var (code, err) = await RunCliAsync("""[ { "company": "Umbrella", "title": "Engineer", "status": "offer" } ]""", "--replace");

        Assert.Equal(1, code);
        Assert.Contains("Unrecognized command or argument '--replace'", err);
        Assert.Equal(before, await RowsAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Cli_unknown_key_exits_1_and_writes_nothing()
    {
        await ResetAsync();
        var (code, err) = await RunCliAsync("""[ { "company": "Acme", "title": "Engineer", "status": "applied", "AppliedOn": "2026-11-02" } ]""");
        Assert.Equal(1, code);
        Assert.Contains("tracker[0]: unknown key 'AppliedOn'", err);
        Assert.Equal(0, await CountAsync());
    }
}
