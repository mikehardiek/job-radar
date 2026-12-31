using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

public sealed class RoleDecisionTests
{
    private static readonly RoleSettings Roles = RoleSettings.Default;
    private static readonly RoleAnswer Sales = new("sales_or_presales", "little", "high", "drive revenue");
    private static readonly RoleVerifierAnswer VerifierNo = new("no", "mostly customer calls");
    private static readonly RoleVerifierAnswer VerifierYes = new("yes", "build the platform");

    private static RoleOutcome Decide(
        RoleAnswer? role = null,
        bool roleQuoteOk = true,
        bool roleExhausted = false,
        RoleVerifierAnswer? verifier = null,
        bool verifierQuoteOk = true,
        bool verifierExhausted = false,
        RoleSettings? roles = null,
        bool live = true) =>
        RoleDecision.Decide(role, roleQuoteOk, roleExhausted, verifier, verifierQuoteOk, verifierExhausted, roles ?? Roles, live);

    [Fact]
    public void Missing_role_answer_needs_role_check()
    {
        var outcome = Decide(role: null);
        Assert.Equal(RoleOutcomeKind.NeedsRoleCheck, outcome.Kind);
        Assert.Null(outcome.Reason);
        Assert.Null(outcome.Flag);
    }

    [Fact]
    public void Exhausted_role_check_flags_not_checked()
    {
        var outcome = Decide(role: null, roleExhausted: true);
        Assert.Equal(RoleOutcomeKind.FlaggedUnsure, outcome.Kind);
        Assert.Null(outcome.Reason);
        Assert.Equal("role not checked, read it", outcome.Flag);
    }

    [Fact]
    public void Family_not_in_remove_list_passes()
    {
        var outcome = Decide(role: new RoleAnswer("backend_fullstack_frontend", "most", "high", "q"));
        Assert.Equal(RoleOutcomeKind.Pass, outcome.Kind);
        Assert.Null(outcome.Reason);
        Assert.Null(outcome.Flag);
    }

    [Fact]
    public void Other_family_passes()
    {
        var outcome = Decide(role: new RoleAnswer("other", "unknown", "low", "q"));
        Assert.Equal(RoleOutcomeKind.Pass, outcome.Kind);
    }

    [Fact]
    public void Forward_deployed_passes_under_sample_remove()
    {
        var outcome = Decide(role: new RoleAnswer("forward_deployed_or_customer_engineering", "most", "high", "q"),
            roles: RoleSettings.Default);
        Assert.Equal(RoleOutcomeKind.Pass, outcome.Kind);
    }

    [Fact]
    public void Listed_family_with_unverified_role_quote_is_flagged_unsure()
    {
        var outcome = Decide(role: Sales, roleQuoteOk: false, verifier: VerifierNo);
        Assert.Equal(RoleOutcomeKind.FlaggedUnsure, outcome.Kind);
        Assert.Equal("role unsure, read it", outcome.Flag);
    }

    [Fact]
    public void Candidate_without_verifier_and_exhausted_is_flagged_unsure()
    {
        var outcome = Decide(role: Sales, verifier: null, verifierExhausted: true);
        Assert.Equal(RoleOutcomeKind.FlaggedUnsure, outcome.Kind);
        Assert.Equal("role unsure, read it", outcome.Flag);
    }

    [Fact]
    public void Candidate_without_verifier_needs_verifier()
    {
        var outcome = Decide(role: Sales, verifier: null, verifierExhausted: false);
        Assert.Equal(RoleOutcomeKind.NeedsVerifier, outcome.Kind);
        Assert.Null(outcome.Reason);
        Assert.Null(outcome.Flag);
    }

    [Fact]
    public void Sales_application_engineer_is_would_remove_in_shadow()
    {
        var outcome = Decide(role: Sales, verifier: VerifierNo, verifierQuoteOk: true, live: false);
        Assert.Equal(RoleOutcomeKind.WouldRemove, outcome.Kind);
        Assert.Equal("not a software role: sales or presales", outcome.Reason);
        Assert.Equal("would remove: not a software role: sales or presales", outcome.Flag);
    }

    [Fact]
    public void Sales_application_engineer_is_removed_when_live()
    {
        var outcome = Decide(role: Sales, verifier: VerifierNo, verifierQuoteOk: true, live: true);
        Assert.Equal(RoleOutcomeKind.Removed, outcome.Kind);
        Assert.Equal("not a software role: sales or presales", outcome.Reason);
        Assert.Null(outcome.Flag);
    }

