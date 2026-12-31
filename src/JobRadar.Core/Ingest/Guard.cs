namespace JobRadar.Core.Ingest;

/// <summary>A snapshot as the last succeeded run saw it: its generated_at and the slice ETags (keyed by source).</summary>
public sealed record SnapshotRef(DateTimeOffset GeneratedAt, IReadOnlyDictionary<string, string?> ETags);

public sealed record AcceptedSchema(string Version, IReadOnlyList<string> Columns);

/// <summary>What the guard compares a new manifest with.</summary>
/// <param name="LastSucceeded">generated_at and ETags of the last succeeded run, or null.</param>
/// <param name="AcceptedSchema">The schema last accepted (a baseline, or the last succeeded run's), or null.</param>
/// <param name="MappedColumns">The slice columns the reader maps (<see cref="StapplyRow.MappedColumns"/>).</param>
/// <param name="SourceReference">Per source, the later of its accepted baseline and its last succeeded run's manifest count.</param>
/// <param name="UsEngHistory">Survivors from ok sources on the last up-to-7 succeeded runs, oldest first.</param>
/// <param name="LastStaleFailureFor">The snapshot generated_at that last produced a stale failure.</param>
/// <param name="UsEngBySourceHistory">
/// Parallel to <paramref name="UsEngHistory"/>: each run's survivors per ok source, or null for a run that did not
/// record them. The us-eng check compares like with like through <see cref="Guard.UsEngComparable"/>.
/// </param>
public sealed record GuardHistory(
    SnapshotRef? LastSucceeded,
    AcceptedSchema? AcceptedSchema,
    IReadOnlyCollection<string> MappedColumns,
    IReadOnlyDictionary<string, long> SourceReference,
    IReadOnlyList<int> UsEngHistory,
    DateTimeOffset? LastStaleFailureFor,
    IReadOnlyList<IReadOnlyDictionary<string, int>?>? UsEngBySourceHistory = null);

public sealed record GuardInput(
    SnapshotManifest Manifest,
    IReadOnlyDictionary<string, string?> ETags,
    IReadOnlyList<string> IngestedSources,
    GuardHistory History,
    DateTimeOffset Now,
    int StaleSnapshotHours);

public abstract record GuardResult
{
    private GuardResult() { }

    public sealed record NoNewSnapshot : GuardResult;
    public sealed record AlreadyProcessed : GuardResult;
    public sealed record StaleFailure(DateTimeOffset GeneratedAt) : GuardResult;
    public sealed record Fail(string Reason) : GuardResult;
    public sealed record Proceed(
        IReadOnlySet<string> OkSources,
        IReadOnlyDictionary<string, string> Warned,
        IReadOnlyList<string> SchemaWarnings,
        bool Bootstrap) : GuardResult;
}

/// <summary>Pure snapshot guard: no I/O, no clock, no database.</summary>
public static class Guard
{
    public const int SourceDropPercent = 30;
    public const int TotalDropPercent = 20;
    public const int UsEngHistoryRuns = 7;

