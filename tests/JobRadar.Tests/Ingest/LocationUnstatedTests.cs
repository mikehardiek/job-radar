using System.Text.Json.Nodes;
using JobRadar.Core.Ingest;
using JobRadar.Core.Profiles;
using JobRadar.Core.Screening;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using JobRadar.Tests.Data;

namespace JobRadar.Tests.Ingest;

/// <summary>
/// The <c>location_unstated</c> rule end to end: a job the prefilter kept with no location signal, whose request A read
/// found no work arrangement, is removed (enforcing) or flagged "would remove" (shadow), with no second check.
/// </summary>
public sealed class LocationUnstatedTests : ScoredWorldBase, IClassFixture<SqlFixture>
{
    public LocationUnstatedTests(SqlFixture db) : base(db)
    {
    }

    private static Profile With(bool enforcing)
    {
        var prune = Shadow.Prune with { Rules = [.. Shadow.Prune.Rules, PruneRules.LocationUnstated] };
        var enabled = new HashSet<string>(Shadow.Rules.Enabled, StringComparer.Ordinal);
        if (enforcing) enabled.Add(PruneRules.LocationUnstated);
        return Shadow with { Prune = prune, Rules = new RuleSwitches(enabled) };
    }

    private static string NoOptionsA()
    {
        var n = JsonNode.Parse(AJson())!;
        n["location_options"] = new JsonArray();
        return n.ToJsonString();
    }

    private async Task<long> UnstatedJobAsync()
    {
        var job = await AddJobAsync(location: "", workplace: Workplace.Unknown);
        await SeedAsync(job, ScreeningKinds.Role, BackendRole);
        await SeedAsync(job, ScreeningKinds.ScreenA, NoOptionsA(), Checks(), minutes: 1, fieldsHash: await FieldsHashAsync(job));
        await SeedAsync(job, ScreeningKinds.ScreenB, BJson(), Checks(), minutes: 2);
        return job;
    }

    [Fact, Trait("Category", "Integration")]
    public void Location_unknown_reads_prefilter_flags()
    {
        Assert.True(AiVerdicts.LocationUnknown("""["cannot tell: location empty"]"""));
        Assert.True(AiVerdicts.LocationUnknown("""["cannot tell: short description"]"""));
        Assert.False(AiVerdicts.LocationUnknown("""["cannot tell: location empty","cannot tell: Springfield without state"]"""));
        Assert.False(AiVerdicts.LocationUnknown("""["cannot tell: metro check timed out"]"""));
        Assert.False(AiVerdicts.LocationUnknown("""["remote unclear"]"""));
        Assert.False(AiVerdicts.LocationUnknown(null));
        Assert.False(AiVerdicts.LocationUnknown("not json"));
        // A missing text is a fetch problem, not a posting that leaves its location out.
        Assert.False(AiVerdicts.LocationUnknown("""["cannot tell: empty description"]"""));
        Assert.False(AiVerdicts.LocationUnknown("""["cannot tell: description fetch failed"]"""));
        Assert.False(AiVerdicts.LocationUnknown("""["cannot tell: no description yet"]"""));
        Assert.True(AiVerdicts.LocationUnknown("""["cannot tell: empty description","cannot tell: location empty"]"""));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_given_up_description_is_not_screened()
    {
        var job = await AddJobAsync();
        await SeedScreenedAsync(job);
        await ExecAsync($"UPDATE JobDescriptions SET FetchFailures = {DescriptionFetchSet.MaxFetchFailures} WHERE JobId = {job}");

        await RunAsync(Shadow, Now);

        var v = await VerdictAsync(job);
        Assert.Null(v.Score);
        Assert.Null(v.OverrideState);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Enforcing_removes_a_job_whose_location_is_never_stated()
    {
        var job = await UnstatedJobAsync();
        var stated = await AddJobAsync(location: "", workplace: Workplace.Unknown);
        await SeedScreenedAsync(stated);

        await RunAsync(With(enforcing: true), Now);

        var v = await VerdictAsync(job);
        Assert.Equal(VerdictValues.StateRemoved, v.State);
        Assert.Equal((PruneRules.LocationUnstated, "location not stated"), (v.RemovedBy, v.RemovedReason));
        Assert.NotEqual(VerdictValues.StateRemoved, (await VerdictAsync(stated)).State);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Shadow_flags_would_remove()
    {
        var job = await UnstatedJobAsync();

        await RunAsync(With(enforcing: false), Now);

        var v = await VerdictAsync(job);
        Assert.Equal(VerdictValues.StateFlagged, v.State);
        Assert.Contains("would remove: location not stated", v.OverrideFlagsJson!, StringComparison.Ordinal);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_job_with_a_location_signal_is_kept()
    {
        var job = await AddJobAsync();
        await SeedAsync(job, ScreeningKinds.Role, BackendRole);
        await SeedAsync(job, ScreeningKinds.ScreenA, NoOptionsA(), Checks(), minutes: 1, fieldsHash: await FieldsHashAsync(job));
        await SeedAsync(job, ScreeningKinds.ScreenB, BJson(), Checks(), minutes: 2);

        await RunAsync(With(enforcing: true), Now);

        Assert.Equal(VerdictValues.StateKept, (await VerdictAsync(job)).State);
    }
}
