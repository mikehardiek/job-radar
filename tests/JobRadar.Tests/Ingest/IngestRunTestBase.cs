using System.Text.Json;
using System.Text.RegularExpressions;
using JobRadar.Core.Text;
using JobRadar.Data.Entities;
using JobRadar.Data.Files;
using JobRadar.Ingest;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Tests.Ingest;

/// <summary>
/// End-to-end runs of <see cref="IngestRun"/> on LocalDB, with generated parquet slices served from a folder, a temp-folder
/// archive store and a manual clock. Every manifest states 100 rows per source, so the guard's drop rules never fire.
/// </summary>
public abstract class IngestRunTestBase
{
    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;
    private protected static readonly DateTimeOffset T0 = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
    private protected static readonly DateTimeOffset SnapA = T0.AddHours(-1);

    private protected static DateTimeOffset Snap(int day) => SnapA.AddDays(day);

    private protected const string Ok = RunValues.TriggerOnDemand;
    private protected const string Schedule = RunValues.TriggerSchedule;

    /// <summary>
    /// greenhouse (tenant example): 12 rows. Survivors of the ingest filter: g1-g7, g10-g12 (g8 is non-US by country, g9
    /// matches no title term). Prefilter: g4 title, g5 remote_signal, g6 stale_posting, g7 salary, g10 location, and one of
    /// the identical g11/g12 dedupe. lever (tenant example-lever): l1, l2, both kept.
    /// </summary>
    private protected static FixtureSnapshot BaseSnapshot() => new()
    {
        GeneratedAt = SnapA,
        Slices =
        {
            ["greenhouse"] =
            [
                new("g1"),
                new("g2", Title: "Backend Engineer"),
                new("g3", Title: "Software Engineer II"),
                new("g4", Title: "Widget Software Engineer"),
                new("g5", Company: "Example Labs", Location: "Denver, CO", Workplace: "onsite"),
                new("g6", Title: "Software Engineer III", IsStale: true, PostedAt: "2025-01-02T00:00:00Z"),
                new("g7", Title: "Senior Backend Engineer", SalaryMin: 90_000, SalaryMax: 100_000, SalaryCurrency: "USD", SalaryPeriod: "YEAR"),
                new("g8", Title: "Software Engineer", Location: "Berlin, Germany", CountryIso: "DE", Workplace: "onsite"),
                new("g9", Title: "Account Executive"),
                new("g10", Title: "Software Developer", Location: "London, United Kingdom", CountryIso: null, Workplace: "onsite"),
                new("g11", Title: "Platform Engineer", Req: "R-100", Description: FixtureJob.TextFor("dup")),
                new("g12", Title: "Platform Engineer", Req: "R-100", Description: FixtureJob.TextFor("dup")),
            ],
            ["lever"] =
            [
                new("l1", Company: "Example Lever Co", Slug: "example-lever"),
                new("l2", Title: "Software Engineer", Company: "Example Lever Co", Slug: "example-lever"),
            ],
        },
        TenantStatus =
        [
            ("greenhouse", "example", "Example Co", "ok"),
            ("lever", "example-lever", "Example Lever Co", "ok"),
        ],
    };

    private protected static async Task<IngestWorld> WorldAsync()
    {
        var w = new IngestWorld(T0);
        await w.SeedProfileAsync(ct: Ct);
        return w;
    }

    /// <summary>Publishes the snapshot, sets the clock an hour after it, and runs.</summary>
    private protected static async Task<RunOutcome> RunOnAsync(IngestWorld w, FixtureSnapshot s, string trigger = Ok,
        IFileStore? store = null, Func<string, CancellationToken, Task>? hook = null)
    {
        w.Publish(s);
        w.Clock.Now = s.GeneratedAt.AddHours(1);
        return await w.RunAsync(trigger, store, hook, Ct);
    }

    private protected static async Task<JobRow> JobAsync(IngestWorld w, string atsId)
    {
        await using var db = w.Db();
        return await db.Jobs.AsNoTracking().SingleAsync(j => j.AtsId == atsId, Ct);
    }

    private protected static async Task<VerdictRow> VerdictAsync(IngestWorld w, string atsId)
    {
        await using var db = w.Db();
        var id = (await JobAsync(w, atsId)).Id;
        return await db.Verdicts.AsNoTracking().SingleAsync(v => v.JobId == id, Ct);
    }

    private protected static async Task<RunRow> RunRowAsync(IngestWorld w, long id)
    {
        await using var db = w.Db();
        return await db.Runs.AsNoTracking().SingleAsync(r => r.Id == id, Ct);
    }

    private protected static async Task<int> RunCountAsync(IngestWorld w)
    {
        await using var db = w.Db();
        return await db.Runs.CountAsync(Ct);
    }

    private protected static ScreeningStep SpendingStep() => (_, _, _) =>
        Task.FromResult<IReadOnlyDictionary<string, object>>(new Dictionary<string, object> { ["roleCalls"] = 2, ["spentUsd"] = 0.25m });
}
