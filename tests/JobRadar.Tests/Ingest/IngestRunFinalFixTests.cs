using System.Text.Json;
using JobRadar.Core.Ingest;
using JobRadar.Data.Entities;
using JobRadar.Ingest;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Ingest;

/// <summary>Like-with-like us-eng check, unread sources keep their verdicts.</summary>
public sealed class IngestRunFinalFixTests : IngestRunTestBase
{
    private static async Task AddGoodRunsAsync(IngestWorld w, int total, string? bySourceJson)
    {
        await using var db = w.Db();
        for (var i = 7; i >= 1; i--)
        {
            var counts = "{\"" + GuardService.UsEngCountKey + "\":" + total
                         + (bySourceJson is null ? "" : ",\"" + GuardService.UsEngBySourceKey + "\":" + bySourceJson) + "}";
            db.Runs.Add(new RunRow
            {
                Kind = RunValues.KindNightly, Trigger = RunValues.TriggerSchedule, State = RunValues.StateSucceeded,
                StartedAt = SnapA.AddDays(-i), FinishedAt = SnapA.AddDays(-i), SnapshotGeneratedAt = SnapA.AddDays(-i - 1),
                ManifestCountsJson = "{}", SchemaVersion = "2.0", SchemaColumnsJson = "[]", SliceETagsJson = "{}",
                CountsJson = counts,
            });
        }
        await db.SaveChangesAsync(Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task I3_a_warned_large_source_on_run_8_does_not_refuse_the_run()
    {
        using var w = await WorldAsync();
        // Seven good runs: greenhouse 4 survivors, lever 2 (the base snapshot's split under the sample profile).
        await AddGoodRunsAsync(w, 6, "{\"greenhouse\":4,\"lever\":2}");

        // Run 8: greenhouse (the larger source) is listed in stale_sources, a per-source warning.
        var outcome = await RunOnAsync(w, BaseSnapshot().With(SnapA, s => s.StaleSources.Add("greenhouse")));
        Assert.Equal((0, RunValues.StateSucceeded), (outcome.ExitCode, outcome.State));

        using var counts = JsonDocument.Parse((await RunRowAsync(w, outcome.RunId!.Value)).CountsJson!);
        Assert.Equal(2, counts.RootElement.GetProperty(GuardService.UsEngCountKey).GetInt32());
        var bySource = counts.RootElement.GetProperty(GuardService.UsEngBySourceKey);
        Assert.Equal(2, bySource.GetProperty("lever").GetInt32());
        Assert.False(bySource.TryGetProperty("greenhouse", out _));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task I3_runs_without_the_per_source_key_fall_back_to_the_total()
    {
        using var w = await WorldAsync();
        await AddGoodRunsAsync(w, 6, bySourceJson: null);
        var outcome = await RunOnAsync(w, BaseSnapshot().With(SnapA, s => s.StaleSources.Add("greenhouse")));
        Assert.Equal(3, outcome.ExitCode);
        Assert.Contains("us-eng", (await RunRowAsync(w, outcome.RunId!.Value)).Error);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task I3_a_drop_within_the_same_ok_sources_still_refuses()
    {
        using var w = await WorldAsync();
        await AddGoodRunsAsync(w, 104, "{\"greenhouse\":4,\"lever\":100}");
        var outcome = await RunOnAsync(w, BaseSnapshot().With(SnapA, s => s.StaleSources.Add("greenhouse")));
        Assert.Equal(3, outcome.ExitCode);
    }

    private static async Task<int> VerdictChangesForAsync(IngestWorld w, string ats)
    {
        await using var db = w.Db();
        return await db.VerdictChanges.AsNoTracking()
            .Join(db.Jobs.AsNoTracking(), c => c.JobId, j => j.Id, (c, j) => j.AtsType)
            .CountAsync(t => t == ats, Ct);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task I4_a_source_removed_from_the_profile_keeps_its_ingest_filter_removals_and_restoring_flips_nothing()
    {
        using var w = await WorldAsync();
        var a = BaseSnapshot();
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);

        // l2 is retitled out of the ingest filter but stays in the slice: removed visibly by ingest_filter.
        var b = a.With(Snap(1), s =>
        {
            var lever = s.Slices["lever"];
            lever[lever.FindIndex(j => j.Id == "l2")] = new("l2", Title: "Account Executive", Company: "Example Lever Co", Slug: "example-lever");
        });
        Assert.Equal(0, (await RunOnAsync(w, b)).ExitCode);
        Assert.Equal("ingest_filter", (await VerdictAsync(w, "l2")).PrefilterRemovedBy);
        var leverChanges = await VerdictChangesForAsync(w, "lever");
        var l1 = await VerdictAsync(w, "l1");
        var l2 = await VerdictAsync(w, "l2");

        // Same snapshot with lever taken out of ingest.sources: lever's verdicts are left untouched.
        await w.SeedProfileAsync(ProfileWithSources("greenhouse"), Ct);
        w.Clock.Now = w.Clock.Now.AddMinutes(5);
        var c = await w.RunAsync(Ok, ct: Ct);
        Assert.Equal((0, RunValues.StateSucceeded), (c.ExitCode, c.State));
        Assert.Equal(leverChanges, await VerdictChangesForAsync(w, "lever"));
        AssertSameVerdict(l1, await VerdictAsync(w, "l1"));
        AssertSameVerdict(l2, await VerdictAsync(w, "l2"));

        // Restored: still no flips for lever's jobs.
        await w.SeedProfileAsync(ct: Ct);
        w.Clock.Now = w.Clock.Now.AddMinutes(5);
        var d = await w.RunAsync(Ok, ct: Ct);
        Assert.Equal((0, RunValues.StateSucceeded), (d.ExitCode, d.State));
        Assert.Equal(leverChanges, await VerdictChangesForAsync(w, "lever"));
        Assert.Equal("ingest_filter", (await VerdictAsync(w, "l2")).PrefilterRemovedBy);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task I4_a_source_absent_from_the_manifest_keeps_its_verdicts()
    {
        using var w = await WorldAsync();
        var a = BaseSnapshot();
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);
        var b = a.With(Snap(1), s =>
        {
            var lever = s.Slices["lever"];
            lever[lever.FindIndex(j => j.Id == "l2")] = new("l2", Title: "Account Executive", Company: "Example Lever Co", Slug: "example-lever");
        });
        Assert.Equal(0, (await RunOnAsync(w, b)).ExitCode);
        var leverChanges = await VerdictChangesForAsync(w, "lever");
        var l2 = await VerdictAsync(w, "l2");

        Assert.Equal(0, (await RunOnAsync(w, b.With(Snap(2), s => s.Slices.Remove("lever")))).ExitCode);
        Assert.Equal(leverChanges, await VerdictChangesForAsync(w, "lever"));
        AssertSameVerdict(l2, await VerdictAsync(w, "l2"));
    }

    private static void AssertSameVerdict(VerdictRow expected, VerdictRow actual)
        => Assert.Equal(
            (expected.PrefilterRemovedBy, expected.PrefilterReason, expected.UpdatedAt),
            (actual.PrefilterRemovedBy, actual.PrefilterReason, actual.UpdatedAt));

    private static string ProfileWithSources(params string[] sources)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(IngestWorld.FixtureProfileJson())!;
        node["ingest"]!["sources"] = new System.Text.Json.Nodes.JsonArray([.. sources.Select(s => (System.Text.Json.Nodes.JsonNode)System.Text.Json.Nodes.JsonValue.Create(s)!)]);
        return node.ToJsonString();
    }

    [Fact, Trait("Category", "Integration")]
    public async Task An_empty_slice_description_is_stored_as_empty_flagged_and_refetched_while_retries_last()
    {
        using var w = await WorldAsync();
        // No remote or metro signal, so the signal step looks at the description state.
        var a = BaseSnapshot().With(SnapA, s => s.Slices["lever"].Add(
            new("l3", Company: "Example Lever Co", Slug: "example-lever", Location: "Springfield", Workplace: null, Description: "")));
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);

        await using (var db = w.Db())
        {
            var id = (await JobAsync(w, "l3")).Id;
            var d = await db.JobDescriptions.AsNoTracking().SingleAsync(x => x.JobId == id, Ct);
            Assert.Equal((false, 0), (d.FetchFailed, d.Length));
        }
        var v = await VerdictAsync(w, "l3");
        Assert.Null(v.PrefilterRemovedBy);
        Assert.Contains("cannot tell: empty description", v.PrefilterFlagsJson);

        var b = await RunOnAsync(w, a.With(Snap(1)));
        Assert.Equal(0, b.ExitCode);
        using var counts = JsonDocument.Parse((await RunRowAsync(w, b.RunId!.Value)).CountsJson!);
        var descriptions = counts.RootElement.GetProperty("descriptions");
        // Retried (an empty fetch counts toward giving up after three), still empty.
        Assert.Equal((0, 1), (descriptions.GetProperty("fetched").GetInt32(), descriptions.GetProperty("empty").GetInt32()));
        Assert.Equal((0, 0), (descriptions.GetProperty("failed").GetInt32(), descriptions.GetProperty("givenUp").GetInt32()));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task M7_an_older_snapshot_is_never_processed()
    {
        using var w = await WorldAsync();
        var a = BaseSnapshot().With(Snap(1));
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);
        var lastSeen = (await JobAsync(w, "g1")).StapplyLastSeen;
        var runs = await RunCountAsync(w);
        var before = await w.DumpAsync(Ct);

        // An older snapshot is published (with one job gone); the run must not process it.
        var older = BaseSnapshot().With(SnapA, s => s.Slices["greenhouse"].RemoveAll(j => j.Id == "g2"));
        w.Publish(older);
        w.Clock.Now = Snap(1).AddHours(2);
        var outcome = await w.RunAsync(Ok, ct: Ct);

        Assert.Equal((0, RunValues.StateNoNewSnapshot, (long?)null), (outcome.ExitCode, outcome.State, outcome.RunId));
        Assert.Equal(runs, await RunCountAsync(w));
        Assert.Equal(before, await w.DumpAsync(Ct));
        Assert.Equal(lastSeen, (await JobAsync(w, "g1")).StapplyLastSeen);
        await using var db = w.Db();
        Assert.Equal(Snap(1).AddHours(2), (await db.IngestStatus.AsNoTracking().SingleAsync(Ct)).LastCheckedAt);
    }
}

public sealed class UsEngComparableTests
{
    [Fact]
    public void History_sums_only_the_sources_ok_today_and_falls_back_to_the_total_without_the_key()
    {
        int[] totals = [6, 6, 6];
        IReadOnlyDictionary<string, int>?[] bySource =
        [
            new Dictionary<string, int> { ["greenhouse"] = 4, ["lever"] = 2 },
            null,
            new Dictionary<string, int> { ["greenhouse"] = 4 },
        ];
        Assert.Equal([2, 6, 0], Guard.UsEngComparable(totals, bySource, new HashSet<string> { "lever" }));
        Assert.Equal([6, 6, 4], Guard.UsEngComparable(totals, bySource, new HashSet<string> { "lever", "greenhouse" }));
        Assert.Equal([6, 6, 6], Guard.UsEngComparable(totals, null, new HashSet<string> { "lever" }));
    }
}
