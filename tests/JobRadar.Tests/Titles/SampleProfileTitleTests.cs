using JobRadar.Core.Titles;

namespace JobRadar.Tests.Titles;

/// <summary>Pins the intent of the public starter profile: it removes non-software disciplines and nothing personal.</summary>
public class SampleProfileTitleTests
{
    [Theory]
    [InlineData("Bridge Engineer")]
    [InlineData("ASIC Design Engineer")]
    [InlineData("Mechanical Engineer")]
    [InlineData("Water/Wastewater Engineer")]
    [InlineData("Senior Statistical Programmer")]
    public void Non_software_disciplines_are_removed(string title)
        => Assert.Equal(TitleOutcome.Remove, TestProfiles.SampleRules().Evaluate(title, "Acme Widgets").Outcome);

    [Theory]
    [InlineData("Senior Software Engineer")]
    [InlineData("Backend Engineer")]
    [InlineData("Member of Technical Staff")]
    public void Software_titles_are_kept(string title)
        => Assert.Equal(TitleOutcome.Keep, TestProfiles.SampleRules().Evaluate(title, "Acme Widgets").Outcome);

    [Theory]
    [InlineData("Software Engineer, Electrical Engineering")]
    [InlineData("Cloud Hardware Engineer")]
    public void Software_words_rescue_a_discipline_match_to_borderline(string title)
        => Assert.Equal(TitleOutcome.Borderline, TestProfiles.SampleRules().Evaluate(title, "Acme Widgets").Outcome);
}
