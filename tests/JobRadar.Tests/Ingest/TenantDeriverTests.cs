using DuckDB.NET.Data;
using JobRadar.Core.Ingest;

namespace JobRadar.Tests.Ingest;

public class TenantDeriverTests
{
    internal static readonly IReadOnlyDictionary<string, string> NameMap = TenantDeriver.BuildGreenhouseNameMap(
    [
        new("greenhouse", "examplecareers", "Example Robotics", "ok"),
        new("greenhouse", "twinboard-a", "Twin Boards Inc", "ok"),
        new("greenhouse", "twinboard-b", "Twin Boards Inc", "ok"),
        new("lever", "otherboard", "Lever Only Co", "ok"),
    ]);

    /// <summary>One row per known URL shape, with synthetic slugs.</summary>
    internal static readonly (string Ats, string Url, string? Company, string? Expected)[] ShapeRows =
    [
        ("greenhouse", "https://job-boards.greenhouse.io/acmewidgets/jobs/5000000001", "Acme Widgets", "acmewidgets"),
        ("greenhouse", "https://job-boards.eu.greenhouse.io/acmeeurope/jobs/5000000002", "Acme Europe", "acmeeurope"),
        ("greenhouse", "https://boards.greenhouse.io/acmeboards/jobs/5000000003?gh_jid=5000000003", "Acme", "acmeboards"),
        ("greenhouse", "https://job-boards.greenhouse.io/AcmeMixed/jobs/5000000004?gh_jid=", "Acme", "acmemixed"),
        ("greenhouse", "https://boards.greenhouse.io/embed/job_app?for=acmeembed&token=7000001&gh_jid=7000001", "Acme", "acmeembed"),
        ("greenhouse", "https://careers.example.com/jobs?gh_jid=1", "  Example Robotics ", "examplecareers"),
        ("greenhouse", "https://careers.example.org/open/job?gh_jid=2", "Twin Boards Inc", null),
        ("greenhouse", "https://careers.example.net/jobs?gh_jid=3", "Lever Only Co", null),
        ("greenhouse", "https://careers.example.net/jobs?gh_jid=4", null, null),
        ("ashby", "https://jobs.ashbyhq.com/example%20co/00000000-0000-4000-8000-000000000001", "Example Co", "example co"),
        ("ashby", "https://jobs.ashbyhq.com/example.ai/00000000-0000-4000-8000-000000000002?embed=js", "Example AI", "example.ai"),
        ("ashby", "https://jobs.ashbyhq.com/ExampleCaps/00000000-0000-4000-8000-000000000003", "Example", "examplecaps"),
        ("lever", "https://jobs.lever.co/acmelever/00000000-0000-4000-8000-000000000001", "Acme", "acmelever"),
        ("lever", "https://jobs.eu.lever.co/acmeeu/00000000-0000-4000-8000-000000000002", "Acme", "acmeeu"),
        ("workday", "https://examplecorp.wd5.myworkdayjobs.com/ExampleCareers/job/US-Denver-CO/Software-Engineer_R100001-1", "Example Corp", "examplecorp.wd5.myworkdayjobs.com/examplecareers"),
        ("workday", "https://examplecorp.wd12.myworkdayjobs.com/en-US/External/job/Software-Engineer_R100002", "Example Corp", "examplecorp.wd12.myworkdayjobs.com/external"),
        ("smartrecruiters", "https://jobs.smartrecruiters.com/ExampleGroup/100000000000001", "Example Group", "examplegroup"),
        ("workable", "https://apply.workable.com/j/0A1B2C3D4E", "Example Workable", null),
        ("rippling", "https://ats.rippling.com/example-careers/jobs/00000000-0000-4000-8000-000000000001", "Example", "example-careers"),
        ("greenhouse", "not a url", "Unknown Co", null),
        ("lever", "https://elsewhere.example.com/acme/1", "Acme", null),
        // Escapes that decode to invalid UTF-8 stay undecoded, in C# and in DuckDB (which would otherwise throw).
        ("ashby", "https://jobs.ashbyhq.com/caf%E9/00000000-0000-4000-8000-000000000011", "Example Cafe", "caf%e9"),
        ("ashby", "https://jobs.ashbyhq.com/a%20caf%E9/00000000-0000-4000-8000-000000000012", "Example Cafe", "a%20caf%e9"),
        ("ashby", "https://jobs.ashbyhq.com/cut%C3/00000000-0000-4000-8000-000000000013", "Example Cut", "cut%c3"),
        ("ashby", "https://jobs.ashbyhq.com/caf%C3%A9+co/00000000-0000-4000-8000-000000000014", "Example Cafe", "café+co"),
        // An embed URL without a leading for= is not a board slug; the name fallback applies.
        ("greenhouse", "https://boards.greenhouse.io/embed/job_app?token=1&for=acmeembed", "Example Robotics", "examplecareers"),
        ("greenhouse", "https://boards.greenhouse.io/Embed/job_app?token=1", "Example Robotics", "examplecareers"),
    ];

    public static TheoryData<string, string, string?, string?> Shapes
    {
        get
        {
            var d = new TheoryData<string, string, string?, string?>();
            foreach (var r in ShapeRows) d.Add(r.Ats, r.Url, r.Company, r.Expected);
            return d;
        }
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void Derive_each_shape(string ats, string url, string? company, string? expected)
        => Assert.Equal(expected, TenantDeriver.Derive(ats, url, company, NameMap));

    [Fact]
    public void Name_map_keeps_only_unique_greenhouse_names()
    {
        Assert.Equal("examplecareers", NameMap["example robotics"]);
        Assert.False(NameMap.ContainsKey("twin boards inc"));
        Assert.False(NameMap.ContainsKey("lever only co"));
    }

    [Theory]
    [InlineData("ashby", "Example%20Co", "example co")]
    [InlineData("ashby", "example co", "example co")]
    [InlineData("lever", "Mixed.Example", "mixed.example")]
    [InlineData("workday", "https://examplecorp.wd5.myworkdayjobs.com/ExampleCareers", "examplecorp.wd5.myworkdayjobs.com/examplecareers")]
    [InlineData("workday", "https://examplecorp.wd5.myworkdayjobs.com/en-US/ExampleCareers/", "examplecorp.wd5.myworkdayjobs.com/examplecareers")]
    [InlineData("smartrecruiters", "ExampleGroup", "examplegroup")]
    [InlineData("workable", "workable", "workable")]
    public void Status_slugs_normalize_to_derived_keys(string ats, string slug, string expected)
        => Assert.Equal(expected, TenantDeriver.NormalizeStatusSlug(ats, slug));

    [Fact]
    public void Sql_key_agrees_with_csharp_on_every_shape()
    {
        using var conn = new DuckDBConnection("Data Source=:memory:");
        conn.Open();
        foreach (var (ats, url, company, expected) in ShapeRows)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT {TenantDeriver.SqlTenantKeyExpression(ats)} FROM (SELECT ? AS url, ? AS company)";
            cmd.Parameters.Add(new DuckDBParameter(url));
            cmd.Parameters.Add(new DuckDBParameter((object?)company ?? DBNull.Value));
            var value = cmd.ExecuteScalar();
            var key = value is null or DBNull ? null : (string)value;
            Assert.Equal(expected, TenantDeriver.ResolveSqlKey(key, NameMap));
            Assert.Equal(TenantDeriver.Derive(ats, url, company, NameMap), TenantDeriver.ResolveSqlKey(key, NameMap));
        }
    }
}
