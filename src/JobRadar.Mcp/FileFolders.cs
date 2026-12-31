using System.Globalization;
using JobRadar.App.Applications;

namespace JobRadar.Mcp;

/// <summary>A file <see cref="FileFolders.Find"/> listed: full path, size, and last write in the user's zone.</summary>
public sealed record FoundFile(string Path, long SizeBytes, string Modified);

/// <summary>
/// What <see cref="FileFolders.Find"/> returned: the newest matches (at most 50), whether more matched, and whether the
/// walk stopped at the entry cap before seeing everything.
/// </summary>
public sealed record FoundFiles(IReadOnlyList<FoundFile> Files, bool MoreMatches, bool WalkStopped);

/// <summary>
/// The folders the connector may read files from, set by the user with <c>--file-folders</c>, and the rules a path must
/// pass. A link (symlink or junction: <see cref="FileSystemInfo.LinkTarget"/> is set) is never followed. The ReparsePoint
/// attribute alone does not make a link: OneDrive sets it on ordinary folders. A bad setting never throws here; it is
/// dropped from <see cref="Usable"/>, which is worked out afresh on each use so folders made or removed later count.
/// </summary>
public sealed class FileFolders
{
    public const int MaxFound = 50;
    public const int DefaultWalkCap = 10_000;

    private static readonly string[] Extensions = [".pdf", ".docx", ".txt", ".md"];

    private const string NotFullMessage = "path must be a full path such as C:\\Folder\\file.pdf.";

    private readonly IReadOnlyList<string> _given;
    private readonly Func<FileSystemInfo, bool> _isLink;
    private readonly int _walkCap;

    public FileFolders(IReadOnlyList<string> given, Func<FileSystemInfo, bool>? isLink = null)
        : this(given, isLink, DefaultWalkCap)
    {
    }

    /// <summary>As the public constructor, with the walk cap set (tests use a small one).</summary>
    internal FileFolders(IReadOnlyList<string> given, Func<FileSystemInfo, bool>? isLink, int walkCap)
    {
        ArgumentNullException.ThrowIfNull(given);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(walkCap);
        _given = [.. given];
        _isLink = isLink ?? IsRealLink;
        _walkCap = walkCap;
    }

    public string NoneMessage =>
        "No file folders are set. In Claude Desktop, open Settings, Extensions, Job Radar tracker and pick the folders under File folders; for Claude Code add --file-folders \"<folder>\" to the job-radar command (docs/mcp.md).";

    /// <summary>The entries really given (not blank and not a Claude Desktop placeholder), usable or not.</summary>
    public IReadOnlyList<string> Given => [.. _given.Where(McpSettings.IsGiven)];

    /// <summary>
    /// The refusal when no folder is usable: <see cref="NoneMessage"/> when none was given, otherwise how many given folders
    /// were skipped, then <see cref="NoneMessage"/>.
    /// </summary>
    public string NoneUsableMessage
    {
        get
        {
            var given = Given.Count;
            return given == 0
                ? NoneMessage
                : $"None of the {given} file folders given can be used (a drive root, your user folder, a missing folder or a link is skipped). {NoneMessage}";
        }
    }

