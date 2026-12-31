using JobRadar.Core.Workday;

namespace JobRadar.Tests.Workday;

public class WorkdayUrlTests
{
    [Theory]
    [InlineData("https://packsize.wd108.myworkdayjobs.com/Packsize_Careers/job/Salt-Lake-City-UT/Software-Engineer_R123",
        "packsize.wd108.myworkdayjobs.com", "packsize", "Packsize_Careers", "Salt-Lake-City-UT/Software-Engineer_R123")]
    [InlineData("https://acme.wd5.myworkdayjobs.com/en-US/External/job/Remote-USA/Engineer_JR1",
        "acme.wd5.myworkdayjobs.com", "acme", "External", "Remote-USA/Engineer_JR1")]
    [InlineData("https://acme.wd5.myworkdayjobs.com/en-us/External/job/Remote-USA/Engineer_JR1",
        "acme.wd5.myworkdayjobs.com", "acme", "External", "Remote-USA/Engineer_JR1")]
    [InlineData("https://acme.wd1.myworkdayjobs.com/Careers/job/Austin-TX/Engineer_R9?source=x",
        "acme.wd1.myworkdayjobs.com", "acme", "Careers", "Austin-TX/Engineer_R9")]
    [InlineData("https://acme.wd1.myworkdayjobs.com/Careers/job/Austin-TX/Engineer_R9#top",
        "acme.wd1.myworkdayjobs.com", "acme", "Careers", "Austin-TX/Engineer_R9")]
    [InlineData("https://acme.wd1.myworkdayjobs.com/Careers/job/Austin-TX/Engineer_R9/apply",
        "acme.wd1.myworkdayjobs.com", "acme", "Careers", "Austin-TX/Engineer_R9")]
    [InlineData("https://acme.wd1.myworkdayjobs.com/en-US/Careers/job/Austin-TX/Engineer_R9/apply?source=LinkedIn",
        "acme.wd1.myworkdayjobs.com", "acme", "Careers", "Austin-TX/Engineer_R9")]
    public void Parses_the_real_shapes(string url, string host, string tenant, string site, string path)
    {
        Assert.True(WorkdayUrl.TryParse(url, out var job));
        Assert.Equal(new WorkdayJobRef(host, tenant, site, path), job);
    }

    [Theory]
    [InlineData("https://example.com/job/x")]
    [InlineData("https://acme.wd1.myworkdayjobs.com/Careers")]
    [InlineData("https://acme.wd1.myworkdayjobs.com/Careers/job/")]
    [InlineData("")]
    [InlineData("not a url")]
    public void Rejects_other_urls(string url)
        => Assert.False(WorkdayUrl.TryParse(url, out _));

    [Fact]
    public void Api_url_is_the_cxs_job_endpoint()
    {
        Assert.True(WorkdayUrl.TryParse("https://fis.wd5.myworkdayjobs.com/searchjobs/job/US-FL-JAX-347/Engineer_JR1", out var job));
        Assert.Equal("https://fis.wd5.myworkdayjobs.com/wday/cxs/fis/searchjobs/job/US-FL-JAX-347/Engineer_JR1", job.ApiUrl);
    }
}
