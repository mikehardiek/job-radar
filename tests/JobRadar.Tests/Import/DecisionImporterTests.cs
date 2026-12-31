using System.Text;
using JobRadar.Data.Entities;
using JobRadar.Data.Import;
using JobRadar.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Import;

public class DecisionImporterTests(SqlFixture fixture) : IClassFixture<SqlFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MemoryStream Json(string text) => new(Encoding.UTF8.GetBytes(text));

    private const string Valid = """
        { "decisions": [
          { "scope": "company", "company": "Acme Widgets, Inc.", "kind": "exclude", "reason": "synthetic reason", "date": "2026-11-02", "revisit": "after Q2" },
          { "scope": "req", "company": "Globex LLC", "title": "Senior Engineer", "kind": "fit", "reason": "synthetic fit" }
        ] }
        """;

    private async Task<int> CountAsync()
    {
        await using var db = fixture.NewContext();
        return await db.Decisions.CountAsync(Ct);
    }

    private async Task ResetAsync()
    {
        await using var db = fixture.NewContext();
        await db.Decisions.ExecuteDeleteAsync(Ct);
    }

    private async Task<ImportResult> RunAsync(string json)
    {
        await using var db = fixture.NewContext();
        return await DecisionImporter.ImportAsync(db, Json(json), Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Adds_company_exclude_and_req_fit_with_normalized_fields()
    {
        await ResetAsync();
        var result = await RunAsync(Valid);
        Assert.Equal(2, result.Added);
        Assert.Equal(0, result.Skipped);
        Assert.Empty(result.Errors);

        await using var db = fixture.NewContext();
        var company = await db.Decisions.SingleAsync(d => d.Scope == DecisionScope.Company, Ct);
        Assert.Equal("acme widgets", company.CompanyNorm);
        Assert.Null(company.TitleNorm);
        Assert.Equal(DecisionKind.Exclude, company.Kind);
        Assert.Equal(new DateOnly(2026, 11, 2), company.Date);
        Assert.Equal("after Q2", company.Revisit);
        var req = await db.Decisions.SingleAsync(d => d.Scope == DecisionScope.Req, Ct);
        Assert.Equal("globex", req.CompanyNorm);
        Assert.Equal("senior engineer", req.TitleNorm);
        Assert.Equal(DecisionKind.Fit, req.Kind);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Rerun_adds_nothing_and_skips_both()
    {
        await ResetAsync();
        await RunAsync(Valid);
        var again = await RunAsync(Valid);
        Assert.Equal(0, again.Added);
        Assert.Equal(2, again.Skipped);
        Assert.Equal(2, await CountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task In_file_duplicate_is_skipped()
    {
        await ResetAsync();
        var result = await RunAsync("""
            { "decisions": [
              { "scope": "company", "company": "Acme Widgets", "kind": "exclude", "reason": "a" },
              { "scope": "company", "company": "ACME Widgets Inc", "kind": "exclude", "reason": "b" }
            ] }
            """);
        Assert.Equal(1, result.Added);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(1, await CountAsync());
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("""{ "scope": "company", "company": "Acme", "kind": "maybe", "reason": "r" }""")]
    [InlineData("""{ "scope": "region", "company": "Acme", "kind": "note", "reason": "r" }""")]
    [InlineData("""{ "scope": "req", "company": "Acme", "kind": "fit", "reason": "r" }""")]
    [InlineData("""{ "scope": "company", "company": "Acme", "kind": "note", "reason": "r", "date": "11/02/2026" }""")]
    [InlineData("""{ "scope": "company", "company": " . , ", "kind": "note", "reason": "r" }""")]
    public async Task Invalid_entry_reports_its_index_and_writes_nothing(string bad)
    {
        await ResetAsync();
        var json = $$"""
            { "decisions": [
              { "scope": "company", "company": "Good Co", "kind": "note", "reason": "ok" },
              {{bad}}
            ] }
            """;
        var result = await RunAsync(json);
        Assert.Equal(0, result.Added);
        var error = Assert.Single(result.Errors);
        Assert.StartsWith("decisions[1]: ", error);
        Assert.Equal(0, await CountAsync());
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("""{ "scope": "company", "company": "Acme", "kind": "note", "reason": "r", "date": 20261102 }""", "'date'")]
    [InlineData("""{ "scope": "company", "company": "Acme", "kind": "note", "reason": "r", "revisit": 7 }""", "'revisit'")]
    [InlineData("""{ "scope": "company", "company": "Acme", "kind": "note", "reason": "r", "Revisit": "later" }""", "'Revisit'")]
    [InlineData("""{ "scope": "company", "company": "Acme", "kind": "note", "reason": "r", "notes": "x" }""", "'notes'")]
    [InlineData("""{ "scope": "company", "company": "Acme", "kind": "note", "reason": "r", "title": "Engineer" }""", "title")]
    [InlineData("""{ "scope": "company", "company": "LONG", "kind": "note", "reason": "r" }""", "company is longer than 200")]
    [InlineData("""{ "scope": "company", "company": "Acme", "kind": "note", "reason": "r", "revisit": "LONG" }""", "revisit is longer than 200")]
    public async Task Strict_entry_check_fails_naming_index_and_key_and_writes_nothing(string bad, string expected)
    {
        await ResetAsync();
        var json = $$"""
            { "decisions": [
              { "scope": "company", "company": "Good Co", "kind": "note", "reason": "ok" },
              {{bad.Replace("LONG", new string('x', 201))}}
            ] }
            """;
        var result = await RunAsync(json);
        Assert.Equal(0, result.Added);
        var error = Assert.Single(result.Errors);
        Assert.StartsWith("decisions[1]: ", error);
        Assert.Contains(expected, error);
        Assert.Equal(0, await CountAsync());
    }

    [Theory, Trait("Category", "Integration")]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    public async Task Empty_or_whitespace_title_on_a_company_decision_is_treated_as_absent(string title)
    {
        // Only a real title on a company decision is an error.
        await ResetAsync();
        var result = await RunAsync($$"""
            { "decisions": [ { "scope": "company", "company": "Acme", "kind": "note", "reason": "r", "title": {{title}} } ] }
            """);
        Assert.Empty(result.Errors);
        Assert.Equal(1, result.Added);
        await using var db = fixture.NewContext();
        var row = await db.Decisions.SingleAsync(Ct);
        Assert.Null(row.Title);
        Assert.Null(row.TitleNorm);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Errors_for_every_entry_are_reported_together()
    {
        await ResetAsync();
        var result = await RunAsync("""
            { "decisions": [
              { "scope": "company", "company": "Acme", "kind": "note", "reason": "r", "applied_on": "x" },
              { "scope": "company", "company": "Globex", "kind": "note", "reason": "r" },
              { "scope": "company", "company": "Initech", "kind": "note", "reason": "r", "date": 20261102 }
            ] }
            """);
        Assert.Equal(2, result.Errors.Count);
        Assert.StartsWith("decisions[0]: ", result.Errors[0]);
        Assert.StartsWith("decisions[2]: ", result.Errors[1]);
        Assert.Equal(0, await CountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Entries_equal_under_the_database_collation_are_duplicates_in_file_and_against_the_table()
    {
        await ResetAsync();
        var inFile = await RunAsync("""
            { "decisions": [
              { "scope": "company", "company": "Stra\u00DFe", "kind": "exclude", "reason": "a" },
              { "scope": "company", "company": "Strasse", "kind": "exclude", "reason": "b" },
              { "scope": "company", "company": "\uFF21cme", "kind": "exclude", "reason": "c" },
              { "scope": "company", "company": "ACME", "kind": "exclude", "reason": "d" }
            ] }
            """);
        Assert.Empty(inFile.Errors);
        Assert.Equal((2, 2), (inFile.Added, inFile.Skipped));

        var again = await RunAsync("""
            { "decisions": [ { "scope": "company", "company": "STRASSE", "kind": "exclude", "reason": "e" } ] }
            """);
        Assert.Empty(again.Errors);
        Assert.Equal((0, 1), (again.Added, again.Skipped));
        Assert.Equal(2, await CountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Cli_strict_check_failure_exits_1()
    {
        await ResetAsync();
        var file = Path.Combine(Path.GetTempPath(), $"jobradar-decisions-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(file, """{ "decisions": [ { "scope": "company", "company": "Acme", "kind": "note", "reason": "r", "revisit": 7 } ] }""", Ct);
        try
        {
            var (code, _, err) = TestCli.Run("import", "decisions", "--file", file, "--connection", fixture.ConnectionString);
            Assert.Equal(1, code);
            Assert.Contains("decisions[0]: 'revisit'", err);
            Assert.Equal(0, await CountAsync());
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Names_only_the_unique_index_treats_as_equal_are_a_validation_error_and_write_nothing()
    {
        // SQL Server's collation treats "maersk" and the same name spelled with the ae ligature as equal; the in-memory comparer does not.
        await ResetAsync();
        var result = await RunAsync("""
            { "decisions": [
              { "scope": "company", "company": "Good Co", "kind": "note", "reason": "ok" },
              { "scope": "company", "company": "M\u00E6rsk", "kind": "exclude", "reason": "a" },
              { "scope": "company", "company": "Maersk", "kind": "exclude", "reason": "b" }
            ] }
            """);
        Assert.Equal(0, result.Added);
        var error = Assert.Single(result.Errors);
        Assert.Contains("unique index", error);
        Assert.Contains("nothing was written", error);
        Assert.Equal(0, await CountAsync());
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Unknown_top_level_member_is_an_error()
    {
        await ResetAsync();
        var result = await RunAsync("""{ "decisions": [ { "scope": "company", "company": "Acme", "kind": "note", "reason": "r" } ], "extra": 1 }""");
        var error = Assert.Single(result.Errors);
        Assert.Contains("'extra'", error);
        Assert.Equal(0, await CountAsync());
    }
}
