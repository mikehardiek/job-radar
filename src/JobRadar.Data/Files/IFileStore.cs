namespace JobRadar.Data.Files;

/// <summary>Minimal file storage. Paths are relative and use forward slashes.</summary>
public interface IFileStore
{
    Task WriteAsync(string path, Stream content, CancellationToken ct);

    /// <summary>Creates (or replaces) the file and returns a writable stream, so large content can be streamed in.</summary>
    Task<Stream> OpenWriteAsync(string path, CancellationToken ct);

    Task<Stream> OpenReadAsync(string path, CancellationToken ct);

    /// <summary>Returns the relative paths of all files under <paramref name="prefix"/>, ordinally sorted.</summary>
    Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken ct);

    Task<bool> ExistsAsync(string path, CancellationToken ct);

    /// <summary>Deletes the file if it exists; a missing file is not an error.</summary>
    Task DeleteAsync(string path, CancellationToken ct);
}
