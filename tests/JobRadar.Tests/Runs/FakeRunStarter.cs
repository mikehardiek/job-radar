using JobRadar.App.Runs;

namespace JobRadar.Tests.Runs;

/// <summary>Records each start and hands back a process the test finishes by hand; it writes the log the real worker would.</summary>
public sealed class FakeRunStarter : IRunProcessStarter
{
    private readonly List<RunStartRequest> _starts = [];

    public IReadOnlyList<RunStartRequest> Starts
    {
        get
        {
            lock (_starts) return [.. _starts];
        }
    }

    public FakeProcess? Last { get; private set; }

    public IStartedProcess Start(RunStartRequest request)
    {
        lock (_starts) _starts.Add(request);
        File.WriteAllText(request.LogPath, "");
        Last = new FakeProcess(request.LogPath);
        return Last;
    }

    public void Reset()
    {
        lock (_starts) _starts.Clear();
        Last = null;
    }
}

public sealed class FakeProcess(string logPath) : IStartedProcess
{
    public int? ExitCode { get; private set; }

    public bool HasExited => ExitCode is not null;

    public void Write(string text) => File.AppendAllText(logPath, text);

    public void Exit(int code) => ExitCode = code;

    public void Dispose()
    {
    }
}
