using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;

namespace JobRadar.Tests.Profiles;

public sealed class RoleProfileTests
{
    private static string WithSections(string extra)
    {
        var json = TestProfiles.FixtureJson().TrimEnd();
        Assert.EndsWith("}", json);
        return json[..^1] + "," + extra + "}";
    }

    [Fact]
    public void Absent_sections_use_defaults()
    {
        var p = ProfileLoader.Load(TestProfiles.FixtureJson());
        Assert.Equal(RoleFamilies.SampleRemove, p.Roles.RemoveFamilies);
        Assert.Empty(p.Rules.Enabled);
    }

    [Fact]
    public void Sections_are_read()
    {
        var p = ProfileLoader.Load(WithSections("""
            "roles": { "removeFamilies": ["qa_manual"] }, "rules": { "enabled": ["role"] }
            """));
        Assert.Equal(["qa_manual"], p.Roles.RemoveFamilies);
        Assert.Contains("role", p.Rules.Enabled);
    }

    [Fact]
    public void Unknown_family_fails_with_path()
    {
        var ex = Assert.Throws<ProfileValidationException>(() =>
            ProfileLoader.Load(WithSections("""
                "roles": { "removeFamilies": ["qa_manual", "x"] }
                """)));
        Assert.Contains(ex.Errors, e => e.StartsWith("$.roles.removeFamilies[1]: unknown role family 'x'; known: "));
    }

    [Fact]
    public void Unknown_enabled_rule_fails()
    {
        var ex = Assert.Throws<ProfileValidationException>(() =>
            ProfileLoader.Load(WithSections("""
                "rules": { "enabled": ["nope"] }
                """)));
        Assert.Contains(ex.Errors, e => e.StartsWith("$.rules.enabled[0]: unknown rule 'nope'; known: role, language,", StringComparison.Ordinal));
    }

    [Fact]
    public void Sample_remove_list_is_the_generic_eight()
    {
        string[] expected =
        [
            "sales_or_presales",
            "it_admin_support",
            "security_analyst_operations",
            "analytics_bi",
            "hardware_electrical_mechanical",
            "qa_manual",
            "product_project_program",
            "non_technical",
        ];
        Assert.Equal(expected, RoleFamilies.SampleRemove);
        Assert.Equal(expected, TestProfiles.LoadSample().Roles.RemoveFamilies);
    }

    [Fact]
    public void Sample_profile_loads()
    {
        var p = TestProfiles.LoadSample();
        Assert.Equal(RoleFamilies.SampleRemove, p.Roles.RemoveFamilies);
        Assert.Empty(p.Rules.Enabled);
    }
}
