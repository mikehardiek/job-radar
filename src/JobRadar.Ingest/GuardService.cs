using System.Text;
using System.Text.Json;
using JobRadar.Core.Ingest;
using JobRadar.Data;
using JobRadar.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Ingest;

/// <summary>Reads the guard's history from SQL and stores accepted baselines. Never touches the network.</summary>
public static class GuardService
{
    /// <summary>The CountsJson property holding survivors from ok sources (written by the run, read for the us-eng check).</summary>
    public const string UsEngCountKey = "usEngOkSurvivors";

    /// <summary>The CountsJson property holding survivors per ok source (an object of source to count).</summary>
    public const string UsEngBySourceKey = "usEngBySource";

    public const string AcceptSchemaTarget = "schema";
    public const string AcceptTotalTarget = "total";
    public const string AcceptUsEngTarget = "us-eng";

    public static async Task<GuardHistory> LoadHistoryAsync(JobRadarDbContext db, CancellationToken ct)
    {
        var baselines = await db.GuardBaselines.AsNoTracking().OrderBy(b => b.Id).ToListAsync(ct);
        var lastUsEngAccept = baselines.LastOrDefault(b => b.Kind == GuardBaselineKind.UsEng)?.AcceptedAt;

        var recent = await db.Runs.AsNoTracking()
            .Where(r => r.State == RunValues.StateSucceeded && r.SnapshotGeneratedAt != null)
            .OrderByDescending(r => r.Id)
            .Take(50)
            .ToListAsync(ct);
        var last = recent.FirstOrDefault();

        // The us-eng history is the last up-to-7 succeeded runs after the latest `accept us-eng`, so an accepted
        // drop re-bootstraps the check. A succeeded run without the survivor key is left out of the history
        // (so the check stays off until 7 runs that carry it exist).
        var succeeded = recent
            .Where(r => lastUsEngAccept is null || (r.FinishedAt ?? r.StartedAt) > lastUsEngAccept)
            .Where(r => UsEngSurvivors(r.CountsJson) is not null)
            .Take(Guard.UsEngHistoryRuns)
            .ToList();
        DateTimeOffset? lastRunAt = last is null ? null : last.FinishedAt ?? last.StartedAt;

        // Schema: the later of the latest accepted schema and the last succeeded run's.
        AcceptedSchema? schema = last is null ? null : new AcceptedSchema(last.SchemaVersion, ParseColumns(last.SchemaColumnsJson));
        if (baselines.LastOrDefault(b => b.Kind == GuardBaselineKind.Schema) is { } sb
            && (lastRunAt is null || sb.AcceptedAt >= lastRunAt))
            schema = new AcceptedSchema(sb.SchemaVersion ?? "", ParseColumns(sb.SchemaColumnsJson));

        // Sources: per source, the later of its latest baseline and the manifest count of the newest succeeded run on
        // which it was not warned. A warning (a drop, stale_sources, duplicate ids) holds until `guard accept <source>`
        //: the warned run's lower count never becomes the reference by itself.
        var reference = new Dictionary<string, long>(StringComparer.Ordinal);
        var referenceAt = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var run in recent)
        {
            var warned = ParseWarnedSources(run.SourcesWarnedJson);
            foreach (var (source, count) in ParseCounts(run.ManifestCountsJson))
            {
                if (warned.Contains(source) || reference.ContainsKey(source)) continue;
                reference[source] = count;
                referenceAt[source] = run.FinishedAt ?? run.StartedAt;
            }
        }
        foreach (var b in baselines.Where(b => b.Kind == GuardBaselineKind.Source && b.Source is not null && b.RowCount is not null)
                     .GroupBy(b => b.Source!).Select(g => g.Last()))
            if (!referenceAt.TryGetValue(b.Source!, out var runAt) || b.AcceptedAt >= runAt)
                reference[b.Source!] = b.RowCount!.Value;

        var usEngRuns = succeeded.AsEnumerable().Reverse().ToList();
        var usEng = usEngRuns.Select(r => UsEngSurvivors(r.CountsJson)).OfType<int>().ToList();
        var usEngBySource = usEngRuns.Select(r => UsEngBySource(r.CountsJson)).ToList();
        var status = await db.IngestStatus.AsNoTracking().FirstOrDefaultAsync(ct);

        var lastSnapshot = last is null
            ? null
            : new SnapshotRef(last.SnapshotGeneratedAt!.Value, ParseETags(last.SliceETagsJson));