    [Fact]
    public void Verifier_no_with_unverified_quote_is_flagged_unsure()
    {
        var outcome = Decide(role: Sales, verifier: VerifierNo, verifierQuoteOk: false, live: true);
        Assert.Equal(RoleOutcomeKind.FlaggedUnsure, outcome.Kind);
        Assert.Equal("role unsure, read it", outcome.Flag);
    }

    [Fact]
    public void Distributed_systems_filed_as_architecture_with_verifier_yes_is_flagged_unsure()
    {
        var role = new RoleAnswer("solutions_or_enterprise_architecture", "most", "medium", "design distributed systems");
        var outcome = Decide(role: role, verifier: VerifierYes, roles: new RoleSettings([.. RoleFamilies.SampleRemove, "solutions_or_enterprise_architecture"]), live: true);
        Assert.Equal(RoleOutcomeKind.FlaggedUnsure, outcome.Kind);
        Assert.Equal("role unsure, read it", outcome.Flag);
    }

    [Theory]
    [InlineData("yes", "little")]
    [InlineData("unclear", "most")]
    [InlineData("unclear", "unknown")]
    public void Verifier_mostly_code_or_unclear_on_a_mostly_coding_read_is_flagged_unsure(string mostlyWritesCode, string share)
    {
        var verifier = new RoleVerifierAnswer(mostlyWritesCode, "q");
        var outcome = Decide(role: Sales with { WritesCodeShare = share }, verifier: verifier, verifierQuoteOk: true, live: true);
        Assert.Equal(RoleOutcomeKind.FlaggedUnsure, outcome.Kind);
        Assert.Equal("role unsure, read it", outcome.Flag);
    }

    [Theory]
    [InlineData("some")]
    [InlineData("little")]
    public void Verifier_unclear_on_a_some_or_little_code_read_removes(string share)
    {
        var outcome = Decide(role: Sales with { WritesCodeShare = share }, verifier: new RoleVerifierAnswer("unclear", "q"), verifierQuoteOk: true, live: true);
        Assert.Equal(RoleOutcomeKind.Removed, outcome.Kind);
    }

    [Fact]
    public void Reason_carries_no_quote_or_count()
    {
        var role = new RoleAnswer("sales_or_presales", "little", "high", "drive 42 revenue quota");
        var outcome = Decide(role: role, verifier: new RoleVerifierAnswer("no", "quote with 42 words"), live: false);
        Assert.Equal("not a software role: sales or presales", outcome.Reason);
        Assert.DoesNotContain("42", outcome.Flag);
        Assert.DoesNotContain("quote", outcome.Flag);
    }

    [Fact]
    public void Shadow_removal_outcome_is_not_removed()
    {
        var outcome = Decide(role: Sales, verifier: VerifierNo, live: false);
        Assert.NotEqual(RoleOutcomeKind.Removed, outcome.Kind);
    }

    // A removed family whose jobs write code (vendor platform development): "does it mostly write code?" cannot confirm
    // the removal, so it is decided on the role answer itself.
    private static readonly RoleSettings NoVendorCode = new([.. RoleFamilies.SampleRemove, "vendor_platform_development"]);

    [Fact]
    public void Removed_coding_family_is_removed_on_a_confident_answer_without_a_second_check()
    {
        var sharePoint = new RoleAnswer("vendor_platform_development", "most", "high", "develop SharePoint solutions");

        var outcome = Decide(role: sharePoint, verifier: null, roles: NoVendorCode);

        Assert.Equal(RoleOutcomeKind.Removed, outcome.Kind);
        Assert.Equal("not wanted: vendor platform development", outcome.Reason);
        Assert.Equal(RoleOutcomeKind.WouldRemove, Decide(role: sharePoint, roles: NoVendorCode, live: false).Kind);
        // A stored "yes, it writes code" second check does not keep it either.
        Assert.Equal(RoleOutcomeKind.Removed, Decide(role: sharePoint, verifier: VerifierYes, roles: NoVendorCode).Kind);
    }

    [Theory]
    [InlineData("low", true)]
    [InlineData("high", false)]
    [InlineData("medium", false)]
    public void Removed_coding_family_with_a_low_confidence_answer_or_unverified_quote_is_flagged_unsure(string confidence, bool quoteOk)
    {
        var answer = new RoleAnswer("vendor_platform_development", "most", confidence, "develop SharePoint solutions");

        var outcome = Decide(role: answer, roleQuoteOk: quoteOk, roles: NoVendorCode);

        Assert.Equal(RoleOutcomeKind.FlaggedUnsure, outcome.Kind);
    }

    [Fact]
    public void Coding_family_not_in_the_remove_list_still_passes()
        => Assert.Equal(RoleOutcomeKind.Pass, Decide(role: new RoleAnswer("vendor_platform_development", "most", "high", "q")).Kind);
}
