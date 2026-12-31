using JobRadar.Core.Facts;

namespace JobRadar.Tests.Facts;

public class RemoteScopeDescriptionTests
{
    [Theory]
    [InlineData("This role is remote anywhere in the United States.")]
    [InlineData("We are a US-based remote team.")]
    [InlineData("Open to candidates anywhere in the US.")]
    public void Description_open_to_all_of_the_us(string text)
    {
        var s = RemoteScopeParser.FromDescription(text);
        Assert.NotNull(s);
        Assert.True(s.AnyUs);
        Assert.Empty(s.AllowedStates);
        Assert.Empty(s.ExcludedStates);
        Assert.True(s.Evidence.Length is > 0 and <= 200);
    }

    [Theory]
    [InlineData("We can currently only hire remote employees in Colorado, Texas and Washington.", "CO,TX,WA")]
    [InlineData("We can only hire remote employees in Texas.", "TX")]
    [InlineData("Remote employees must reside in one of the following states:\n- Arizona\n- Florida\n- Georgia\n\nAbout us", "AZ,FL,GA")]
    [InlineData("We hire remote employees in the following states: Texas, Florida, Washington D.C., Minnesota and Ohio.", "DC,FL,MN,OH,TX")]
    public void Description_limited_to_states(string text, string expected)
    {
        var s = RemoteScopeParser.FromDescription(text);
        Assert.NotNull(s);
        Assert.False(s.AnyUs);
        Assert.Equal(expected.Split(','), s.AllowedStates);
        Assert.Empty(s.ExcludedStates);
        Assert.True(s.Evidence.Length is > 0 and <= 200);
    }

    [Theory]
    [InlineData("Remote in the US, excluding California and New York.", "CA,NY")]
    [InlineData("We do not currently hire in the following states: Alaska, Hawaii.", "AK,HI")]
    [InlineData("Remote in the US, excluding the following states: California, New York.", "CA,NY")]
    public void Description_excludes_states(string text, string expected)
    {
        var s = RemoteScopeParser.FromDescription(text);
        Assert.NotNull(s);
        Assert.False(s.AnyUs);
        Assert.Equal(expected.Split(','), s.ExcludedStates);
        Assert.Empty(s.AllowedStates);
    }

    [Fact]
    public void Excluded_states_exclude_only_those_home_states()
    {
        var s = RemoteScopeParser.FromDescription("Remote in the US, excluding California and New York.");
        Assert.False(RemoteEligibility.Check(s, null, "MN").Excluded);
        Assert.True(RemoteEligibility.Check(s, null, "CA").Excluded);
    }

    [Theory]
    [InlineData("The following states require pay disclosure for candidates located in California, Colorado, New York and Washington.")]
    [InlineData("This range applies to all US locations except California and New York.")]
    [InlineData("Unlimited PTO, except in California.")]
    [InlineData("Remote in the US, except in limited cases.")]
    [InlineData("Our offices are in Texas and Washington.")]
    [InlineData("Experience with Washington state agencies a plus.")]
    [InlineData("")]
    public void Cannot_tell_is_null(string text)
        => Assert.Null(RemoteScopeParser.FromDescription(text));

    // Beyond the brief's table: a company's own location is not a hiring limit, a city with its state is a place,
    // and a sentence wrapped onto a new line still carries its negation.
    [Theory]
    [InlineData("We are a software company based in Texas.")]
    [InlineData("Employees must be located in Washington, DC.")]
    [InlineData("We can only hire in Texas, Ohio & Utah.")]
    public void Unclear_extensions_are_null(string text)
        => Assert.Null(RemoteScopeParser.FromDescription(text));

    // A sentence that only describes where people are, without a restrictive cue, is not a hiring limit.
    [Theory]
    [InlineData("Our employees are located in Texas, California and Colorado.")]
    [InlineData("This role is remote. You will report to a manager based in Texas.")]
    [InlineData("You'll join a team based in Ohio and Michigan.")]
    [InlineData("Our team members live in Texas, California and around the world.")]
    [InlineData("We have people living in Florida and Georgia.")]
    [InlineData("We are hiring in Texas!")]
    // The restrictive cue must be chained directly to the verb, not elsewhere in the sentence.
    [InlineData("You can work from anywhere; we are based in Texas.")]
    [InlineData("Candidates must be eligible to work in the US; our offices are based in Texas and Ohio.")]
    [InlineData("You must be authorized to work in the US; our team is based in Texas and Ohio.")]
    [InlineData("Candidates must have 5 years of experience; our team is located in Texas and Colorado.")]
    [InlineData("This role requires you to travel; our HQ is based in Texas.")]
    [InlineData("You can grow your career with our team based in Texas.")]
    [InlineData("We are the only company hiring in Texas and Ohio.")]
    [InlineData("Candidates must be US citizens and we hire in Texas and Ohio.")]
    [InlineData("You will need to work with clients located in Texas and Ohio.")]
    [InlineData("You must be comfortable supporting customers based in Texas and Ohio.")]
    [InlineData("We won't sponsor visas; must reside in Texas.")]
    [InlineData("We hire in Texas, Ohio & Utah.")]
    public void Descriptive_sentences_are_null(string text)
        => Assert.Null(RemoteScopeParser.FromDescription(text));

    // A state name followed by a capitalized word names a city or metro, not the state.
    [Theory]
    [InlineData("This role is fully remote. Candidates located in New York City will be expected in the office quarterly.")]
    [InlineData("Candidates must be located in New York City.")]
    public void A_state_name_starting_a_place_name_is_null(string text)
        => Assert.Null(RemoteScopeParser.FromDescription(text));

