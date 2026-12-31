using System.Security.Cryptography;
using JobRadar.Core.Ingest;

namespace JobRadar.Ingest;

/// <summary>Serves manifest.json and parquet files from a local folder (tests and fixtures).</summary>
public sealed class FolderStapplySource : IStapplySource
{
    private readonly string _folder;

    public FolderStapplySource(string folder) => _folder = folder;

    public Task<string> GetManifestJsonAsync(CancellationToken ct)
        => File.ReadAllTextAsync(Path.Combine(_folder, "manifest.json"), ct);

    public async Task<IReadOnlyDictionary<string, SliceHead>> HeadAsync(IEnumerable<string> urls, CancellationToken ct)
    {
        var result = new Dictionary<string, SliceHead>(StringComparer.Ordinal);
        foreach (var url in urls.Distinct(StringComparer.Ordinal))
        {
            var path = Resolve(url);
            if (!File.Exists(path)) continue;
            await using var fs = File.OpenRead(path);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
            result[url] = new SliceHead($"\"{hash}\"", fs.Length);
        }
        return result;
    }

    public string ParquetLocation(SliceInfo s) => Resolve(s.ParquetUrl);

    private string Resolve(string url)
    {
        if (Path.IsPathRooted(url)) return url;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https"))
            return Path.Combine(_folder, Path.GetFileName(uri.AbsolutePath));
        return Path.Combine(_folder, url);
    }
}
