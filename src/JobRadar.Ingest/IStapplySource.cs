using JobRadar.Core.Ingest;

namespace JobRadar.Ingest;

public sealed record SliceHead(string? ETag, long? ContentLength);

public interface IStapplySource
{
    Task<string> GetManifestJsonAsync(CancellationToken ct);

    /// <summary>HEAD each url. A url that cannot be reached is absent from the result.</summary>
    Task<IReadOnlyDictionary<string, SliceHead>> HeadAsync(IEnumerable<string> urls, CancellationToken ct);

    /// <summary>The path or URL handed to DuckDB read_parquet.</summary>
    string ParquetLocation(SliceInfo s);
}

public static class IntegrityCheck
{
    /// <summary>Returns the slices whose HEAD is missing or whose Content-Length differs from the manifest.</summary>
    public static IReadOnlyList<string> Compare(
        SnapshotManifest m, IReadOnlyCollection<string> ats, IReadOnlyDictionary<string, SliceHead> heads)
    {
        var mismatched = new List<string>();
        foreach (var a in ats)
        {
            SliceInfo? slice = a == "tenant_status" ? m.TenantStatus
                : m.Slices.TryGetValue(a, out var s) ? s : null;
            if (slice is null
                || !heads.TryGetValue(slice.ParquetUrl, out var head)
                || head.ContentLength != slice.ParquetSizeBytes)
                mismatched.Add(a);
        }
        return mismatched;
    }
}