    public static GuardResult Evaluate(GuardInput input)
    {
        var m = input.Manifest;
        var h = input.History;

        // 0. A snapshot older than the last succeeded run's is never processed: it would move
        // StapplyLastSeen backwards and miss jobs that the newer snapshot saw.
        if (h.LastSucceeded is { } newer && m.GeneratedAt < newer.GeneratedAt)
            return new GuardResult.NoNewSnapshot();

        // 1. Unchanged manifest.
        if (h.LastSucceeded is { } last && last.GeneratedAt == m.GeneratedAt && SameETags(last.ETags, input.ETags))
        {
            var stale = input.Now - m.GeneratedAt > TimeSpan.FromHours(input.StaleSnapshotHours);
            return stale && h.LastStaleFailureFor != m.GeneratedAt
                ? new GuardResult.StaleFailure(m.GeneratedAt)
                : new GuardResult.AlreadyProcessed();
        }

        // 2. Schema.
        var present = new HashSet<string>(m.SchemaColumns, StringComparer.Ordinal);
        var missing = h.MappedColumns.Where(c => !present.Contains(c)).OrderBy(c => c, StringComparer.Ordinal).ToList();
        if (missing.Count > 0)
            return new GuardResult.Fail($"schema: mapped column(s) missing: {string.Join(", ", missing)}");

        var schemaWarnings = new List<string>();
        var bootstrap = false;
        if (h.AcceptedSchema is { } accepted)
        {
            if (!string.Equals(accepted.Version, m.SchemaVersion, StringComparison.Ordinal))
                schemaWarnings.Add($"schema version changed from {accepted.Version} to {m.SchemaVersion}");
            var known = new HashSet<string>(accepted.Columns, StringComparer.Ordinal);
            var added = m.SchemaColumns.Where(c => !known.Contains(c)).Distinct(StringComparer.Ordinal).ToList();
            if (added.Count > 0)
                schemaWarnings.Add($"schema added column(s): {string.Join(", ", added)}");
        }
        else
        {
            bootstrap = true;
        }

        // 3. Sources.
        var warned = new Dictionary<string, string>(StringComparer.Ordinal);
        var ok = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in input.IngestedSources.Distinct(StringComparer.Ordinal))
        {
            if (!m.Slices.TryGetValue(source, out var slice))
                warned[source] = "absent from the manifest";
            else if (m.StaleSources.Contains(source))
                warned[source] = "listed in stale_sources";
            else if (h.SourceReference.TryGetValue(source, out var reference)
                     && (reference - slice.Rows) * 100 > reference * SourceDropPercent)
                warned[source] = $"row count {slice.Rows} is more than {SourceDropPercent}% below the reference {reference}";
            else
                ok.Add(source);
        }

        long refSum = 0, rowSum = 0;
        foreach (var source in ok)
        {
            if (h.SourceReference.TryGetValue(source, out var reference))
            {
                refSum += reference;
                rowSum += m.Slices[source].Rows;
            }
            else
            {
                bootstrap = true;
            }
        }

        if (refSum > 0 && (refSum - rowSum) * 100 > refSum * TotalDropPercent)
            return new GuardResult.Fail(
                $"total: {rowSum} rows over the checked sources is more than {TotalDropPercent}% below the reference {refSum}");

        return new GuardResult.Proceed(ok, warned, schemaWarnings, bootstrap);
    }

    /// <summary>A warning reason when the slice has duplicate ids; such a source is not upserted.</summary>
    public static string? CheckUniqueness(long rows, long distinct) => distinct < rows ? "duplicate ats_id" : null;

    /// <summary>
    /// A fail reason when the ok sources' survivors are under 50% of the mean of the last 7 runs
    /// (history oldest first), and only once 7 exist.
    /// </summary>
    public static string? CheckUsEngSlice(int okSurvivors, IReadOnlyList<int> history)
    {
        if (history.Count < UsEngHistoryRuns) return null;
        var last = history.Skip(history.Count - UsEngHistoryRuns).Select(x => (long)x).ToList();
        var sum = last.Sum();
        // okSurvivors < 0.5 * (sum / 7)
        if ((long)okSurvivors * 2 * UsEngHistoryRuns >= sum) return null;
        return $"us-eng survivors {okSurvivors} is under 50% of the mean {(double)sum / UsEngHistoryRuns:0.#} of the last {UsEngHistoryRuns} runs";
    }

    /// <summary>
    /// The us-eng history restricted to the sources that are ok in this run: per run, the sum of those sources'
    /// survivors when the run recorded them per source, otherwise its total (runs from before the per-source key).
    /// A source warned today is thereby left out of both sides; a source new today adds 0 to the history.
    /// </summary>
    public static IReadOnlyList<int> UsEngComparable(
        IReadOnlyList<int> totals, IReadOnlyList<IReadOnlyDictionary<string, int>?>? bySource, IReadOnlySet<string> okSources)
    {
        var result = new int[totals.Count];
        for (var i = 0; i < totals.Count; i++)
        {
            var per = bySource is not null && i < bySource.Count ? bySource[i] : null;
            result[i] = per is null
                ? totals[i]
                : (int)Math.Min(int.MaxValue, per.Where(kv => okSources.Contains(kv.Key)).Sum(kv => (long)kv.Value));
        }
        return result;
    }

    private static bool SameETags(IReadOnlyDictionary<string, string?> a, IReadOnlyDictionary<string, string?> b)
        => a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && string.Equals(kv.Value, v, StringComparison.Ordinal));
}
