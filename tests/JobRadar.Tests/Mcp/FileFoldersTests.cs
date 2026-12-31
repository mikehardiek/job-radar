using JobRadar.App.Applications;
using JobRadar.Mcp;

namespace JobRadar.Tests.Mcp;

/// <summary>Every test works in its own temp folder with invented names, removed afterwards.</summary>
public sealed class FileFoldersTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"jr-file-folders-{Guid.NewGuid():N}");

    public FileFoldersTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        // Remove links first so the recursive delete never walks through one.
        foreach (var dir in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories).ToList())
        {
            if (new DirectoryInfo(dir).LinkTarget is not null)
            {
                Directory.Delete(dir);
            }
        }

        Directory.Delete(_root, recursive: true);
    }

    private string Dir(params string[] parts)
    {
        var path = Path.Combine([_root, .. parts]);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string Touch(string path, DateTime? modifiedUtc = null)
    {
        File.WriteAllText(path, "sample");
        if (modifiedUtc is { } when)
        {
            File.SetLastWriteTimeUtc(path, when);
        }

        return path;
    }

    private static bool MakeJunction(string link, string target)
    {
        using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            ArgumentList = { "/c", "mklink", "/J", link, target },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        if (mklink is null)
        {
            return false;
        }

        mklink.WaitForExit(10_000);
        return Directory.Exists(link) && new DirectoryInfo(link).LinkTarget is not null;
    }

    private static string Refusal(Action action) => Assert.Throws<TrackerRuleException>(action).Message;

    [Fact]
    public void Unset_desktop_placeholder_is_ignored()
    {
        var folders = new FileFolders(["${user_config.file_folders}"]);

        Assert.Empty(folders.Usable);
        Assert.Equal(folders.NoneMessage, Refusal(() => folders.Resolve(Path.Combine(_root, "cv.pdf"))));
        Assert.Equal(
            "No file folders are set. In Claude Desktop, open Settings, Extensions, Job Radar tracker and pick the folders under File folders; for Claude Code add --file-folders \"<folder>\" to the job-radar command (docs/mcp.md).",
            folders.NoneMessage);
    }

    [Fact]
    public void Relative_device_root_and_missing_folders_are_dropped()
    {
        var good = Dir("Res");
        var folders = new FileFolders(
        [
            "docs",
            "\\\\?\\C:\\x",
            "\\\\.\\C:\\x",
            "C:\\",
            Path.GetPathRoot(_root)!,
            Path.Combine(_root, "missing"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "",
            good + Path.DirectorySeparatorChar,
            good,
        ]);

        Assert.Equal([good], folders.Usable);
    }

    [Fact]
    public void Resolve_accepts_a_file_inside_and_refuses_outside_relative_and_sibling_prefix()
    {
        var res = Dir("Res");
        var sibling = Dir("Resumes2");
        var inside = Touch(Path.Combine(res, "cv.pdf"));
        Touch(Path.Combine(sibling, "cv.pdf"));
        Touch(Path.Combine(_root, "cv.pdf"));
        var folders = new FileFolders([res]);

        Assert.Equal(inside, folders.Resolve(inside).FullName);
        Assert.Equal(inside, folders.Resolve(Path.Combine(res, "sub", "..", "cv.pdf")).FullName);

        var outside = $"That file is not inside an allowed folder: {res}.";
        Assert.Equal(outside, Refusal(() => folders.Resolve(Path.Combine(sibling, "cv.pdf"))));
        Assert.Equal(outside, Refusal(() => folders.Resolve(Path.Combine(res, "..", "cv.pdf"))));
        Assert.Equal(outside, Refusal(() => folders.Resolve(res)));

        const string notFull = "path must be a full path such as C:\\Folder\\file.pdf.";
        Assert.Equal(notFull, Refusal(() => folders.Resolve("C:cv.pdf")));
        Assert.Equal(notFull, Refusal(() => folders.Resolve("cv.pdf")));
        Assert.Equal(notFull, Refusal(() => folders.Resolve("\\cv.pdf")));
        Assert.Equal(notFull, Refusal(() => folders.Resolve("\\\\?\\" + inside)));
        Assert.Equal(notFull, Refusal(() => folders.Resolve("\\\\.\\" + inside)));
        Assert.Equal(notFull, Refusal(() => folders.Resolve("\\??\\" + inside)));
        Assert.Equal(notFull, Refusal(() => folders.Resolve("//?/" + inside)));
        Assert.Equal(notFull, Refusal(() => folders.Resolve("")));

        var missing = Path.Combine(res, "nope.pdf");
        Assert.Equal($"No file at {missing}.", Refusal(() => folders.Resolve(missing)));
    }

    [Fact]
    public void Ordinary_reparse_directories_are_entered_but_links_are_not()
    {
        var res = Dir("Res");
        var linked = Dir("Res", "Linked");
        var plain = Dir("Res", "Plain");
        var under = Touch(Path.Combine(Dir("Res", "Linked", "Deep"), "hidden cv.pdf"));
        var shown = Touch(Path.Combine(plain, "shown cv.pdf"));
        var folders = new FileFolders(
            [res], info => string.Equals(info.FullName.TrimEnd(Path.DirectorySeparatorChar), linked, StringComparison.OrdinalIgnoreCase));

        var found = folders.Find("cv", TimeZoneInfo.Utc);

        Assert.Equal([shown], found.Files.Select(f => f.Path));
        Assert.Equal($"Links are not followed: {under}.", Refusal(() => folders.Resolve(under)));
        Assert.Equal(shown, folders.Resolve(shown).FullName);
    }

    [Fact]
    public void A_linked_file_is_refused()
    {
        var res = Dir("Res");
        var file = Touch(Path.Combine(res, "cv.pdf"));
        var folders = new FileFolders([res], info => info.Name == "cv.pdf");

        Assert.Equal($"Links are not followed: {file}.", Refusal(() => folders.Resolve(file)));
        Assert.Empty(folders.Find(null, TimeZoneInfo.Utc).Files);
    }

    [Fact]
    public void A_real_directory_link_is_not_entered()
    {
        var res = Dir("Res");
        var target = Dir("Elsewhere");
        var secret = Touch(Path.Combine(target, "secret.pdf"));
        var link = Path.Combine(res, "Link");
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            // Symbolic links need Developer Mode or elevation; a junction needs neither.
            if (!OperatingSystem.IsWindows() || !MakeJunction(link, target))
            {
                Assert.Skip("Neither a symbolic link nor a junction could be made here.");
            }
        }

        var folders = new FileFolders([res]);

        Assert.Empty(folders.Find(null, TimeZoneInfo.Utc).Files);
        var through = Path.Combine(link, "secret.pdf");
        Assert.Equal($"Links are not followed: {through}.", Refusal(() => folders.Resolve(through)));
        Assert.True(File.Exists(secret));

        // A link given as the allowed folder itself is not usable.
        Assert.Empty(new FileFolders([link]).Usable);
    }

    [Fact]
    public void Find_matches_names_case_insensitively_newest_first_and_caps_at_50()
    {
        var res = Dir("Res");
        var sub = Dir("Res", "Older");
        var start = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 55; i++)
        {
            var folder = i % 2 == 0 ? res : sub;
            var ext = (i % 4) switch { 0 => ".pdf", 1 => ".DOCX", 2 => ".txt", _ => ".md" };
            Touch(Path.Combine(folder, $"Resume-{i:D2}{ext}"), start.AddHours(i));
        }

        Touch(Path.Combine(res, "resume-tool.exe"), start.AddDays(10));
        Touch(Path.Combine(res, "notes.pdf"), start.AddDays(10));
        var folders = new FileFolders([res]);

        var found = folders.Find("RESUME", TimeZoneInfo.Utc);

        Assert.Equal(50, found.Files.Count);
        Assert.True(found.MoreMatches);
        Assert.False(found.WalkStopped);
        Assert.EndsWith("Resume-54.txt", found.Files[0].Path, StringComparison.Ordinal);
        Assert.Equal("2026-01-03 18:00", found.Files[0].Modified);
        Assert.Equal(6, found.Files[0].SizeBytes);
        Assert.EndsWith("Resume-05.DOCX", found.Files[^1].Path, StringComparison.Ordinal);
        Assert.DoesNotContain(found.Files, f => f.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(found.Files, f => f.Path.EndsWith("notes.pdf", StringComparison.Ordinal));

        var all = folders.Find("  ", TimeZoneInfo.Utc);
        Assert.Equal("notes.pdf", Path.GetFileName(all.Files[0].Path));
        Assert.DoesNotContain(all.Files, f => f.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Find_shows_modified_in_the_given_zone()
    {
        var res = Dir("Res");
        Touch(Path.Combine(res, "cv.pdf"), new DateTime(2026, 7, 1, 12, 30, 0, DateTimeKind.Utc));
        var zone = TimeZoneInfo.CreateCustomTimeZone("Minus5", TimeSpan.FromHours(-5), "Minus5", "Minus5");

        Assert.Equal("2026-07-01 07:30", new FileFolders([res]).Find(null, zone).Files.Single().Modified);
    }

    [Fact]
    public void Find_stops_after_ten_thousand_entries()
    {
        var res = Dir("Res");
        for (var i = 0; i < 10; i++)
        {
            Touch(Path.Combine(res, $"cv-{i}.pdf"));
        }

        var stopped = new FileFolders([res], isLink: null, walkCap: 5).Find(null, TimeZoneInfo.Utc);
        Assert.True(stopped.WalkStopped);
        Assert.True(stopped.Files.Count < 10);

        var whole = new FileFolders([res]).Find(null, TimeZoneInfo.Utc);
        Assert.False(whole.WalkStopped);
        Assert.Equal(10, whole.Files.Count);
    }

    [Fact]
    public void Find_and_resolve_with_no_folders_refuse_with_setup_help()
    {
        var folders = new FileFolders([]);

        Assert.Equal(folders.NoneMessage, Refusal(() => folders.Find(null, TimeZoneInfo.Utc)));
    }

    [Fact]
    public void Given_folders_none_usable_say_how_many_were_skipped()
    {
        var folders = new FileFolders(["C:\\", Path.Combine(_root, "missing")]);
        var expected = "None of the 2 file folders given can be used (a drive root, your user folder, a missing folder or a link is skipped). "
            + folders.NoneMessage;

        Assert.Equal(expected, Refusal(() => folders.Find(null, TimeZoneInfo.Utc)));
        Assert.Equal(expected, Refusal(() => folders.Resolve(Path.Combine(_root, "cv.pdf"))));
    }

    [Fact]
    public void Only_the_placeholder_or_nothing_keeps_the_setup_message()
    {
        var placeholder = new FileFolders(["${user_config.file_folders}"]);
        var empty = new FileFolders([]);

        Assert.Equal(placeholder.NoneMessage, Refusal(() => placeholder.Find(null, TimeZoneInfo.Utc)));
        Assert.Equal(empty.NoneMessage, Refusal(() => empty.Resolve(Path.Combine(_root, "cv.pdf"))));
    }

    [Fact]
    public void A_folder_holding_the_user_profile_is_dropped()
    {
        var profile = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var parent = Path.GetDirectoryName(profile)!;
        Assert.True(Directory.Exists(parent));
        Assert.NotEqual(Path.GetPathRoot(parent), parent);
        var good = Dir("Res");

        var folders = new FileFolders([parent, parent + Path.DirectorySeparatorChar, good]);

        Assert.Equal([good], folders.Usable);
    }
}
