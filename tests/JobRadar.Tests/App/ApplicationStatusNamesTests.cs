using JobRadar.App.Applications;
using JobRadar.Data.Entities;

namespace JobRadar.Tests.App;

public sealed class ApplicationStatusNamesTests
{
    [Theory]
    [InlineData("Interviewing", ApplicationStatus.Interviewing)]
    [InlineData("no response", ApplicationStatus.NoResponse)]
    [InlineData("No-Response", ApplicationStatus.NoResponse)]
    [InlineData("JOB_FILLED", ApplicationStatus.JobFilled)]
    [InlineData("lead", ApplicationStatus.Lead)]
    public void TryParse_accepts_case_and_separator_variants(string text, ApplicationStatus expected)
    {
        Assert.True(ApplicationStatusNames.TryParse(text, out var status));
        Assert.Equal(expected, status);
    }

    [Theory]
    [InlineData("interested")]
    [InlineData("")]
    [InlineData(null)]
    public void TryParse_refuses_unknown(string? text) => Assert.False(ApplicationStatusNames.TryParse(text, out _));

    [Fact]
    public void Lead_is_written_lead_and_every_name_parses_back()
    {
        Assert.Equal("lead", ApplicationStatusNames.Of(ApplicationStatus.Lead));
        foreach (var s in Enum.GetValues<ApplicationStatus>())
        {
            Assert.True(ApplicationStatusNames.TryParse(ApplicationStatusNames.Of(s), out var back));
            Assert.Equal(s, back);
        }
    }

    [Fact]
    public void Not_submitted_is_written_not_submitted_and_parses_from_spaced_text()
    {
        Assert.Equal("not_submitted", ApplicationStatusNames.Of(ApplicationStatus.NotSubmitted));
        Assert.True(ApplicationStatusNames.TryParse("Not Submitted", out var status));
        Assert.Equal(ApplicationStatus.NotSubmitted, status);
    }
}
