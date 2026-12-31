using JobRadar.App.Runs;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobRadar.Tests.Runs;

/// <summary>The real Windows starter, run on a harmless command (never the worker).</summary>
public sealed class WindowsRunProcessStarterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"jr-starter-{Guid.NewGuid():N}");

    public WindowsRunProcessStarterTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Child_output_goes_to_the_log_file()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The starter uses Windows process APIs.");
        var cmd = Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows", "System32", "cmd.exe");
        var log = Path.Combine(_dir, "run.log");

        // Through the interface, as the connector calls it.
        IRunProcessStarter starter = new WindowsRunProcessStarter(NullLogger<WindowsRunProcessStarter>.Instance);
        using (var process = starter.Start(new RunStartRequest(cmd, "/c echo jr-started", _dir, log)))
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!process.HasExited && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }

            Assert.True(process.HasExited);
            Assert.Equal(0, process.ExitCode);
        }

        using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        Assert.Contains("jr-started", await reader.ReadToEndAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public void Command_line_quotes_the_worker_and_asks_for_on_demand()
    {
        Assert.Equal("run --trigger on_demand", RunStarter.Arguments);
        Assert.Equal("\"C:\\Program Files\\job radar\\jobradar.exe\" run --trigger on_demand",
            WindowsRunProcessStarter.CommandLine(@"C:\Program Files\job radar\jobradar.exe", RunStarter.Arguments));
        Assert.Throws<ArgumentException>(() => WindowsRunProcessStarter.CommandLine("C:\\bad\"name.exe", RunStarter.Arguments));
    }

    [Fact]
    public void Log_path_is_run_now_and_the_local_timestamp_under_logs()
    {
        var local = new DateTimeOffset(2026, 12, 2, 1, 5, 9, TimeSpan.FromHours(-6));
        Assert.Equal(Path.Combine(@"C:\logs", "run-now-20261202-010509.log"), RunLogs.PathFor(@"C:\logs", local));
    }
}
