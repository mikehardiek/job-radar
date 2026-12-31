namespace JobRadar.Data.Files;

/// <summary>An <see cref="IFileStore"/> rooted at a folder. Rejects any path that escapes the root.</summary>
public sealed class FolderFileStore : IFileStore
{
    private readonly string _root;

    // _root plus one separator, or _root itself when it already ends in one (a drive root such as D:\).
    private readonly string _prefix;

    public FolderFileStore(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        // A trailing separator (as PowerShell tab completion adds) must not double up in the containment
        // check. TrimEndingDirectorySeparator leaves a root such as D:\ unchanged.
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _prefix = Path.EndsInDirectorySeparator(_root) ? _root : _root + Path.DirectorySeparatorChar;
    }

    public async Task WriteAsync(string path, Stream content, CancellationToken ct)
    {
        var full = Resolve(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await using var file = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await content.CopyToAsync(file, ct);
    }

    public Task<Stream> OpenWriteAsync(string path, CancellationToken ct)
    {
        var full = Resolve(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        Stream stream = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        return Task.FromResult(stream);
    }

    public Task<Stream> OpenReadAsync(string path, CancellationToken ct)
    {
        var full = Resolve(path);
        Stream stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Task.FromResult(stream);
    }

    public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken ct)
    {
        var dir = prefix.Length == 0 ? _root : Resolve(prefix);
        if (!Directory.Exists(dir))
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(_root, f).Replace('\\', '/'))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
        return Task.FromResult<IReadOnlyList<string>>(files);
    }

    public Task<bool> ExistsAsync(string path, CancellationToken ct)
        => Task.FromResult(File.Exists(Resolve(path)));

    public Task DeleteAsync(string path, CancellationToken ct)
    {
        File.Delete(Resolve(path));
        return Task.CompletedTask;
    }

    private string Resolve(string path)
    {
        if (string.IsNullOrWhiteSpace(path)
            || path.Contains('\\')
            || path.Contains(':')
            || path.StartsWith('/'))
        {
            throw new ArgumentException($"Path must be relative with forward slashes: '{path}'.", nameof(path));
        }

        foreach (var segment in path.Split('/'))
        {
            if (segment is "" or "." or "..")
            {
                throw new ArgumentException($"Path escapes or is malformed: '{path}'.", nameof(path));
            }
        }

        var full = Path.GetFullPath(Path.Combine(_root, path));
        if (!full.StartsWith(_prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Path escapes the store root: '{path}'.", nameof(path));
        }

        return full;
    }
}
