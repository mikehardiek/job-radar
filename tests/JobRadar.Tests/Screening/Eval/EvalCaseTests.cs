using System.Text.RegularExpressions;
using JobRadar.Core.Screening;
using JobRadar.Screening.Eval;

namespace JobRadar.Tests.Screening.Eval;

public sealed class EvalCaseTests
{
    private const string Base = """{"id":"c1","title":"Platform Engineer","company":"Contoso Invented","description":"Build things.","expected":"keep"}""";

    private static string With(string extra) => Base[..^1] + "," + extra + "}";

    private static FormatException Rejected(params string[] lines) => Assert.Throws<FormatException>(() => EvalCase.Read(lines));

    [Fact]
    public void Role_eval_file_reads_unchanged()
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "role-eval-sample.jsonl"));
        var cases = EvalCase.Read(lines);
        var roleCases = JobRadar.Screening.RoleEval.ReadCases(lines);
        Assert.Equal(roleCases.Count, cases.Count);
        for (var i = 0; i < cases.Count; i++)
        {
            Assert.Equal((roleCases[i].Id, roleCases[i].Title, roleCases[i].Company, roleCases[i].Location, roleCases[i].Description, roleCases[i].Expected),
                (cases[i].Id, cases[i].Fields.Title, cases[i].Fields.Company, cases[i].Fields.Location, cases[i].Fields.Description, cases[i].Expected));
            Assert.Null(cases[i].JobId);
        }
    }

    [Fact]
    public void Sample_reads_with_every_optional_field()
    {
        var cases = EvalCase.Read(EvalFixtures.SampleLines());
        Assert.Equal(8, cases.Count);
        var c = cases.Single(x => x.Id == "syn-04");
        Assert.Equal(("remove", "language", "Fortran required, no alternative", "synthetic"), (c.Expected, c.Rule, c.Fact, c.Source));
        Assert.Equal("Remote, US", c.Fields.Location);
    }

    [Fact]
    public void Ats_fields_fill_posting_fields()
    {
        var c = Assert.Single(EvalCase.Read([With("""
            "jobId":42,"ats":{"labels":["Remote"],"workdayLocations":["Example City"],"workdayRemoteType":"Hybrid","workplace":"Hybrid",
            "salaryMin":90000,"salaryMax":120000,"salaryCurrency":"USD","salaryPeriod":"year","salarySummary":"90k to 120k"}
            """.Replace("\n", "", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal))]));
        var f = c.Fields;
        Assert.Equal(["Remote"], f.Labels);
        Assert.Equal(["Example City"], f.WorkdayLocations);
        Assert.Equal(("Hybrid", "Hybrid"), (f.WorkdayRemoteType, f.Workplace));
        Assert.Equal((90000d, 120000d, "USD", "year", "90k to 120k"), (f.SalaryMin, f.SalaryMax, f.SalaryCurrency, f.SalaryPeriod, f.SalarySummary));
        Assert.Equal(42L, c.JobId);
    }

    [Fact]
    public void Unknown_property_is_rejected_with_line()
    {
        var ex = Rejected("", Base, With("\"salary\":5"));
        Assert.Contains("line 3", ex.Message);
        Assert.Contains("salary", ex.Message);
        var ats = Rejected(With("\"ats\":{\"oops\":1}"));
        Assert.Contains("line 1", ats.Message);
        Assert.Contains("oops", ats.Message);
    }

    [Fact]
    public void Wrong_type_is_rejected_with_line()
    {
        Assert.Contains("line 1", Rejected(With("\"location\":5")).Message);
        Assert.Contains("line 1", Rejected(With("\"ats\":{\"salaryMin\":\"5\"}")).Message);
        Assert.Contains("line 1", Rejected("not json").Message);
    }

    [Fact]
    public void Duplicate_id_is_rejected()
    {
        var ex = Rejected(Base, Base);
        Assert.Contains("line 2", ex.Message);
        Assert.Contains("duplicate", ex.Message);
    }

    [Fact]
    public void Unknown_rule_is_rejected()
    {
        Assert.Contains("line 1", Rejected(With("\"rule\":\"pay_too_low\"")).Message);
        Assert.Contains("unknown rule", Rejected(Base.Replace("keep", "remove", StringComparison.Ordinal)[..^1] + ",\"rule\":\"nope\"}").Message);
    }

    [Fact]
    public void Location_and_salary_rule_names_accepted_when_known()
    {
        foreach (var rule in AiRules.All)
        {
            var c = Assert.Single(EvalCase.Read([Base.Replace("keep", "remove", StringComparison.Ordinal)[..^1] + $",\"rule\":\"{rule}\"}}"]));
            Assert.Equal(rule, c.Rule);
        }
        Assert.Contains(PruneRules.Location, AiRules.All);
        Assert.Contains(PruneRules.Salary, AiRules.All);
    }

    [Fact]
    public void Rule_is_ignored_for_a_keep_case() =>
        Assert.Null(Assert.Single(EvalCase.Read([With("\"rule\":\"language\"")])).Rule);

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("1.5")]
    [InlineData("\"7\"")]
    public void Job_id_must_be_a_positive_integer(string value)
    {
        var ex = Rejected(With($"\"jobId\":{value}"));
        Assert.Contains("jobId", ex.Message);
    }

    [Fact]
    public void Expected_must_be_keep_or_remove() =>
        Assert.Contains("expected", Rejected(Base.Replace("\"keep\"", "\"maybe\"", StringComparison.Ordinal)).Message);

    [Fact]
    public void Eval_sample_fixture_is_synthetic()
    {
        var text = File.ReadAllText(EvalFixtures.SamplePath());
        foreach (var c in EvalCase.Read(EvalFixtures.SampleLines())) Assert.Contains(c.Fields.Company, EvalFixtures.InventedCompanies);
        foreach (var n in new[] { "16" + "0000", "20" + "0000", "25" + "0000" }) Assert.DoesNotContain(n, text);
        Assert.DoesNotMatch(new Regex(@"\b\d{2,3},?\d{3}\b", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)), text);
    }
}