    // A negation chained to the verb, contracted or not, excludes the list.
    [Theory]
    [InlineData("We don't hire in California or New York.", "CA,NY")]
    [InlineData("We can't hire in California.", "CA")]
    [InlineData("We currently don't hire remote employees in California or New York.", "CA,NY")]
    [InlineData("You must not be located in Texas.", "TX")]
    [InlineData("Unfortunately we are unable to hire in California or New York.", "CA,NY")]
    [InlineData("We do not currently hire in the following states: Alaska, Hawaii.", "AK,HI")]
    [InlineData("We don't hire in California, but you can work from anywhere else in the US.", "CA")]
    public void A_chained_negation_excludes(string text, string expected)
    {
        var s = RemoteScopeParser.FromDescription(text);
        Assert.NotNull(s);
        Assert.Equal(expected.Split(','), s.ExcludedStates);
        Assert.Empty(s.AllowedStates);
    }

    // An open-ended list ("Texas or willing to relocate") and a conditional or relative negation
    // ("even if you are not", "who are not") cannot be read.
    [Theory]
    [InlineData("Candidates must be located in Texas, Ohio, or anywhere in the Central time zone.")]
    [InlineData("Applicants must be located in Texas or willing to relocate.")]
    [InlineData("Candidates must be located in Texas, Ohio or a neighboring state.")]
    [InlineData("Even if you are not located in Ohio, you are welcome to apply.")]
    [InlineData("Candidates who are not based in Ohio are encouraged to apply.")]
    [InlineData("You must be based in Texas, Ohio, Florida, etc.")]
    [InlineData("You must be based in Texas, Ohio, Florida, etc. Benefits are listed below.")]
    [InlineData("You must be based in Texas, Ohio, Florida etc.")]
    [InlineData("You must be based in Texas, Ohio, Florida and more.")]
    [InlineData("You must be based in Texas, Ohio, Florida and others.")]
    [InlineData("You must be based in Texas, Ohio, Florida, and other states.")]
    [InlineData("You must be based in Texas, Ohio, Florida, among others.")]
    [InlineData("You must be based in Texas, Ohio, Florida and so on.")]
    public void Open_lists_and_conditional_negations_are_null(string text)
        => Assert.Null(RemoteScopeParser.FromDescription(text));

    // A negation excludes only with a named subject right before it ("we do not", "you must not"); a welcoming
    // negation about the reader ("not based in Ohio ... encouraged to apply") cannot be read.
    [Theory]
    [InlineData("Candidates not based in Ohio are encouraged to apply.")]
    [InlineData("Applicants not located in Ohio may still apply.")]
    [InlineData("Even when you are not located in Ohio, you are welcome to apply.")]
    [InlineData("In case you don't live in Ohio, you can still apply.")]
    [InlineData("If, for example, you are not located in Ohio, you may still apply.")]
    [InlineData("Candidates who, at the time of hire, are not based in Ohio are encouraged to apply.")]
    [InlineData("Don't reside in Ohio? You can still apply.")]
    // A negated limiter ("don't hire only in Texas") widens the scope rather than excluding the state.
    [InlineData("We don't hire exclusively in Texas; remote employees anywhere in the US are welcome.")]
    [InlineData("We do not hire only in Texas; candidates from any state may apply.")]
    [InlineData("We don't hire in Texas only; candidates from any state may apply.")]
    [InlineData("Candidates whom we cannot hire in Ohio may still join as contractors.")]
    public void Welcoming_negations_are_null(string text)
        => Assert.Null(RemoteScopeParser.FromDescription(text));

    // A negation away from the verb says nothing about the list, so the sentence cannot be read.
    [Fact]
    public void A_negation_elsewhere_in_the_sentence_is_null()
        => Assert.Null(RemoteScopeParser.FromDescription("Applicants must reside in Texas and we are not able to sponsor visas."));

    [Fact]
    public void Every_state_name_is_recognized()
    {
        foreach (var code in Core.Locations.UsStates.Codes)
        {
            var s = RemoteScopeParser.FromDescription($"Candidates must reside in {Core.Locations.UsStates.Name(code)}.");
            Assert.NotNull(s);
            Assert.Equal([code], s.AllowedStates);

            var pair = code == "AK" ? "AL" : "AK";
            var byCode = RemoteScopeParser.FromDescription($"Candidates must reside in {code} or {pair}.");
            Assert.NotNull(byCode);
            Assert.Contains(code, byCode.AllowedStates);
        }
    }

    [Fact]
    public void A_wrapped_line_keeps_its_negation()
    {
        var s = RemoteScopeParser.FromDescription("We are unable to employ people who\nreside in Texas.");
        Assert.NotNull(s);
        Assert.Equal(["TX"], s.ExcludedStates);
        Assert.Empty(s.AllowedStates);
    }

    [Fact]
    public void A_serial_comma_list_is_read_whole()
    {
        var s = RemoteScopeParser.FromDescription("We can only hire in Colorado, Texas, and Washington.");
        Assert.NotNull(s);
        Assert.Equal(["CO", "TX", "WA"], s.AllowedStates);
    }

    [Fact]
    public void Description_any_us_beats_a_one_state_location()
        => Assert.False(RemoteEligibility.Check(
            RemoteScopeParser.FromDescription("This role is remote anywhere in the United States."),
            RemoteScopeParser.FromLocations("Remote - TX", []),
            "MN").Excluded);
}
