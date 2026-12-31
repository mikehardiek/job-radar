using JobRadar.Core.Ingest;

namespace JobRadar.Tests.Ingest;

public class WorkplaceMapperTests
{
    private static Workplace Map(string ats, string? column, bool? isRemote, string? raw)
        => WorkplaceMapper.Map(ats, column, isRemote, TolerantJson.TryParse(raw));

    [Fact]
    public void Column_wins_whatever_is_remote_says()
    {
        Assert.Equal(Workplace.Hybrid, Map("ashby", "hybrid", true, """{"workplace_type":"Hybrid"}"""));
        Assert.Equal(Workplace.Hybrid, Map("lever", "hybrid", null, null));
        Assert.Equal(Workplace.Onsite, Map("smartrecruiters", "onsite", false, null));
        Assert.Equal(Workplace.Remote, Map("ashby", "remote", true, null));
    }

    [Theory]
    [InlineData("Office Worker (NOT Remote)", Workplace.Onsite)]
    [InlineData("Remote: No", Workplace.Onsite)]
    [InlineData("Non-Remote", Workplace.Onsite)]
    [InlineData("Partially Remote", Workplace.Hybrid)]
    [InlineData("Hybrid Working", Workplace.Hybrid)]
    [InlineData("Flex", Workplace.Hybrid)]
    [InlineData("Remote", Workplace.Remote)]
    [InlineData("On-Site (5 days)", Workplace.Onsite)]
    [InlineData("In-Person", Workplace.Onsite)]
    [InlineData("Field", Workplace.Onsite)]
    [InlineData("#LI-Onsite", Workplace.Onsite)]
    [InlineData("No", Workplace.Unknown)]
    [InlineData("Home Office", Workplace.Remote)]
    [InlineData("Home-Office", Workplace.Remote)]
    [InlineData("Mobile Office", Workplace.Remote)]
    [InlineData("Virtual Office", Workplace.Remote)]
    [InlineData("Telecommute - Home Office", Workplace.Remote)]
    [InlineData("Work from Home (Office optional)", Workplace.Remote)]
    [InlineData("Home Based - Field", Workplace.Remote)]
    [InlineData("Remote: North America", Workplace.Remote)]
    [InlineData("No remote restrictions", Workplace.Remote)]
    [InlineData("Non Remote", Workplace.Onsite)]
    [InlineData("Remote - No", Workplace.Onsite)]
    [InlineData("No Remote Work", Workplace.Onsite)]
    // Home-or-office is hybrid; "remote: no" only at the end of the value.
    [InlineData("Home or Office", Workplace.Hybrid)]
    [InlineData("Home/Office", Workplace.Hybrid)]
    [InlineData("Office or Home", Workplace.Hybrid)]
    [InlineData("Office / Home", Workplace.Hybrid)]
    [InlineData("Remote - No Relocation", Workplace.Remote)]
    [InlineData("Remote: No Relocation Assistance", Workplace.Remote)]
    [InlineData("Remote - No ", Workplace.Onsite)]
    public void Workday_remote_type(string remoteType, Workplace expected)
    {
        var raw = $$"""{"remoteType":"{{remoteType}}","startDate":"2026-11-19"}""";
        // Workday's is_remote is unreliable (TRUE for "NOT Remote"), so it never decides.
        Assert.Equal(expected, Map("workday", null, true, raw));
    }

    [Fact]
    public void Workday_without_remote_type_is_unknown_even_when_is_remote()
        => Assert.Equal(Workplace.Unknown, Map("workday", null, true, """{"startDate":"2026-11-19"}"""));

