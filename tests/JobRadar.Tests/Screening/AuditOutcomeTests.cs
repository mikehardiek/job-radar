using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;

namespace JobRadar.Tests.Screening;

public sealed class AuditOutcomeTests
{
    private static readonly RoleOutcome Pass = new(RoleOutcomeKind.Pass, null, null);
    private static readonly RoleOutcome Removed = new(RoleOutcomeKind.Removed, "not a software role: sales or presales", null);
    private static readonly RoleOutcome WouldRemove = new(RoleOutcomeKind.WouldRemove, "not a software role: sales or presales", "would remove");
    private static readonly RoleOutcome Waiting = new(RoleOutcomeKind.NeedsVerifier, null, null);
    private static readonly FactsOutcome Read = new(FactKindState.Read, FactKindState.Read, [], []);
    private static readonly FactsOutcome Unread = new(FactKindState.Read, FactKindState.Missing, [], []);

    private static readonly PruneSettings LocationAndSalary = PruneSettings.Default with { Rules = [PruneRules.Location, PruneRules.Salary] };
    private static readonly PruneSettings LanguageOnly =
        new([PruneRules.Language], new LanguageLists([new StackItem("Fortran", [])], [], []), [], []);

    private static FactsOutcome Reading(SalaryReading salary) => Read with { Salary = salary };

    private static RuleOutcome Rule(string rule, RuleOutcomeKind kind) => new(rule, kind, "reason", null, false);

    [Theory]
    [InlineData("title", "role")]
    [InlineData("location", "location")]
    [InlineData("remote_signal", "location")]
    [InlineData("remote_state", "location")]
    [InlineData("salary", "salary")]
    public void Each_audited_reason_maps_to_its_rule(string reason, string rule) => Assert.Equal(rule, AuditOutcome.RuleFor(reason));

    [Fact]
    public void Audited_reasons_in_round_robin_order() =>
        Assert.Equal(["title", "location", "remote_signal", "remote_state", "salary"], AuditOutcome.Reasons);

    [Fact]
    public void Role_removal_confirms_title_reason()
    {
        Assert.Equal(AuditOutcome.Confirmed, AuditOutcome.Of("title", Removed, Read, [], LanguageOnly));
        Assert.Equal(AuditOutcome.Confirmed, AuditOutcome.Of("title", WouldRemove, Unread, [], LanguageOnly));
    }

    [Fact]
    public void Rule_would_remove_confirms()
    {
        Assert.Equal(AuditOutcome.Confirmed, AuditOutcome.Of("location", Pass, Read, [Rule(PruneRules.Location, RuleOutcomeKind.WouldRemove)], LocationAndSalary));
        Assert.Equal(AuditOutcome.Confirmed, AuditOutcome.Of("title", Pass, Read, [Rule(PruneRules.Language, RuleOutcomeKind.Removed)], LanguageOnly));
    }

    [Fact]
    public void Kept_by_active_location_rule_is_wrong_for_location_reasons()
    {
        foreach (var reason in new[] { "location", "remote_signal", "remote_state" })
        {
            Assert.Equal(AuditOutcome.Wrong, AuditOutcome.Of(reason, Pass, Read, [Rule(PruneRules.Location, RuleOutcomeKind.Kept)], LocationAndSalary));
            Assert.Equal(AuditOutcome.Wrong, AuditOutcome.Of(reason, Pass, Read, [], LocationAndSalary));
        }
        Assert.Equal(AuditOutcome.Wrong, AuditOutcome.Of("title", Pass, Read, [], LanguageOnly));
    }

    [Fact]
    public void Location_reason_without_active_location_rule_is_cannot_tell()
    {
        Assert.Equal(AuditOutcome.CannotTell, AuditOutcome.Of("location", Pass, Read, [], LanguageOnly));
        Assert.Equal(AuditOutcome.CannotTell, AuditOutcome.Of("remote_state", Removed, Read, [], LanguageOnly));
    }

    [Fact]
    public void Salary_reason_without_active_salary_rule_is_cannot_tell() =>
        Assert.Equal(AuditOutcome.CannotTell, AuditOutcome.Of("salary", Pass, Read, [], LanguageOnly));

