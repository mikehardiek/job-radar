using System.Collections.Concurrent;
using System.Text.Json;
using JobRadar.Tests.Data;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace JobRadar.Tests.Mcp;

[Trait("Category", "Integration")]
public sealed class StdioEndToEndTests : IDisposable
{
    private readonly SqlFixture _sql = new();

    public void Dispose() => _sql.Dispose();

    private static (string Command, string[] Prefix) Launcher()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "JobRadar.Mcp.exe");
        if (File.Exists(exe))
        {
            return (exe, []);
        }

        return ("dotnet", [Path.Combine(AppContext.BaseDirectory, "JobRadar.Mcp.dll")]);
    }

    /// <summary>The test's token, also cancelled after 60 seconds so a hung server fails the test instead of stalling it.</summary>
    private static CancellationTokenSource Bounded()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        return cts;
    }

    private async Task<(McpClient Client, ConcurrentQueue<string> Stderr)> StartAsync(CancellationToken ct)
    {
        var (command, prefix) = Launcher();
        var stderr = new ConcurrentQueue<string>();
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "job-radar-test",
            Command = command,
            Arguments = [.. prefix, "--no-user-config", "--connection", _sql.ConnectionString],
            ShutdownTimeout = TimeSpan.FromSeconds(10),
            StandardErrorLines = line => stderr.Enqueue(line),
        });
        var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
        return (client, stderr);
    }

    [Fact]
    public async Task Stdio_lists_tools_and_answers_a_call()
    {
        using var cts = Bounded();
        var ct = cts.Token;
        var (client, _) = await StartAsync(ct);
        await using (client)
        {
            var tools = await client.ListToolsAsync(cancellationToken: ct);
            Assert.Equal(
                ManifestTests.RegisteredToolNames().Order(StringComparer.Ordinal),
                tools.Select(t => t.Name).Order(StringComparer.Ordinal));
            Assert.Equal(48, tools.Count);
            Assert.Equal(JobRadar.Mcp.ServerInstructions.Text, client.ServerInstructions);

            var result = await client.CallToolAsync("list_applications", cancellationToken: ct);
            Assert.NotEqual(true, result.IsError);
            var text = result.Content.OfType<TextContentBlock>().Single().Text;
            using var doc = JsonDocument.Parse(text);
            Assert.True(doc.RootElement.TryGetProperty("today", out _), text);
        }
    }

    [Fact]
    public async Task Stdio_refusal_comes_back_as_an_error_with_the_rule_text()
    {
        using var cts = Bounded();
        var ct = cts.Token;
        var (client, _) = await StartAsync(ct);
        await using (client)
        {
            var added = await client.CallToolAsync(
                "add_application",
                new Dictionary<string, object?> { ["company"] = "Invented Labs", ["title"] = "Platform Engineer", ["posting_text"] = "Posting words." },
                cancellationToken: ct);
            Assert.NotEqual(true, added.IsError);
            using var doc = JsonDocument.Parse(added.Content.OfType<TextContentBlock>().Single().Text);
            var id = doc.RootElement.GetProperty("application").GetProperty("id").GetInt64();

            var refused = await client.CallToolAsync(
                "set_status",
                new Dictionary<string, object?> { ["id"] = id, ["company"] = "Sample Works", ["status"] = "interviewing" },
                cancellationToken: ct);

            Assert.True(refused.IsError);
            var text = refused.Content.OfType<TextContentBlock>().Single().Text;
            Assert.Contains($"Application {id} is at Invented Labs, not \"Sample Works\"", text, StringComparison.Ordinal);
            Assert.Contains("find_applications", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Stdio_writes_nothing_but_protocol_to_stdout()
    {
        using var cts = Bounded();
        var ct = cts.Token;
        var (client, stderr) = await StartAsync(ct);
        await using (client)
        {
            // A clean connect and list proves stdout held only protocol messages.
            Assert.NotEmpty(await client.ListToolsAsync(cancellationToken: ct));

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!stderr.Any(l => l.Contains("Connection string from")) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50, ct);
            }

            var start = Assert.Single(stderr, l => l.Contains("Connection string from"));
            Assert.Contains("argument", start);
            Assert.DoesNotContain("Integrated Security", start, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(_sql.ConnectionString, string.Join('\n', stderr));
        }
    }
}
