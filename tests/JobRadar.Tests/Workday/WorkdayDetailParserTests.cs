using JobRadar.Core.Ingest;
using JobRadar.Core.Workday;

namespace JobRadar.Tests.Workday;

public class WorkdayDetailParserTests
{
    [Fact]
    public void Reads_locations_remote_type_and_start_date()
    {
        var d = WorkdayDetailParser.Parse("""
            {"jobPostingInfo": {"title": "Engineer", "location": "Pune, India", "additionalLocations": ["Bangalore, India"],
             "remoteType": "Hybrid", "startDate": "2026-11-03"}, "hiringOrganization": {}}
            """);
        Assert.NotNull(d);
        Assert.Equal(["Pune, India", "Bangalore, India"], d.Locations);
        Assert.Equal("Hybrid", d.RemoteType);
        Assert.Equal(new DateOnly(2026, 11, 3), d.PostedOn);
    }

    [Fact]
    public void Missing_fields_are_empty_or_null()
    {
        var d = WorkdayDetailParser.Parse("""{"jobPostingInfo": {"title": "Engineer"}}""");
        Assert.NotNull(d);
        Assert.Empty(d.Locations);
        Assert.Null(d.RemoteType);
        Assert.Null(d.PostedOn);
    }

    [Fact]
    public void Blank_and_repeated_locations_are_dropped()
    {
        var d = WorkdayDetailParser.Parse("""
            {"jobPostingInfo": {"location": "Austin, TX", "additionalLocations": ["", "Austin, TX", 7, "Plano, TX"], "startDate": "not a date"}}
            """);
        Assert.Equal(["Austin, TX", "Plano, TX"], d!.Locations);
        Assert.Null(d.PostedOn);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"jobPostingInfo": null}""")]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("")]
    public void Without_job_posting_info_is_null(string json)
        => Assert.Null(WorkdayDetailParser.Parse(json));

    [Theory]
    [InlineData("Not Remote", Workplace.Onsite)]
    [InlineData("Partially Remote", Workplace.Hybrid)]
    [InlineData("Home or Office", Workplace.Hybrid)]
    [InlineData("Remote", Workplace.Remote)]
    public void Remote_type_maps_through_the_workday_rules(string value, Workplace expected)
        => Assert.Equal(expected, WorkplaceMapper.FromWorkdayRemoteType(value));

    [Theory]
    [InlineData("Banana")]
    [InlineData("")]
    [InlineData(null)]
    public void Unknown_remote_type_is_null(string? value)
        => Assert.Null(WorkplaceMapper.FromWorkdayRemoteType(value));
}
