using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

public sealed class FactFlagsTests
{
    private const string Quote = "a made up quote";

    private static Fact Positive(string value) => new(value, Quote, "other", "high");

    private static CheckedFacts Verified(string key) => new(FactChecks.Version, new Dictionary<string, bool> { [key] = true }, false);

    private static IReadOnlyList<string> A(ScreenAAnswer a, string key) => FactFlags.FromA(a, Verified(key), PruneSettings.Default);

    private static IReadOnlyList<string> B(ScreenBAnswer b, string key) => FactFlags.FromB(b, Verified(key), StackSettings.Default, PruneSettings.Default);

    [Fact]
    public void Neutral_answers_set_no_flags()
    {
        Assert.Empty(A(FactFixtures.NeutralA(), "travel_heavy"));
        Assert.Empty(B(FactFixtures.NeutralB(), "devrel"));
    }

    [Fact]
    public void Agency_unnamed_client_flag() =>
        Assert.Equal(["agency, client not named"],
            A(FactFixtures.NeutralA() with { EmployerType = Positive("agency_unnamed_client") }, "employer_type"));

    [Fact]
    public void Reposting_account_flag() =>
        Assert.Equal(["reposting account"],
            A(FactFixtures.NeutralA() with { EmployerType = Positive("reposting_account") }, "employer_type"));

    [Fact]
    public void Clearance_sponsored_flag() =>
        Assert.Equal(["clearance sponsored"],
            A(FactFixtures.NeutralA() with { Clearance = Positive("obtainable_sponsored") }, "clearance"));

    [Fact]
    public void Contract_or_w2_flag() =>
        Assert.Equal(["contract or W2"], A(FactFixtures.NeutralA() with { ContractOrW2 = Positive("yes") }, "contract_or_w2"));

    [Fact]
    public void Heavy_travel_flag() =>
        Assert.Equal(["heavy travel"], A(FactFixtures.NeutralA() with { TravelHeavy = Positive("yes") }, "travel_heavy"));

    [Fact]
    public void Pay_is_ote_flag() =>
        Assert.Equal(["pay is OTE"], A(FactFixtures.NeutralA() with { OteNotBase = Positive("yes") }, "ote_not_base"));

    [Fact]
    public void Staff_level_flag() =>
        Assert.Equal(["staff-level"], A(FactFixtures.NeutralA() with { SeniorityFit = Positive("staff_plus") }, "seniority_fit"));

    [Fact]
    public void Mostly_mentoring_flag() =>
        Assert.Equal(["mostly mentoring"], B(FactFixtures.NeutralB() with { MostlyMentoring = Positive("yes") }, "mostly_mentoring"));

    [Fact]
    public void Devrel_flag() =>
        Assert.Equal(["devrel"], B(FactFixtures.NeutralB() with { Devrel = Positive("yes") }, "devrel"));

    [Fact]
    public void Org_wide_scope_flag() =>
        Assert.Equal(["org-wide scope"], B(FactFixtures.NeutralB() with { StaffScope = Positive("org_wide_direction") }, "staff_scope"));

    [Fact]
    public void Unverified_positive_fact_sets_unverified_flag()
    {
        var a = FactFixtures.NeutralA() with { TravelHeavy = Positive("yes") };
        Assert.Equal(["unverified: heavy travel"], A(a, "employer_type"));
        var unchecked_ = new CheckedFacts(FactChecks.Version, new Dictionary<string, bool> { ["travel_heavy"] = false }, false);
        Assert.Equal(["unverified: heavy travel"], FactFlags.FromA(a, unchecked_, PruneSettings.Default));
        var b = FactFixtures.NeutralB() with { Devrel = new Fact("yes", null, "other", "low") };
        Assert.Equal(["unverified: devrel"], FactFlags.FromB(b, FactChecks.CheckB(b, FactFixtures.EvidenceB, false), StackSettings.Default, PruneSettings.Default));
    }

    [Fact]
    public void Agency_named_client_sets_no_flag() =>
        Assert.Empty(A(FactFixtures.NeutralA() with { EmployerType = Positive("agency_named_client") }, "employer_type"));

