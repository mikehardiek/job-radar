using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace JobRadar.Tests.Mcp;

/// <summary>
/// Pins the whole tools/list result (names, titles, descriptions, input schemas, annotations) to
/// <c>tests/JobRadar.Tests/Mcp/tools-list.json</c>. A change is a deliberate diff: run this class with
/// <c>JOBRADAR_UPDATE_TOOLS=1</c> to rewrite the file, then read the diff.
/// </summary>
public sealed class ToolListSnapshotTests : IDisposable
{
    private readonly string _appDir = Path.Combine(Path.GetTempPath(), $"jr-mcp-snap-{Guid.NewGuid():N}");

    public ToolListSnapshotTests() => Directory.CreateDirectory(Path.Combine(_appDir, "mcp"));

    public void Dispose() => Directory.Delete(_appDir, recursive: true);

    private static string SnapshotFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JobRadar.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return Path.Combine(dir.FullName, "tests", "JobRadar.Tests", "Mcp", "tools-list.json");
    }

    [Fact]
    public async Task Tool_list_matches_the_snapshot()
    {
        using var host = JobRadar.Mcp.Program.Build(["--no-user-config"], Path.Combine(_appDir, "mcp"));
        var tools = host.Services.GetServices<McpServerTool>()
            .Select(t => t.ProtocolTool)
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .Select(t => new { t.Name, t.Title, t.Description, t.InputSchema, t.Annotations })
            .ToArray();
        var live = JsonSerializer.Serialize(tools, new JsonSerializerOptions(McpJsonUtilities.DefaultOptions) { WriteIndented = true })
            .ReplaceLineEndings("\n") + "\n";
        var path = SnapshotFile();
        if (Environment.GetEnvironmentVariable("JOBRADAR_UPDATE_TOOLS") == "1")
        {
            await File.WriteAllTextAsync(path, live, TestContext.Current.CancellationToken);
        }

        Assert.True(File.Exists(path), $"{path} is missing; run this test with JOBRADAR_UPDATE_TOOLS=1 to write it.");
        var committed = (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).ReplaceLineEndings("\n");
        Assert.Equal(committed, live);
    }
}