    /// <summary>
    /// The given folders that may be used: really given (not a Claude Desktop placeholder), fully qualified, not a device
    /// path, not a drive or share root, not the user profile folder or a folder holding it, an existing directory and not a
    /// link. Full paths without a trailing separator, duplicates removed.
    /// </summary>
    public IReadOnlyList<string> Usable
    {
        get
        {
            var profile = Trimmed(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            var usable = new List<string>();
            foreach (var entry in _given)
            {
                try
                {
                    if (!McpSettings.IsGiven(entry) || !IsPlainFullPath(entry))
                    {
                        continue;
                    }

                    var full = Path.GetFullPath(entry);
                    if (!IsPlainFullPath(full))
                    {
                        continue;
                    }

                    var trimmed = Trimmed(full);
                    var root = Path.GetPathRoot(trimmed);
                    if (root is null || string.Equals(Trimmed(root), trimmed, StringComparison.OrdinalIgnoreCase)
                        || (profile.Length > 0 && (string.Equals(profile, trimmed, StringComparison.OrdinalIgnoreCase)
                            || profile.StartsWith(trimmed + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                        || !Directory.Exists(trimmed)
                        || _isLink(new DirectoryInfo(trimmed))
                        || usable.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    usable.Add(trimmed);
                }
                catch (Exception)
                {
                    // A setting that cannot even be examined is dropped; it must never stop the connector.
                }
            }

            return usable;
        }
    }

    /// <summary>
    /// The file at <paramref name="path"/>, after checking it is a full path inside an allowed folder, that neither it nor
    /// any folder between the allowed folder and it is a link, and that it exists. Refuses with
    /// <see cref="TrackerRuleException"/> naming the rule that failed.
    /// </summary>
    public FileInfo Resolve(string path)
    {
        if (!IsPlainFullPath(path))
        {
            throw new TrackerRuleException(NotFullMessage);
        }

        var usable = Usable;
        if (usable.Count == 0)
        {
            throw new TrackerRuleException(NoneUsableMessage);
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new TrackerRuleException(NotFullMessage);
        }

        if (!IsPlainFullPath(full))
        {
            throw new TrackerRuleException(NotFullMessage);
        }

        var folder = usable.FirstOrDefault(f => full.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            ?? throw new TrackerRuleException($"That file is not inside an allowed folder: {string.Join("; ", usable)}.");

        // The allowed folder itself, then each folder below it, then the file: none may be a link.
        var parts = full[(folder.Length + 1)..].Split(Path.DirectorySeparatorChar);
        var current = folder;
        if (IsLinkOrUnknown(new DirectoryInfo(current)))
        {
            throw new TrackerRuleException($"Links are not followed: {full}.");
        }

        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            FileSystemInfo info = i == parts.Length - 1 ? new FileInfo(current) : new DirectoryInfo(current);
            if (IsLinkOrUnknown(info))
            {
                throw new TrackerRuleException($"Links are not followed: {full}.");
            }
        }

        var file = new FileInfo(full);
        return file.Exists ? file : throw new TrackerRuleException($"No file at {full}.");
    }

    /// <summary>
    /// PDF, DOCX, TXT and MD files in the usable folders and below whose file name contains <paramref name="name"/>
    /// (case-insensitive; every such file when blank), newest first, at most <see cref="MaxFound"/>. Walks breadth-first,
    /// never entering a link; every folder and file looked at counts toward the walk cap. Unreadable entries are skipped.
    /// </summary>
    public FoundFiles Find(string? name, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var usable = Usable;
        if (usable.Count == 0)
        {
            throw new TrackerRuleException(NoneUsableMessage);
        }

        var filter = string.IsNullOrWhiteSpace(name) ? null : name;
        var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = false };
        var kept = new List<FileInfo>();
        var queue = new Queue<DirectoryInfo>(usable.Select(f => new DirectoryInfo(f)));
        var looked = 0;
        var stopped = false;

        while (queue.Count > 0 && !stopped)
        {
            var dir = queue.Dequeue();
            if (++looked > _walkCap)
            {
                stopped = true;
                break;
            }

            IEnumerator<FileSystemInfo> entries;
            try
            {
                entries = dir.EnumerateFileSystemInfos("*", options).GetEnumerator();
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                continue;
            }

            using (entries)
            {
                while (true)
                {
                    try
                    {
                        if (!entries.MoveNext())
                        {
                            break;
                        }
                    }
                    catch (Exception e) when (e is UnauthorizedAccessException or IOException)
                    {
                        break;
                    }

                    if (++looked > _walkCap)
                    {
                        stopped = true;
                        break;
                    }

                    try
                    {
                        var entry = entries.Current;
                        if (entry is DirectoryInfo sub)
                        {
                            if (!_isLink(sub))
                            {
                                queue.Enqueue(sub);
                            }
                        }
                        else if (entry is FileInfo file
                            && Extensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase)
                            && (filter is null || file.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                            && !_isLink(file))
                        {
                            _ = file.Length; // read now so an unreadable file is skipped here, not later
                            kept.Add(file);
                        }
                    }
                    catch (Exception e) when (e is UnauthorizedAccessException or IOException)
                    {
                        // Skipped: gone or unreadable since it was listed.
                    }
                }
            }
        }

        var files = kept
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ThenBy(f => f.FullName, StringComparer.OrdinalIgnoreCase)
            .Take(MaxFound)
            .Select(f => new FoundFile(
                f.FullName,
                f.Length,
                TimeZoneInfo.ConvertTimeFromUtc(f.LastWriteTimeUtc, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)))
            .ToList();
        return new FoundFiles(files, kept.Count > MaxFound, stopped);
    }

    /// <summary>
    /// Fully qualified, not a device path (<c>\\?\</c>, <c>\\.\</c>, <c>\??\</c>, with either slash), and no colon past the
    /// drive letter (no alternate data streams).
    /// </summary>
    private static bool IsPlainFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            return false;
        }

        var head = path.Length >= 4 ? path[..4].Replace('/', '\\') : path.Replace('/', '\\');
        if (head is "\\\\?\\" or "\\\\.\\" or "\\??\\")
        {
            return false;
        }

        return path.IndexOf(':', 2) < 0;
    }

    private bool IsLinkOrUnknown(FileSystemInfo info)
    {
        try
        {
            return _isLink(info);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return true; // cannot tell: refuse rather than risk following one
        }
    }

    /// <summary>A symlink or junction. The attribute check only skips the link lookup for ordinary entries.</summary>
    private static bool IsRealLink(FileSystemInfo info)
        => info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget is not null;

    private static string Trimmed(string path) => path.Length == 0 ? path : Path.TrimEndingDirectorySeparator(path);
}