    [Fact]
    public void Pending_or_unsure_is_cannot_tell()
    {
        Assert.Equal(AuditOutcome.CannotTell, AuditOutcome.Of("location", Pass, Read, [Rule(PruneRules.Location, RuleOutcomeKind.Pending)], LocationAndSalary));
        Assert.Equal(AuditOutcome.CannotTell, AuditOutcome.Of("salary", Pass, Read, [Rule(PruneRules.Salary, RuleOutcomeKind.Unsure)], LocationAndSalary));
        Assert.Equal(AuditOutcome.CannotTell, AuditOutcome.Of("salary", Pass, Read, [Rule(PruneRules.Salary, RuleOutcomeKind.NeedsReread)], LocationAndSalary));
        Assert.Equal(AuditOutcome.CannotTell, AuditOutcome.Of("title", Waiting, Read, [], LanguageOnly));
    }

    [Fact]
    public void Facts_not_read_is_cannot_tell() =>
        Assert.Equal(AuditOutcome.CannotTell, AuditOutcome.Of("location", Pass, Unread, [], LocationAndSalary));

    [Fact]
    public void Salary_removal_below_floor_is_confirmed()
    {
        Assert.Equal(AuditOutcome.Confirmed, AuditOutcome.Of("salary", Pass, Reading(SalaryReading.Below), [], LocationAndSalary));
        Assert.Equal(AuditOutcome.Confirmed, AuditOutcome.Of("salary", Pass, Reading(SalaryReading.Above), [], LocationAndSalary));
    }

    [Fact]
    public void Salary_removal_within_range_is_wrong() =>
        Assert.Equal(AuditOutcome.Wrong, AuditOutcome.Of("salary", Pass, Reading(SalaryReading.Within), [], LocationAndSalary));

    [Fact]
    public void Salary_removal_with_no_reading_cannot_tell()
    {
        Assert.Equal(AuditOutcome.CannotTell, AuditOutcome.Of("salary", Pass, Reading(SalaryReading.None), [], LocationAndSalary));
        Assert.Equal(AuditOutcome.CannotTell, AuditOutcome.Of("salary", Pass, Read, [], LocationAndSalary));
    }

    [Fact]
    public void Salary_removal_role_removed_is_confirmed() =>
        Assert.Equal(AuditOutcome.Confirmed, AuditOutcome.Of("salary", Removed, Reading(SalaryReading.Within), [], LocationAndSalary));

    [Fact]
    public void Salary_removal_another_rule_removing_is_confirmed() =>
        Assert.Equal(AuditOutcome.Confirmed,
            AuditOutcome.Of("salary", Pass, Reading(SalaryReading.Within), [Rule(PruneRules.Location, RuleOutcomeKind.Removed)], LocationAndSalary));

    [Fact]
    public void Salary_removal_within_with_another_rule_pending_cannot_tell() =>
        Assert.Equal(AuditOutcome.CannotTell,
            AuditOutcome.Of("salary", Pass, Reading(SalaryReading.Within), [Rule(PruneRules.Location, RuleOutcomeKind.Pending)], LocationAndSalary));

    [Fact]
    public void Salary_reason_ignored_when_rule_not_in_prune_rules() =>
        Assert.Equal(AuditOutcome.CannotTell, AuditOutcome.Of("salary", Pass, Reading(SalaryReading.Below), [], LanguageOnly));

    [Fact]
    public void Salary_reading_ignored_for_other_reasons() =>
        Assert.Equal(AuditOutcome.Wrong, AuditOutcome.Of("location", Pass, Reading(SalaryReading.Below), [], LocationAndSalary));

    [Fact]
    public void Unaudited_reason_is_cannot_tell()
    {
        foreach (var reason in new[] { "decision", "dedupe", "stale_posting", "ingest_filter", "unconfirmed_gone" })
            Assert.Equal(AuditOutcome.CannotTell, AuditOutcome.Of(reason, Removed, Read, [], LocationAndSalary));
    }
}
