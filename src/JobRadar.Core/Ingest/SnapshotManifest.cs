using System.Globalization;
using System.Text.Json;

namespace JobRadar.Core.Ingest;

public sealed record SliceInfo(string Ats, string ParquetUrl, string ParquetSha256, long ParquetSizeBytes, long Rows);

public sealed record SnapshotManifest(
    DateTimeOffset GeneratedAt,
    string SchemaVersion,
    IReadOnlyList<string> SchemaColumns,
    IReadOnlySet<string> StaleSources,
    IReadOnlyDictionary<string, SliceInfo> Slices,
    SliceInfo TenantStatus)
{
    public static SnapshotManifest Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var generatedAt = DateTimeOffset.Parse(
            Required(root, "generated_at").GetString()!, CultureInfo.InvariantCulture);

        var stats = Required(root, "stats");
        var schemaVersion = Required(stats, "schema_version").GetString() ?? "";
        var columns = new List<string>();
        foreach (var c in Required(stats, "schema_columns").EnumerateArray())
            columns.Add(c.GetString() ?? "");

        var stale = new HashSet<string>(StringComparer.Ordinal);
        if (root.TryGetProperty("stale_sources", out var ss))
        {
            if (ss.ValueKind == JsonValueKind.Object)
                foreach (var p in ss.EnumerateObject()) stale.Add(p.Name);
            else if (ss.ValueKind == JsonValueKind.Array)
                foreach (var e in ss.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.String) stale.Add(e.GetString()!);
        }

        var slices = new Dictionary<string, SliceInfo>(StringComparer.Ordinal);
        foreach (var p in Required(root, "by_ats").EnumerateObject())
            slices[p.Name] = ReadSlice(p.Name, p.Value);

        var tenantStatus = ReadSlice("tenant_status", Required(root, "tenant_status"));

        return new SnapshotManifest(generatedAt, schemaVersion, columns, stale, slices, tenantStatus);
    }

    private static SliceInfo ReadSlice(string ats, JsonElement e) => new(
        ats,
        Required(e, "parquet").GetString() ?? "",
        Required(e, "parquet_sha256").GetString() ?? "",
        Required(e, "parquet_size_bytes").GetInt64(),
        Required(e, "rows").GetInt64());

    private static JsonElement Required(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v)
            ? v
            : throw new FormatException($"Manifest is missing required field '{name}'.");
}
