using JobRadar.Data.Entities;
using JobRadar.Ingest;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Ingest;

/// <summary>Over-length ids, held source warnings, refusals once per snapshot, and test gaps.</summary>
public sealed class IngestRunFixRoundTests : IngestRunTestBase
{
    [Fact, Trait("Category", "Integration")]
    public async Task I1_a_survivor_with_an_over_length_ats_id_is_skipped_and_listed_not_a_crash()
    {
        using var w = await WorldAsync();
        var longId = new string('x', 950);
        var outcome = await RunOnAsync(w, BaseSnapshot().With(SnapA, s => s.Slices["greenhouse"].Add(new(longId, Title: "Software Engineer IV"))));

        Assert.Equal((0, RunValues.StateSucceeded), (outcome.ExitCode, outcome.State));
        Assert.Contains("\"Column\":\"AtsId\"", (await RunRowAsync(w, outcome.RunId!.Value)).SkippedRowsJson);
        await using var db = w.Db();
        Assert.Equal(12, await db.Jobs.CountAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task I2_a_dropped_source_stays_warned_until_accepted_and_only_then_counts_misses()
    {
        using var w = await WorldAsync();
        var a = BaseSnapshot();
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);

        // lever drops 40% (100 to 60) and l2 disappears.
        var dropped = a.With(Snap(1), s =>
        {
            s.StatedRows["lever"] = 60;
            s.Slices["lever"].RemoveAll(j => j.Id == "l2");
        });
        var b = await RunOnAsync(w, dropped);
        Assert.Contains("below the reference 100", (await RunRowAsync(w, b.RunId!.Value)).SourcesWarnedJson);
        var c = await RunOnAsync(w, dropped.With(Snap(2)));
        Assert.Equal(0, c.ExitCode);
        Assert.Contains("below the reference 100", (await RunRowAsync(w, c.RunId!.Value)).SourcesWarnedJson);
        var held = await JobAsync(w, "l2");
        Assert.Equal((JobStatus.Open, 0), (held.Status, held.StapplyMisses));

        w.Clock.Now = Snap(2).AddHours(2);
        await using (var db = w.Db())
            Assert.Null(await GuardService.AcceptAsync(db, "lever", w.Clock.Now, Ct));

        var d = await RunOnAsync(w, dropped.With(Snap(3)));
        Assert.Equal(0, d.ExitCode);
        Assert.DoesNotContain("lever", (await RunRowAsync(w, d.RunId!.Value)).SourcesWarnedJson ?? "");
        Assert.Equal(1, (await JobAsync(w, "l2")).StapplyMisses);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_guard_refusal_is_recorded_once_per_snapshot_and_reason()
    {
        using var w = await WorldAsync();
        var a = BaseSnapshot();
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);

        var first = await RunOnAsync(w, a.With(Snap(1), s => s.RemovedColumns.Add("requisition_id")));
        Assert.Equal(3, first.ExitCode);
        Assert.NotNull(first.RunId);
        var runs = await RunCountAsync(w);

        w.Clock.Now = Snap(1).AddHours(3);
        var again = await w.RunAsync(Schedule, ct: Ct);
        Assert.Equal((3, RunValues.StateFailed, (long?)null), (again.ExitCode, again.State, again.RunId));
        Assert.Contains("requisition_id", again.Message);
        Assert.Equal(runs, await RunCountAsync(w));
        await using (var db = w.Db())
            Assert.Equal(w.Clock.Now, (await db.IngestStatus.AsNoTracking().SingleAsync(Ct)).LastCheckedAt);

        // The hold is for the schedule only: an on-demand run re-evaluates and records the refusal again.
        w.Clock.Now = Snap(1).AddHours(4);
        var onDemand = await w.RunAsync(Ok, ct: Ct);
        Assert.Equal(3, onDemand.ExitCode);
        Assert.NotNull(onDemand.RunId);
        Assert.Equal(runs + 1, await RunCountAsync(w));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task P6_a_us_eng_refusal_is_held_for_the_schedule_but_an_on_demand_run_after_a_fix_succeeds()
    {
        using var w = new IngestWorld(T0);
        // Too broad a title rule: every survivor of the base snapshot is removed.
        await w.SeedProfileAsync(IngestWorld.ProfileWithRemoval("too broad", @"\b(engineer|developer)\b"), Ct);
        await using (var db = w.Db())
        {
            // Seven earlier good runs with 6 survivors each (the base snapshot's count under the sample profile).
            for (var i = 7; i >= 1; i--)
            {
                db.Runs.Add(new RunRow
                {
                    Kind = RunValues.KindNightly, Trigger = RunValues.TriggerSchedule, State = RunValues.StateSucceeded,
                    StartedAt = SnapA.AddDays(-i), FinishedAt = SnapA.AddDays(-i), SnapshotGeneratedAt = SnapA.AddDays(-i - 1),
                    ManifestCountsJson = "{}", SchemaVersion = "2.0", SchemaColumnsJson = "[]", SliceETagsJson = "{}",
                    CountsJson = "{\"" + GuardService.UsEngCountKey + "\":6}",
                });
            }
            await db.SaveChangesAsync(Ct);
        }

        var refused = await RunOnAsync(w, BaseSnapshot());
        Assert.Equal(3, refused.ExitCode);
        Assert.Contains("us-eng", (await RunRowAsync(w, refused.RunId!.Value)).Error);

        await w.SeedProfileAsync(ct: Ct); // the user reverts the profile
        var runs = await RunCountAsync(w);

        w.Clock.Now = T0.AddHours(1);
        var scheduled = await w.RunAsync(Schedule, ct: Ct);
        Assert.Equal((3, (long?)null), (scheduled.ExitCode, scheduled.RunId));
        Assert.Equal(runs, await RunCountAsync(w));

        w.Clock.Now = T0.AddHours(2);
        var retried = await w.RunAsync(Ok, ct: Ct);
        Assert.Equal((0, RunValues.StateSucceeded), (retried.ExitCode, retried.State));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_us_eng_refusal_is_recorded_once_without_redoing_stage_A_and_lifts_after_accept()
    {
        using var w = await WorldAsync();
        await using (var db = w.Db())
        {
            // Seven earlier good runs with 100 survivors each: this snapshot's 6 is under half their mean.
            for (var i = 7; i >= 1; i--)
            {
                db.Runs.Add(new RunRow
                {
                    Kind = RunValues.KindNightly, Trigger = RunValues.TriggerSchedule, State = RunValues.StateSucceeded,
                    StartedAt = SnapA.AddDays(-i), FinishedAt = SnapA.AddDays(-i), SnapshotGeneratedAt = SnapA.AddDays(-i - 1),
                    ManifestCountsJson = "{}", SchemaVersion = "2.0", SchemaColumnsJson = "[]", SliceETagsJson = "{}",
                    CountsJson = "{\"" + GuardService.UsEngCountKey + "\":100}",
                });
            }
            await db.SaveChangesAsync(Ct);
        }

        var before = await w.DumpAsync(Ct);
        var first = await RunOnAsync(w, BaseSnapshot());
        Assert.Equal((3, RunValues.StateFailed), (first.ExitCode, first.State));
        Assert.Contains("us-eng", (await RunRowAsync(w, first.RunId!.Value)).Error);
        Assert.Equal(before, await w.DumpAsync(Ct));
        var runs = await RunCountAsync(w);

        var stageA = 0;
        Task Count(string stage, CancellationToken _)
        {
            if (stage == IngestRun.HookBeforeReHead) stageA++;
            return Task.CompletedTask;
        }

        w.Clock.Now = T0.AddHours(1);
        var again = await w.RunAsync(Schedule, hook: Count, ct: Ct);
        Assert.Equal((3, (long?)null), (again.ExitCode, again.RunId));
        Assert.Equal(0, stageA);
        Assert.Equal(runs, await RunCountAsync(w));

        w.Clock.Now = T0.AddHours(2);
        await using (var db = w.Db())
            Assert.Null(await GuardService.AcceptAsync(db, GuardService.AcceptUsEngTarget, w.Clock.Now, Ct));
        w.Clock.Now = T0.AddHours(3);
        var accepted = await w.RunAsync(Ok, hook: Count, ct: Ct);
        Assert.Equal((0, RunValues.StateSucceeded), (accepted.ExitCode, accepted.State));
        Assert.Equal(1, stageA);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_running_row_older_than_6_hours_is_marked_abandoned()
    {
        using var w = await WorldAsync();
        long stuck;
        await using (var db = w.Db())
        {
            var row = new RunRow
            {
                Kind = RunValues.KindNightly, Trigger = RunValues.TriggerSchedule, State = RunValues.StateRunning,
                StartedAt = T0.AddHours(-10), ManifestCountsJson = "{}", SchemaVersion = "", SchemaColumnsJson = "[]",
            };
            db.Runs.Add(row);
            await db.SaveChangesAsync(Ct);
            stuck = row.Id;
        }

        Assert.Equal(0, (await RunOnAsync(w, BaseSnapshot())).ExitCode);
        var after = await RunRowAsync(w, stuck);
        Assert.Equal((RunValues.StateFailed, IngestRun.AbandonedError), (after.State, after.Error));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task H_a_job_moved_out_of_the_US_stays_open_and_is_removed_by_the_ingest_filter()
    {
        using var w = await WorldAsync();
        var a = BaseSnapshot();
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);
        var b = a.With(Snap(1), s =>
        {
            var list = s.Slices["greenhouse"];
            list[list.FindIndex(j => j.Id == "g2")] = new("g2", Title: "Backend Engineer", Location: "Berlin, Germany", CountryIso: "DE", Workplace: "onsite");
        });
        Assert.Equal(0, (await RunOnAsync(w, b)).ExitCode);
        Assert.Equal(0, (await RunOnAsync(w, b.With(Snap(2)))).ExitCode);

        var job = await JobAsync(w, "g2");
        Assert.Equal((JobStatus.Open, 0), (job.Status, job.StapplyMisses));
        Assert.Equal("ingest_filter", (await VerdictAsync(w, "g2")).RemovedBy);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task A_manifest_that_cannot_be_read_still_updates_last_checked()
    {
        using var w = await WorldAsync();
        w.Publish(BaseSnapshot());
        File.Delete(Path.Combine(w.SourceDir, "manifest.json"));
        w.Clock.Now = T0.AddHours(5);

        var outcome = await w.RunAsync(ct: Ct);
        Assert.Equal(2, outcome.ExitCode);
        await using var db = w.Db();
        Assert.Equal(w.Clock.Now, (await db.IngestStatus.AsNoTracking().SingleAsync(Ct)).LastCheckedAt);
    }
}
