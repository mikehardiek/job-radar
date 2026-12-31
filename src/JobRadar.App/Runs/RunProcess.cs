namespace JobRadar.App.Runs;

/// <summary>One process to start, with stdout and stderr going to <c>LogPath</c>.</summary>
public sealed record RunStartRequest(string FileName, string Arguments, string WorkingDirectory, string LogPath);

/// <summary>The operating-system side of starting a run; tests replace it so no test starts a process.</summary>
public interface IRunProcessStarter
{
    IStartedProcess Start(RunStartRequest request);
}

public interface IStartedProcess : IDisposable
{
    bool HasExited { get; }

    /// <summary>The exit code once the process has exited, else null.</summary>
    int? ExitCode { get; }
}
