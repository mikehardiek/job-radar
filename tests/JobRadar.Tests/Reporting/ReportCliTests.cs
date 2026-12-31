using System.Text.Json;
using JobRadar.Ingest;
using JobRadar.Tests.Ingest;
using JobRadar.Tests.Screening;

namespace JobRadar.Tests.Reporting;

/// <summary><c>report write</c> and the report step of <c>run</c>, through the CLI. No model is involved.</summary>
public sealed class ReportCliTests : ScreenCliTestBase
{
    [Fact, Trait("Category", "Integration")]
    public async Task Report_write_creates_file()
    {
        using var w = await WorldAsync();
        Ingest(w);
        var file = Path.Combine(w.Root, "report.md");

        var (code, output, err) = TestCli.Run(Settings(w), "report", "write", "--to", file, "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        Assert.Contains("report write: wrote run", output);
        var text = File.ReadAllText(file);
        Assert.StartsWith("# Job Radar report\n", text, StringComparison.Ordinal);
        Assert.Contains("## Ranked jobs", text);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Report_write_twice_gives_identical_files()
    {
        using var w = await WorldAsync();
        Ingest(w);
        var a = Path.Combine(w.Root, "a.md");
        var b = Path.Combine(w.Root, "b.md");
        Assert.Equal(0, TestCli.Run(Settings(w), "report", "write", "--to", a, "--connection", w.ConnectionString).Code);
        Assert.Equal(0, TestCli.Run(Settings(w), "report", "write", "--to", b, "--connection", w.ConnectionString).Code);
        Assert.Equal(File.ReadAllBytes(a), File.ReadAllBytes(b));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Report_write_refuses_bad_path()
    {
        using var w = await WorldAsync();
        Ingest(w);
        var file = Path.Combine(w.Root, "missing-folder", "report.md");

        var (code, _, err) = TestCli.Run(Settings(w), "report", "write", "--to", file, "--connection", w.ConnectionString);

        Assert.Equal(1, code);
        Assert.Contains("the folder does not exist", err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Report_write_refuses_without_a_run()
    {
        using var w = await WorldAsync();
        var (code, _, err) = TestCli.Run(Settings(w), "report", "write", "--to", Path.Combine(w.Root, "r.md"), "--connection", w.ConnectionString);
        Assert.Equal(1, code);
        Assert.Contains("No run found", err);
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Report_write_refuses_when_run_lock_is_held()
    {
        using var w = await WorldAsync();
        Ingest(w);
        await using var held = await RunLock.TryAcquireAsync(w.ConnectionString, Ct);
        Assert.NotNull(held);
        var file = Path.Combine(w.Root, "report.md");

        var (code, _, err) = TestCli.Run(Settings(w), "report", "write", "--to", file, "--connection", w.ConnectionString);

        Assert.Equal(1, code);
        Assert.Contains(IngestRun.BusyMessage, err);
        Assert.False(File.Exists(file));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Run_writes_report_when_path_set()
    {
        using var w = await WorldAsync();
        var file = Path.Combine(w.Root, "run-report.md");

        var (code, _, err) = TestCli.Run(Settings(w, ("Report:Path", file)), "run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        var run = await LastRunAsync(w);
        Assert.Contains($"Run {run.Id} (succeeded)", File.ReadAllText(file));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Run_report_failure_records_error_and_keeps_exit_code()
    {
        using var w = await WorldAsync();
        var file = Path.Combine(w.Root, "no-such-folder", "run-report.md");

        var (code, _, err) = TestCli.Run(Settings(w, ("Report:Path", file)), "run", "--connection", w.ConnectionString);

        Assert.True(code == 0, err);
        var run = await LastRunAsync(w);
        using var counts = JsonDocument.Parse(run.CountsJson!);
        Assert.True(counts.RootElement.TryGetProperty(IngestRun.ReportErrorKey, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error.GetString()));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task Bad_report_top_setting_is_rejected()
    {
        using var w = await WorldAsync();
        var (code, _, err) = TestCli.Run(Settings(w, ("Report:Top", "0")), "report", "write", "--to", Path.Combine(w.Root, "r.md"),
            "--connection", w.ConnectionString);
        Assert.Equal(1, code);
        Assert.Contains("Report:Top", err);
    }
}
