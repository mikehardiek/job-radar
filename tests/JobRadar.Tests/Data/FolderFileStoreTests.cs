using System.Text;
using JobRadar.Data.Files;

namespace JobRadar.Tests.Data;

public sealed class FolderFileStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jobradar-fs-" + Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static MemoryStream Bytes(string s) => new(Encoding.UTF8.GetBytes(s));

    [Theory]
    [InlineData("../x")]
    [InlineData("a/../../x")]
    [InlineData("C:/x")]
    [InlineData("/x")]
    [InlineData("a\\b")]
    [InlineData("")]
    public async Task Folder_store_rejects_path_escape(string path)
    {
        var store = new FolderFileStore(_root);
        await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAsync(path, Bytes("x"), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ExistsAsync(path, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteAsync(path, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.OpenReadAsync(path, Ct));
    }

    [Fact]
    public async Task Folder_store_round_trips_lists_and_deletes()
    {
        var store = new FolderFileStore(_root);
        await store.WriteAsync("one/b.txt", Bytes("bee"), Ct);
        await store.WriteAsync("one/a.txt", Bytes("ay"), Ct);
        await store.WriteAsync("two/c.txt", Bytes("sea"), Ct);

        Assert.True(await store.ExistsAsync("one/a.txt", Ct));
        Assert.False(await store.ExistsAsync("one/missing.txt", Ct));

        await using (var read = await store.OpenReadAsync("one/b.txt", Ct))
        using (var reader = new StreamReader(read))
        {
            Assert.Equal("bee", await reader.ReadToEndAsync(Ct));
        }

        Assert.Equal(["one/a.txt", "one/b.txt"], await store.ListAsync("one", Ct));
        Assert.Empty(await store.ListAsync("nothing", Ct));

        await store.DeleteAsync("one/a.txt", Ct);
        Assert.False(await store.ExistsAsync("one/a.txt", Ct));
        await store.DeleteAsync("one/a.txt", Ct); // missing is not an error
    }

    private static async Task AssertWorksAsync(FolderFileStore store)
    {
        await store.WriteAsync("bk/one.txt", Bytes("one"), Ct);
        Assert.True(await store.ExistsAsync("bk/one.txt", Ct));
        await using (var read = await store.OpenReadAsync("bk/one.txt", Ct))
        using (var reader = new StreamReader(read))
        {
            Assert.Equal("one", await reader.ReadToEndAsync(Ct));
        }

        Assert.Equal(["bk/one.txt"], await store.ListAsync("bk", Ct));
        Assert.Equal(["bk/one.txt"], await store.ListAsync("", Ct));
    }

    [Fact]
    public async Task Root_with_a_trailing_separator_works()
    {
        Directory.CreateDirectory(_root);
        await AssertWorksAsync(new FolderFileStore(_root + Path.DirectorySeparatorChar));
        await AssertWorksAsync(new FolderFileStore(_root + Path.AltDirectorySeparatorChar));
        await Assert.ThrowsAsync<ArgumentException>(() => new FolderFileStore(_root + Path.DirectorySeparatorChar).ExistsAsync("../x", Ct));
    }

    [Fact]
    public async Task Drive_root_works()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Drive roots are a Windows concept.");
        }

        // Map the temp folder to a free drive letter so the store's root is a real drive root (X:\).
        Directory.CreateDirectory(_root);
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        var letter = "ZYXWVUTSRQPONM".FirstOrDefault(c => !used.Contains(c));
        if (letter == default || Subst($"{letter}: \"{_root}\"") != 0)
        {
            Assert.Skip("No free drive letter, or subst is unavailable.");
        }

        try
        {
            await AssertWorksAsync(new FolderFileStore($"{letter}:\\"));
            Assert.True(File.Exists(Path.Combine(_root, "bk", "one.txt")));
        }
        finally
        {
            Subst($"{letter}: /d");
        }
    }

    private static int Subst(string arguments)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("subst", arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.WaitForExit();
        return process.ExitCode;
    }
}
