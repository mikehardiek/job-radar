using System.Text.Json;
using System.Text.RegularExpressions;
using JobRadar.Core.Text;
using JobRadar.Data.Entities;
using JobRadar.Data.Files;
using JobRadar.Ingest;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Ingest;

/// <summary>Snapshot scenarios A to N: merges, faults, absences, profile changes and refusals.</summary>
public sealed class IngestRunTests : IngestRunTestBase
{
    [Fact, Trait("Category", "Integration")]
    public async Task A_first_run_fills_jobs_and_verdicts_writes_the_archive_and_bootstraps_the_guard()
    {
        using var w = await WorldAsync();
        var outcome = await RunOnAsync(w, BaseSnapshot());

        Assert.Equal(0, outcome.ExitCode);
        Assert.Equal(RunValues.StateSucceeded, outcome.State);
        var run = await RunRowAsync(w, outcome.RunId!.Value);
        Assert.Equal(RunValues.StateSucceeded, run.State);
        Assert.Equal(RunValues.KindOnDemand, run.Kind);
        Assert.Equal(SnapA, run.SnapshotGeneratedAt);
        Assert.False(run.ArchivePending);
        Assert.NotNull(run.DataSizeMb);
        using (var counts = JsonDocument.Parse(run.CountsJson!))
        {
            Assert.Equal(6, counts.RootElement.GetProperty(GuardService.UsEngCountKey).GetInt32());
            Assert.True(counts.RootElement.TryGetProperty("grouping", out var grouping));
            Assert.True(grouping.TryGetProperty("ms", out _));
            Assert.Equal(0, grouping.GetProperty("degradedPartitions").GetInt32());
        }

        await using var db = w.Db();
        var jobs = await db.Jobs.AsNoTracking().ToListAsync(Ct);
        Assert.Equal(["g1", "g10", "g11", "g12", "g2", "g3", "g4", "g5", "g6", "g7", "l1", "l2"],
            jobs.Select(j => j.AtsId).Order(StringComparer.Ordinal));
        Assert.All(jobs, j => Assert.Equal(JobStatus.Open, j.Status));
        var verdicts = await db.Verdicts.AsNoTracking().ToListAsync(Ct);
        Assert.Equal(12, verdicts.Count);
        var removedBy = verdicts.Where(v => v.State == VerdictValues.StateRemoved).GroupBy(v => v.RemovedBy!)
            .ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(new Dictionary<string, int>
        {
            ["title"] = 1, ["remote_signal"] = 1, ["stale_posting"] = 1, ["salary"] = 1, ["location"] = 1, ["dedupe"] = 1,
        }, removedBy);

        // Descriptions only for early-step survivors (g4 title, g6 stale and g10 location get none).
        var described = await db.JobDescriptions.AsNoTracking().Join(db.Jobs, d => d.JobId, j => j.Id, (d, j) => j.AtsId).ToListAsync(Ct);
        Assert.Equal(["g1", "g11", "g12", "g2", "g3", "g5", "g7", "l1", "l2"], described.Order(StringComparer.Ordinal));

        var folder = Archive.Folder(SnapA);
        Assert.True(await w.Store.ExistsAsync($"{folder}/{Archive.RowsFile}", Ct));
        Assert.True(await w.Store.ExistsAsync($"{folder}/{Archive.TenantStatusFile}", Ct));
        Assert.True(await w.Store.ExistsAsync($"{folder}/{Archive.ManifestFile}", Ct));

        var baselines = await db.GuardBaselines.AsNoTracking().ToListAsync(Ct);
        Assert.Single(baselines, b => b.Kind == GuardBaselineKind.Schema);
        Assert.Equal(["greenhouse", "lever"],
            baselines.Where(b => b.Kind == GuardBaselineKind.Source).Select(b => b.Source!).Order(StringComparer.Ordinal));
        Assert.All(baselines.Where(b => b.Kind == GuardBaselineKind.Source), b => Assert.Equal(100, b.RowCount));

        var status = await db.IngestStatus.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(T0, status.LastCheckedAt);
        Assert.Equal(SnapA, status.LastManifestGeneratedAt);
        Assert.Equal(0, await w.StagedRowsAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task B_the_same_snapshot_is_a_no_op_on_schedule_and_prefilter_only_on_demand()
    {
        using var w = await WorldAsync();
        Assert.Equal(0, (await RunOnAsync(w, BaseSnapshot())).ExitCode);
        var before = await w.DumpAsync(Ct);
        var runs = await RunCountAsync(w);

        w.Clock.Now = T0.AddHours(2);
        var scheduled = await w.RunAsync(Schedule, ct: Ct);
        Assert.Equal((0, RunValues.StateAlreadyProcessed, (long?)null), (scheduled.ExitCode, scheduled.State, scheduled.RunId));
        Assert.Equal(runs, await RunCountAsync(w));
        Assert.Equal(before, await w.DumpAsync(Ct));

        w.Clock.Now = T0.AddHours(3);
        var onDemand = await w.RunAsync(Ok, ct: Ct);
        Assert.Equal((0, RunValues.StateAlreadyProcessed), (onDemand.ExitCode, onDemand.State));
        Assert.Equal(RunValues.StateAlreadyProcessed, (await RunRowAsync(w, onDemand.RunId!.Value)).State);
        Assert.Equal(before, await w.DumpAsync(Ct)); // zero VerdictChanges, UpdatedAt unchanged, nothing else moved
    }

    [Fact, Trait("Category", "Integration")]
    public async Task C_a_source_absent_from_the_manifest_is_warned_and_its_jobs_are_never_missed()
    {
        using var w = await WorldAsync();
        var a = BaseSnapshot();
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);

        var withoutLever = a.With(Snap(1), s => s.Slices.Remove("lever"));
        var b = await RunOnAsync(w, withoutLever);
        Assert.Equal(0, b.ExitCode);
        Assert.Contains("absent from the manifest", (await RunRowAsync(w, b.RunId!.Value)).SourcesWarnedJson);
        Assert.Equal(0, (await RunOnAsync(w, withoutLever.With(Snap(2)))).ExitCode);

        foreach (var id in new[] { "l1", "l2" })
        {
            var job = await JobAsync(w, id);
            Assert.Equal((JobStatus.Open, 0), (job.Status, job.StapplyMisses));
        }
    }

    [Fact, Trait("Category", "Integration")]
    public async Task C_a_stale_source_is_read_and_updated_but_its_absent_jobs_are_never_missed()
    {
        using var w = await WorldAsync();
        var a = BaseSnapshot();
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);

        var stale = a.With(Snap(1), s =>
        {
            s.StaleSources.Add("lever");
            s.Slices["lever"] = [new("l1", Title: "Senior Software Engineer II", Company: "Example Lever Co", Slug: "example-lever")];
        });
        var b = await RunOnAsync(w, stale);
        Assert.Equal(0, b.ExitCode);
        Assert.Contains("listed in stale_sources", (await RunRowAsync(w, b.RunId!.Value)).SourcesWarnedJson);
        Assert.Equal(0, (await RunOnAsync(w, stale.With(Snap(2)))).ExitCode);

        Assert.Equal("Senior Software Engineer II", (await JobAsync(w, "l1")).Title);
        var l2 = await JobAsync(w, "l2");
        Assert.Equal((JobStatus.Open, 0), (l2.Status, l2.StapplyMisses));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task D_a_job_absent_from_two_snapshots_closes_and_reopens_with_its_first_seen()
    {
        using var w = await WorldAsync();
        var a = BaseSnapshot();
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);
        var firstSeen = (await JobAsync(w, "g3")).FirstSeen;

        var without = a.With(Snap(1), s => s.Slices["greenhouse"].RemoveAll(j => j.Id == "g3"));
        Assert.Equal(0, (await RunOnAsync(w, without)).ExitCode);
        var afterB = await JobAsync(w, "g3");
        Assert.Equal((JobStatus.Open, 1), (afterB.Status, afterB.StapplyMisses));

        Assert.Equal(0, (await RunOnAsync(w, without.With(Snap(2)))).ExitCode);
        var closed = await JobAsync(w, "g3");
        Assert.Equal((JobStatus.Closed, JobMerger.ClosedMissingReason, Snap(2)), (closed.Status, closed.ClosedReason, closed.ClosedAt));

        Assert.Equal(0, (await RunOnAsync(w, a.With(Snap(3)))).ExitCode);
        var reopened = await JobAsync(w, "g3");
        Assert.Equal((JobStatus.Open, firstSeen, (string?)null), (reopened.Status, reopened.FirstSeen, reopened.ClosedReason));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task E_a_fault_in_stage_B_after_the_merge_leaves_the_data_identical()
    {
        using var w = await WorldAsync();
        var a = BaseSnapshot();
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);
        var before = await w.DumpAsync(Ct);

        var b = a.With(Snap(1), s =>
        {
            s.Slices["greenhouse"].RemoveAll(j => j.Id == "g3");
            s.Slices["greenhouse"].Add(new("g13", Title: "Software Engineer IV"));
        });
        var outcome = await RunOnAsync(w, b, hook: (stage, _) =>
            stage == IngestRun.HookAfterMerge ? throw new InvalidOperationException("injected stage B fault") : Task.CompletedTask);

        Assert.Equal(2, outcome.ExitCode);
        var run = await RunRowAsync(w, outcome.RunId!.Value);
        Assert.Equal(RunValues.StateFailed, run.State);
        Assert.Contains("injected stage B fault", run.Error);
        Assert.Equal(before, await w.DumpAsync(Ct));
        Assert.Equal(0, await w.StagedRowsAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task F_a_fault_in_stage_C_commits_the_data_and_the_next_invocation_writes_the_archive_only()
    {
        using var w = await WorldAsync();
        var outcome = await RunOnAsync(w, BaseSnapshot(), store: new FailingStore());

        Assert.Equal((0, RunValues.StateSucceeded), (outcome.ExitCode, outcome.State));
        var run = await RunRowAsync(w, outcome.RunId!.Value);
        Assert.True(run.ArchivePending);
        Assert.Contains("archive", run.Error);
        Assert.Equal(RunValues.StateSucceeded, run.State);
        Assert.False(await Archive.ExistsAsync(w.Store, SnapA, Ct));
        var committed = await w.DumpAsync(Ct);
        await using (var db = w.Db()) Assert.Equal(12, await db.Jobs.CountAsync(Ct));
        var runs = await RunCountAsync(w);

        w.Clock.Now = T0.AddHours(2);
        var next = await w.RunAsync(Schedule, ct: Ct);
        Assert.Equal((0, RunValues.StateAlreadyProcessed), (next.ExitCode, next.State));
        Assert.True(await Archive.ExistsAsync(w.Store, SnapA, Ct));
        Assert.False((await RunRowAsync(w, outcome.RunId!.Value)).ArchivePending);
        Assert.Equal(runs, await RunCountAsync(w));
        Assert.Equal(committed, await w.DumpAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task G_a_slice_republished_during_stage_A_writes_nothing()
    {
        using var w = await WorldAsync();
        var a = BaseSnapshot();
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);
        var before = await w.DumpAsync(Ct);

        var b = a.With(Snap(1), s => s.Slices["greenhouse"].Add(new("g13", Title: "Software Engineer IV")));
        var outcome = await RunOnAsync(w, b, hook: (stage, _) =>
        {
            if (stage == IngestRun.HookBeforeReHead)
                w.WriteSlice("greenhouse", [.. b.Slices["greenhouse"], new FixtureJob("g14", Title: "Software Engineer V")]);
            return Task.CompletedTask;
        });

        Assert.Equal((0, RunValues.StateNoNewSnapshot), (outcome.ExitCode, outcome.State));
        Assert.Equal(RunValues.StateNoNewSnapshot, (await RunRowAsync(w, outcome.RunId!.Value)).State);
        Assert.Equal(before, await w.DumpAsync(Ct));
        Assert.Equal(0, await w.StagedRowsAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task H_a_job_retitled_out_of_the_title_terms_stays_open_and_is_removed_by_the_ingest_filter()
    {
        using var w = await WorldAsync();
        var a = BaseSnapshot();
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);

        var b = a.With(Snap(1), s =>
        {
            var list = s.Slices["greenhouse"];
            list[list.FindIndex(j => j.Id == "g2")] = new("g2", Title: "Account Executive");
        });
        Assert.Equal(0, (await RunOnAsync(w, b)).ExitCode);
        Assert.Equal(0, (await RunOnAsync(w, b.With(Snap(2)))).ExitCode);

        var job = await JobAsync(w, "g2");
        Assert.Equal((JobStatus.Open, 0), (job.Status, job.StapplyMisses));
        var verdict = await VerdictAsync(w, "g2");
        Assert.Equal(("ingest_filter", JobRadar.Core.Prefilter.Prefilter.IngestFilterReason), (verdict.RemovedBy, verdict.RemovedReason));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task I_a_profile_change_that_turns_removed_jobs_into_survivors_fetches_their_descriptions()
    {
        using var w = new IngestWorld(T0);
        await w.SeedProfileAsync(IngestWorld.ProfileWithRemoval("test only", @"\bbackend\b"), Ct);
        var a = BaseSnapshot();
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);
        Assert.Equal("title", (await VerdictAsync(w, "g2")).RemovedBy);
        await using (var db = w.Db())
            Assert.False(await db.JobDescriptions.AnyAsync(d => d.JobId == db.Jobs.Single(j => j.AtsId == "g2").Id, Ct));

        await w.SeedProfileAsync(ct: Ct);
        Assert.Equal(0, (await RunOnAsync(w, a.With(Snap(1)))).ExitCode);

        var verdict = await VerdictAsync(w, "g2");
        Assert.Equal(VerdictValues.StateNotScreened, verdict.State);
        await using var check = w.Db();
        Assert.True(await check.JobDescriptions.AnyAsync(d => d.JobId == check.Jobs.Single(j => j.AtsId == "g2").Id && !d.FetchFailed, Ct));
        var flags = await check.Verdicts.AsNoTracking().Select(v => v.PrefilterFlagsJson).ToListAsync(Ct);
        Assert.DoesNotContain(flags, f => f != null && f.Contains("no description yet"));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task J_a_description_changed_under_the_same_title_is_refetched()
    {
        using var w = await WorldAsync();
        var a = BaseSnapshot();
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);

        var newText = FixtureJob.TextFor("g1", "Now with a rewritten paragraph about the team.");
        var b = a.With(Snap(1), s =>
        {
            var list = s.Slices["greenhouse"];
            list[list.FindIndex(j => j.Id == "g1")] = new("g1", Description: newText);
        });
        Assert.Equal(0, (await RunOnAsync(w, b)).ExitCode);

        await using var db = w.Db();
        var id = (await JobAsync(w, "g1")).Id;
        var stored = await db.JobDescriptions.AsNoTracking().SingleAsync(d => d.JobId == id, Ct);
        Assert.Equal(DescriptionHash.Compute(newText), stored.DescriptionHash);
        Assert.Equal(newText, JobRadar.Data.DescriptionCompression.Decompress(stored.Compressed!));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task K_an_added_column_warns_and_a_removed_mapped_column_refuses_the_run()
    {
        using var w = await WorldAsync();
        var a = BaseSnapshot();
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);

        var added = await RunOnAsync(w, a.With(Snap(1), s => s.AddedColumns.Add("new_col")));
        Assert.Equal((0, RunValues.StateSucceeded), (added.ExitCode, added.State));
        Assert.Contains("schema added column(s): new_col", (await RunRowAsync(w, added.RunId!.Value)).SourcesWarnedJson);

        var before = await w.DumpAsync(Ct);
        var removed = await RunOnAsync(w, a.With(Snap(2), s => s.RemovedColumns.Add("requisition_id")));
        Assert.Equal((3, RunValues.StateFailed), (removed.ExitCode, removed.State));
        var run = await RunRowAsync(w, removed.RunId!.Value);
        Assert.Equal(RunValues.StateFailed, run.State);
        Assert.Contains("requisition_id", run.Error);
        Assert.Equal(Snap(2), run.SnapshotGeneratedAt);
        Assert.Equal(before, await w.DumpAsync(Ct));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task L_an_unchanged_snapshot_older_than_36_hours_fails_once_then_succeeds()
    {
        using var w = await WorldAsync();
        Assert.Equal(0, (await RunOnAsync(w, BaseSnapshot())).ExitCode);

        w.Clock.Now = SnapA.AddHours(37);
        var stale = await w.RunAsync(Schedule, ct: Ct);
        Assert.Equal((3, RunValues.StateFailed), (stale.ExitCode, stale.State));
        var row = await RunRowAsync(w, stale.RunId!.Value);
        Assert.Contains("stale snapshot", row.Error);
        await using (var db = w.Db())
            Assert.Equal(SnapA, (await db.IngestStatus.AsNoTracking().SingleAsync(Ct)).LastStaleFailureFor);

        w.Clock.Now = SnapA.AddHours(38);
        var again = await w.RunAsync(Schedule, ct: Ct);
        Assert.Equal((0, RunValues.StateAlreadyProcessed, (long?)null), (again.ExitCode, again.State, again.RunId));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task M_stale_norms_refuse_the_run_with_exit_1()
    {
        using var w = await WorldAsync();
        var a = BaseSnapshot();
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);
        await using (var db = w.Db())
            await db.Database.ExecuteSqlRawAsync("UPDATE Jobs SET CompanyNorm = N'out of date' WHERE AtsId = 'g1'", Ct);
        var runs = await RunCountAsync(w);

        var outcome = await RunOnAsync(w, a.With(Snap(1)));
        Assert.Equal(1, outcome.ExitCode);
        Assert.Contains("db renormalize", outcome.Message);
        Assert.Equal(runs, await RunCountAsync(w));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task N_every_removed_verdict_has_a_closed_set_by_and_a_reason_matching_its_template()
    {
        using var w = await WorldAsync();
        var a = BaseSnapshot();
        Assert.Equal(0, (await RunOnAsync(w, a)).ExitCode);
        var b = a.With(Snap(1), s =>
        {
            var list = s.Slices["greenhouse"];
            list[list.FindIndex(j => j.Id == "g2")] = new("g2", Title: "Account Executive");
        });
        Assert.Equal(0, (await RunOnAsync(w, b)).ExitCode);

        var templates = new Dictionary<string, Regex>
        {
            ["ingest_filter"] = new(@"^no longer matches the title terms or US filter$"),
            ["title"] = new(@"^title: \S.*$"),
            ["stale_posting"] = new(@"^posted over a year ago \((\d{4}-\d{2}-\d{2}|unknown date)\)$"),
            ["location"] = new(@"^non-US location: \S.*$"),
            ["remote_signal"] = new(@"^no remote or metro signal$"),
            ["remote_state"] = new(@"^(remote limited to [A-Z]{2}(, [A-Z]{2})*; home state [A-Z]{2}|remote excludes [A-Z]{2})$"),
            ["dedupe"] = new(@"^duplicate of job \d+$"),
            ["decision"] = new(@"^excluded company: .+$"),
            ["salary"] = new(@"^(top [\d,]+ < floor [\d,]+ \(raw: .*\)"
                + @"|bottom [\d,]+ >= max bottom [\d,]+ \(raw: .*\)"
                + @"|local range top [\d,]+ < floor [\d,]+ \(.+: [\d.]+-[\d.]+ [A-Z]{3} (YEAR|HOUR), from description\)"
                + @"|local range bottom [\d,]+ >= max bottom [\d,]+ \(.+: [\d.]+-[\d.]+ [A-Z]{3} (YEAR|HOUR), from description\))$"),
            ["unconfirmed_gone"] = new(@"^not seen for \d+ days \(board status: .+\)$"),
        };
        await using var db = w.Db();
        var removed = await db.Verdicts.AsNoTracking().Where(v => v.State == VerdictValues.StateRemoved).ToListAsync(Ct);
        Assert.Equal(7, removed.Count);
        Assert.All(removed, v =>
        {
            Assert.True(templates.TryGetValue(v.RemovedBy!, out var template), $"RemovedBy '{v.RemovedBy}' is not in the closed set");
            Assert.Matches(template!, v.RemovedReason!);
        });
    }
}