    [Fact]
    public void Greenhouse_metadata()
    {
        Assert.Equal(Workplace.Remote, Map("greenhouse", null, null,
            """{"metadata":[{"id":1,"name":"Remote","value":true,"value_type":"yes_no"}]}"""));
        Assert.Equal(Workplace.Onsite, Map("greenhouse", null, null,
            """{"metadata":[{"id":2,"name":"Workplace Type","value":["Onsite"],"value_type":"multi_select"}]}"""));
        Assert.Equal(Workplace.Onsite, Map("greenhouse", null, null,
            """{"metadata":[{"name":"Remote","value":"In-office"}]}"""));
        Assert.Equal(Workplace.Unknown, Map("greenhouse", null, null,
            """{"metadata":[{"name":"Remote","value":false}]}"""));
        Assert.Equal(Workplace.Hybrid, Map("greenhouse", null, null,
            """{"metadata":[{"name":"Work Type","value":"Remote"},{"name":"Location Type","value":"Hybrid"}]}"""));
        Assert.Equal(Workplace.Unknown, Map("greenhouse", null, null,
            """{"metadata":[{"name":"Department","value":"Remote Sensing"}]}"""));
        Assert.Equal(Workplace.Unknown, Map("greenhouse", null, null,
            """{"metadata":[{"name":"Workplace","value":"Remote"},{"name":"Location Type","value":"On-site"}]}"""));
        Assert.Equal(Workplace.Onsite, Map("greenhouse", null, null,
            """{"metadata":[{"name":"Remote","value":"Not Remote"}]}"""));
        Assert.Equal(Workplace.Onsite, Map("greenhouse", null, null,
            """{"metadata":[{"name":"Workplace Type","value":"Non-remote"}]}"""));
        Assert.Equal(Workplace.Hybrid, Map("greenhouse", null, null,
            """{"metadata":[{"name":"Workplace Type","value":"Hybrid, not remote"}]}"""));
    }

    [Fact]
    public void Truncated_raw_is_unknown()
    {
        var truncated = """{"metadata":[{"name":"Remote","value":true},{"name":"Salary","value":"x""" + new string('y', 4900);
        Assert.Null(TolerantJson.TryParse(truncated));
        Assert.Equal(Workplace.Unknown, Map("greenhouse", null, null, truncated));
        Assert.Equal(Workplace.Unknown, Map("workday", null, true, """{"remoteType":"Remo"""));
    }

    [Fact]
    public void Workable_uses_is_remote_true_only()
    {
        Assert.Equal(Workplace.Remote, Map("workable", null, true, """{"website":"https://example.com"}"""));
        Assert.Equal(Workplace.Unknown, Map("workable", null, false, null));
        Assert.Equal(Workplace.Unknown, Map("rippling", null, true, null));
    }
}

public class IngestFilterTests
{
    private static readonly IngestFilter Filter = new(["engineer", "developer", "programmer", "architect", "technical staff"]);

    internal static StapplyRow Row(string title = "Software Engineer", string? countryIso = null, string? location = null,
        IReadOnlyList<string?>? countries = null)
        => new("ashby", "id-1", "example co", "https://jobs.ashbyhq.com/example%20co/1", null, "Example Co", title,
            location, countryIso, [], countries ?? [], Workplace.Unknown, null, null, null, false, null, null,
            null, null, null, null, null, null, 0);

    private static string? Dropped(StapplyRow r) => Filter.Passes(r, out var by) ? null : by;

    [Fact]
    public void Non_us_code_with_us_location_entry_is_kept()
        => Assert.Null(Dropped(Row(countryIso: "DE", countries: ["DE", "US"])));

    [Fact]
    public void Non_us_code_with_us_text_is_kept()
        => Assert.Null(Dropped(Row(countryIso: "DE", location: "Canada - Remote; United States - Remote")));

    [Fact]
    public void Non_us_only_is_dropped_by_country()
    {
        Assert.Equal("country", Dropped(Row(countryIso: "IN", location: "Pune, India", countries: ["IN"])));
        Assert.Equal("country", Dropped(Row(countryIso: "IN")));
    }

    [Fact]
    public void Title_without_a_term_is_dropped_by_title()
        => Assert.Equal("title", Dropped(Row(title: "Account Executive", countryIso: "US")));

    [Theory]
    [InlineData(null)]
    [InlineData("US")]
    [InlineData("PR")]
    [InlineData("GU")]
    public void Empty_us_and_territory_codes_pass(string? code)
        => Assert.Null(Dropped(Row(countryIso: code)));

    [Theory]
    [InlineData("Remote")]
    [InlineData("  remote ")]
    [InlineData("North America")]
    [InlineData("Toronto or U.S. remote")]
    [InlineData("Americas")]
    public void Us_location_text_rescues_a_non_us_code(string location)
        => Assert.Null(Dropped(Row(countryIso: "CA", location: location)));

    [Fact]
    public void Remote_with_more_words_does_not_rescue()
        => Assert.Equal("country", Dropped(Row(countryIso: "CA", location: "Remote, Canada")));

    [Fact]
    public void Title_terms_are_case_insensitive_substrings()
    {
        Assert.Null(Dropped(Row(title: "SENIOR DEVELOPER")));
        Assert.Null(Dropped(Row(title: "Member of Technical Staff")));
        Assert.Null(Dropped(Row(title: "Gadget Architecture Lead")));
    }
}