    [Fact]
    public void Truncated_checks_add_no_flag_here()
    {
        // The "description truncated" flag is added once by the facts outcome, never by FromA or FromB.
        var truncated = new CheckedFacts(FactChecks.Version, new Dictionary<string, bool>(), true);
        Assert.Empty(FactFlags.FromA(FactFixtures.NeutralA(), truncated, PruneSettings.Default));
        Assert.Empty(FactFlags.FromB(FactFixtures.NeutralB(), truncated, StackSettings.Default, PruneSettings.Default));
    }

    [Fact]
    public void Order_is_fixed()
    {
        var a = FactFixtures.A() with
        {
            TravelHeavy = Positive("yes"),
            SeniorityFit = Positive("staff_plus"),
            OteNotBase = Positive("yes"),
            Clearance = Positive("obtainable_sponsored"),
            ContractOrW2 = Positive("yes"),
            EmployerType = Positive("reposting_account"),
        };
        var all = new Dictionary<string, bool>
        {
            ["travel_heavy"] = true, ["seniority_fit"] = true, ["ote_not_base"] = false,
            ["clearance"] = true, ["contract_or_w2"] = true, ["employer_type"] = true,
        };
        Assert.Equal(
            ["reposting account", "clearance sponsored", "contract or W2", "heavy travel", "unverified: pay is OTE", "staff-level"],
            FactFlags.FromA(a, new CheckedFacts(FactChecks.Version, all, false), PruneSettings.Default));

        var b = FactFixtures.B();
        Assert.Equal(["mostly mentoring", "devrel", "org-wide scope"],
            FactFlags.FromB(b, FactChecks.CheckB(b, FactFixtures.EvidenceB, false), StackSettings.Default, PruneSettings.Default));
    }

    // ------------------------------------------------------------ location flag

    private static readonly Profile Fixture = TestProfiles.LoadFixture();
    private static readonly PruneSettings LocationOn = new([PruneRules.Location], new LanguageLists([], [], []), [], []);

    private static RuleContext Ctx(string? groupLocation = "ineligible") => new(Fixture.Metro, Fixture.Salary, groupLocation, "open");

    private static CheckedFacts Options(int count) =>
        new(FactChecks.Version, Enumerable.Range(0, count).ToDictionary(i => $"location_options[{i}]", _ => true), false);

    private static ScreenAAnswer Onsite(params string[] places) => FactFixtures.NeutralA() with
    {
        LocationOptions = [.. places.Select(p => new LocationOption("onsite", [p], null, [], [], $"on site in {p}"))],
    };

    [Fact]
    public void On_site_in_home_metro_flag_once()
    {
        var a = Onsite("Minneapolis, MN", "Saint Paul, MN", "Austin, TX");
        var flags = FactFlags.FromA(a, Options(3), LocationOn, Ctx(), fieldsCurrent: true);
        Assert.Equal(1, flags.Count(f => f == "on site in home metro"));
        // Any group location: the flag is about the arrangement, not a removal.
        Assert.Contains("on site in home metro", FactFlags.FromA(a, Options(3), LocationOn, Ctx("eligible"), fieldsCurrent: true));
        // Its quote must verify.
        var unverified = new CheckedFacts(FactChecks.Version, new Dictionary<string, bool> { ["location_options[0]"] = false }, false);
        Assert.DoesNotContain("on site in home metro", FactFlags.FromA(Onsite("Minneapolis, MN"), unverified, LocationOn, Ctx(), fieldsCurrent: true));
    }

    [Fact]
    public void No_home_metro_flag_when_remote_option_eligible()
    {
        var a = Onsite("Minneapolis, MN") with
        {
            LocationOptions = [new LocationOption("onsite", ["Minneapolis, MN"], null, [], [], "on site in Minneapolis"),
                new LocationOption("remote", [], "US", [], [], "or remote in the US")],
        };
        Assert.DoesNotContain("on site in home metro", FactFlags.FromA(a, Options(2), LocationOn, Ctx(), fieldsCurrent: true));
    }

    [Fact]
    public void No_location_flag_from_stale_row()
    {
        var a = Onsite("Minneapolis, MN");
        Assert.DoesNotContain("on site in home metro", FactFlags.FromA(a, Options(1), LocationOn, Ctx(), fieldsCurrent: false));
        Assert.DoesNotContain("on site in home metro", FactFlags.FromA(a, Options(1), LocationOn));
    }
}
