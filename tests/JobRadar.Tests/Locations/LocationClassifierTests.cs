using JobRadar.Core.Locations;

namespace JobRadar.Tests.Locations;

public sealed class LocationClassifierTests
{
    private static readonly string[] NoLabels = [];
    private static readonly string?[] NoCodes = [];

    public static TheoryData<string?, string?, string?[], string[], LocationClass> ClassRows => new()
    {
        // Pinned rows.
        { "Indore, MP, in", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "US, CA, Santa Clara", "", NoCodes, NoLabels, LocationClass.Us },
        { "London", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "London, UK", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "London, KY", "", NoCodes, NoLabels, LocationClass.Us },
        { "GEORGIA - VIRTUAL - GA01", "", NoCodes, NoLabels, LocationClass.Us },
        { "Bengaluru, Karnātaka, India", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "San Juan, Puerto Rico, Puerto Rico", "", NoCodes, NoLabels, LocationClass.Us },
        { "2 Locations", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "Remote", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "India", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "Singapore", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "United States", "", NoCodes, NoLabels, LocationClass.Us },
        { "Canada - Remote; Germany - Remote; United States - Remote", "DE", NoCodes, NoLabels, LocationClass.Us },
        { "Bengaluru", "", new string?[] { "IN", null }, new[] { "Bengaluru", "Austin, TX" }, LocationClass.Us },
        { "", "", new string?[] { "DE" }, NoLabels, LocationClass.NonUs },
        { "Warsaw", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "Denver, CO", "", NoCodes, NoLabels, LocationClass.Us },
        { "Toronto, ON", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "Indianapolis, IN", "", NoCodes, NoLabels, LocationClass.Us },
        { "Pune, MH, in", "", NoCodes, NoLabels, LocationClass.NonUs },
        // Additional generic rows.
        { "Austin", "", NoCodes, NoLabels, LocationClass.Us },
        { "San Francisco Bay Area", "", NoCodes, NoLabels, LocationClass.Us },
        { "US - Remote", "", NoCodes, NoLabels, LocationClass.Us },
        { "Tokyo, Japan", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "Chennai, TN, in", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "GB - London", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "IN-KA-Bengaluru", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "CAN Kanata", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "CA.ON.Ottawa", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "Paris, TX", "", NoCodes, NoLabels, LocationClass.Us },
        { "Hybrid", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { null, null, NoCodes, NoLabels, LocationClass.CannotTell },
        { "Remote, EMEA", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "Lagos, ng", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "Zürich", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "Santa Fe, New Mexico", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "Santa Fe, NM", "", NoCodes, NoLabels, LocationClass.Us },
        { "Mexico City", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "Remote", "US", NoCodes, NoLabels, LocationClass.Us },
        { "Remote", "", new string?[] { "PR" }, NoLabels, LocationClass.Us },
        { "Remote", "", new string?[] { "DE", "FR" }, NoLabels, LocationClass.NonUs },
        { "Remote", "", new string?[] { "DE", null }, NoLabels, LocationClass.CannotTell },
        { "Georgia", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "Springfield", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "Berlin; Dublin, OH", "", NoCodes, NoLabels, LocationClass.Us },
        { "Remote", "", NoCodes, new[] { "Hyderabad" }, LocationClass.NonUs },
        // Fix round 1.
        { "London", "GB", NoCodes, NoLabels, LocationClass.NonUs },
        { "London", "US", NoCodes, NoLabels, LocationClass.Us },
        { "Warsaw", "", new string?[] { "PL" }, NoLabels, LocationClass.NonUs },
        { "London", "", new string?[] { "GB", null }, NoLabels, LocationClass.CannotTell },
        { "San Jose, Costa Rica", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "San Jose", "", NoCodes, NoLabels, LocationClass.Us },
        { "Hybrid ON SITE", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "HYBRID - ON SITE", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "REMOTE - WORK ON SITE", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "Remote, ON", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "Remote", "USA", NoCodes, NoLabels, LocationClass.Us },
        { "Remote", "PRI", NoCodes, NoLabels, LocationClass.Us },
        { "Remote", "", new string?[] { "USA" }, NoLabels, LocationClass.Us },
        { "Remote", "", new string?[] { "IND" }, NoLabels, LocationClass.NonUs },
        { "Remote", "XX", NoCodes, NoLabels, LocationClass.CannotTell },
        { "Remote", "", new string?[] { "XX" }, NoLabels, LocationClass.CannotTell },
        { "NA - Remote", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "NA-Remote", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "IN - Fort Wayne", "", NoCodes, NoLabels, LocationClass.Us },
        { "IN - Pune", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "Washington, D.C.", "", NoCodes, NoLabels, LocationClass.Us },
        { "San Juan, PR", "", NoCodes, NoLabels, LocationClass.Us },
        { "AUS", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "IND", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "Pune, IND", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "Hanoi", "", NoCodes, NoLabels, LocationClass.NonUs },
        // Fix round 2.
        { "Bangalore / Boston", "", NoCodes, NoLabels, LocationClass.Us },
        { "Singapore & Austin", "", NoCodes, NoLabels, LocationClass.Us },
        { "Dublin, Ireland / Denver", "", NoCodes, NoLabels, LocationClass.Us },
        { "India, Boston", "", NoCodes, NoLabels, LocationClass.Us },
        { "Tokyo, Japan - Seattle", "", NoCodes, NoLabels, LocationClass.Us },
        { "Hybrid - Pune / Redmond", "", NoCodes, NoLabels, LocationClass.Us },
        { "Berlin, Germany or San Jose", "", NoCodes, NoLabels, LocationClass.Us },
        { "San Jose, Costa Rica", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "IND - Indianapolis", "", NoCodes, NoLabels, LocationClass.Us },
        { "IND - KA - Bengaluru", "", NoCodes, NoLabels, LocationClass.NonUs },
        { "GB - London", "", NoCodes, NoLabels, LocationClass.NonUs },
        // No full state names; a bare state name cannot tell, never NonUs.
        { "New Mexico", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "Texas", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "Austin, Texas", "", NoCodes, NoLabels, LocationClass.Us },
        { "Texas, United States", "", NoCodes, NoLabels, LocationClass.Us },
        { "Remote - New Mexico", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "Boston, New England", "", NoCodes, NoLabels, LocationClass.Us },
        { "New England", "", NoCodes, NoLabels, LocationClass.CannotTell },
        { "Washington, DC", "", NoCodes, NoLabels, LocationClass.Us },
    };

    [Fact]
    public void Places_file_has_no_state_name_list()
    {
        using var stream = typeof(LocationClassifier).Assembly.GetManifestResourceStream("JobRadar.Core.Locations.places.json")!;
        using var doc = System.Text.Json.JsonDocument.Parse(stream);
        Assert.False(doc.RootElement.TryGetProperty("usStateNames", out _));
    }

    [Theory]
    [InlineData("New Mexico", false)]
    [InlineData("New England", false)]
    [InlineData("Mexico", true)]
    [InlineData("New Zealand", true)]
    public void Names_non_us_country_ignores_new_prefixed_us_names(string text, bool expected)
        => Assert.Equal(expected, LocationClassifier.NamesNonUsCountryOrRegion(text));

    [Theory]
    [MemberData(nameof(ClassRows))]
    public void Classifies(string? location, string? iso, string?[] codes, string[] labels, LocationClass expected)
    {
        Assert.Equal(expected, LocationClassifier.Classify(location, iso, codes, labels).Class);
    }

    [Theory]
    [InlineData(null, LocationShape.Empty)]
    [InlineData("", LocationShape.Empty)]
    [InlineData("NULL", LocationShape.Empty)]
    [InlineData("2 Locations", LocationShape.CountOnly)]
    [InlineData("12 Locations", LocationShape.CountOnly)]
    [InlineData("Remote", LocationShape.RemoteOnly)]
    [InlineData("Hybrid", LocationShape.RemoteOnly)]
    [InlineData("Worldwide", LocationShape.RemoteOnly)]
    [InlineData("Global", LocationShape.RemoteOnly)]
    [InlineData("In-Office", LocationShape.RemoteOnly)]
    [InlineData("India", LocationShape.CountryOnly)]
    [InlineData("Singapore", LocationShape.CountryOnly)]
    [InlineData("United States", LocationShape.CountryOnly)]
    [InlineData("USA", LocationShape.CountryOnly)]
    [InlineData("London, UK", LocationShape.Specific)]
    [InlineData("US - Remote", LocationShape.Specific)]
    public void ShapesLocation(string? location, LocationShape expected)
    {
        Assert.Equal(expected, LocationClassifier.Classify(location, null, NoCodes, NoLabels).Shape);
    }
}