        return new GuardHistory(lastSnapshot, schema, StapplyRow.MappedColumns.Keys.ToList(), reference, usEng,
            status?.LastStaleFailureFor, usEngBySource);
    }

    /// <summary>The latest run that read a manifest (a run that failed before it has no snapshot).</summary>
    public static Task<RunRow?> LatestManifestRunAsync(JobRadarDbContext db, CancellationToken ct)
        => db.Runs.AsNoTracking().Where(r => r.SnapshotGeneratedAt != null).OrderByDescending(r => r.Id).FirstOrDefaultAsync(ct);

    /// <summary>
    /// Stores the latest run's schema, one source's count, or every source's count as accepted. Returns an error
    /// message when nothing was stored (no run, or an unknown source), otherwise null.
    /// </summary>
    public static async Task<string?> AcceptAsync(JobRadarDbContext db, string target, DateTimeOffset now, CancellationToken ct)
    {
        var run = await LatestManifestRunAsync(db, ct);
        if (run is null) return "No run with a manifest exists yet; there is nothing to accept.";

        var counts = ParseCounts(run.ManifestCountsJson);
        if (target == AcceptUsEngTarget)
        {
            db.GuardBaselines.Add(new GuardBaselineRow { Kind = GuardBaselineKind.UsEng, AcceptedAt = now });
        }
        else if (target == AcceptSchemaTarget)
        {
            // A missing mapped column cannot be accepted: the reader would still fail on it. Fix the mapping in code.
            var columns = ParseColumns(run.SchemaColumnsJson).ToHashSet(StringComparer.Ordinal);
            var missing = StapplyRow.MappedColumns.Keys.Order(StringComparer.Ordinal).FirstOrDefault(c => !columns.Contains(c));
            if (missing is not null)
                return $"a mapped column is missing ({missing}); update the column mapping in code first";

            db.GuardBaselines.Add(new GuardBaselineRow
            {
                Kind = GuardBaselineKind.Schema,
                SchemaVersion = run.SchemaVersion,
                SchemaColumnsJson = run.SchemaColumnsJson,
                AcceptedAt = now,
            });
        }
        else if (target == AcceptTotalTarget)
        {
            if (counts.Count == 0)
                return "The latest run has no usable manifest counts; nothing was accepted.";
            foreach (var (source, count) in counts) db.GuardBaselines.Add(SourceBaseline(source, count, now));
        }
        else if (counts.TryGetValue(target, out var count))
        {
            db.GuardBaselines.Add(SourceBaseline(target, count, now));
        }
        else
        {
            return $"Unknown source '{target}'. The latest run's manifest has: {string.Join(", ", counts.Keys.Order(StringComparer.Ordinal))} " +
                   $"(or '{AcceptSchemaTarget}', '{AcceptTotalTarget}').";
        }

        await db.SaveChangesAsync(ct);
        return null;
    }

    private static GuardBaselineRow SourceBaseline(string source, long count, DateTimeOffset now)
        => new() { Kind = GuardBaselineKind.Source, Source = source, RowCount = count, AcceptedAt = now };

    public static async Task<string> StatusAsync(JobRadarDbContext db, CancellationToken ct)
    {
        var history = await LoadHistoryAsync(db, ct);
        var run = await LatestManifestRunAsync(db, ct);
        var sb = new StringBuilder();
        sb.AppendLine("References (rows per source):");
        if (history.SourceReference.Count == 0) sb.AppendLine("  (none)");
        foreach (var (source, count) in history.SourceReference.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            sb.AppendLine($"  {source}: {count}");
        sb.AppendLine(history.AcceptedSchema is { } s
            ? $"Schema: version {s.Version}, {s.Columns.Count} columns"
            : "Schema: (none accepted)");
        if (run is null)
        {
            sb.AppendLine("Last decision: (no run yet)");
        }
        else
        {
            sb.AppendLine($"Last decision: {run.State} (snapshot {run.SnapshotGeneratedAt:u}, run {run.Id})");
            if (!string.IsNullOrEmpty(run.Error)) sb.AppendLine($"  reason: {run.Error}");
            if (!string.IsNullOrEmpty(run.SourcesWarnedJson)) sb.AppendLine($"  warned: {run.SourcesWarnedJson}");
        }
        return sb.ToString();
    }

    private static IReadOnlyList<string> ParseColumns(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static Dictionary<string, long> ParseCounts(string? json)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt64(out var n)) result[p.Name] = n;
        }
        catch (JsonException) { }
        return result;
    }

    /// <summary>The keys of a run's SourcesWarnedJson (source to reason).</summary>
    private static HashSet<string> ParseWarnedSources(string? json)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var p in doc.RootElement.EnumerateObject()) result.Add(p.Name);
        }
        catch (JsonException) { }
        return result;
    }

    private static Dictionary<string, string?> ParseETags(string? json)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;
            foreach (var p in doc.RootElement.EnumerateObject())
                result[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null;
        }
        catch (JsonException) { }
        return result;
    }

    private static IReadOnlyDictionary<string, int>? UsEngBySource(string? countsJson)
    {
        if (string.IsNullOrWhiteSpace(countsJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(countsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty(UsEngBySourceKey, out var by) || by.ValueKind != JsonValueKind.Object)
                return null;
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var p in by.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt64(out var n))
                    result[p.Name] = (int)Math.Clamp(n, 0, int.MaxValue);
            return result;
        }
        catch (JsonException) { return null; }
    }

    private static int? UsEngSurvivors(string? countsJson)
        => ParseCounts(countsJson).TryGetValue(UsEngCountKey, out var n) ? (int)Math.Clamp(n, 0, int.MaxValue) : null;
}
