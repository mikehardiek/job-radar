using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace JobRadar.App.Runs;

/// <summary>
/// Starts the worker with <c>CreateProcess</c> and <c>CREATE_BREAKAWAY_FROM_JOB</c>, so the run outlives the web host when the
/// scheduled task that hosts it stops (Task Scheduler places the host in a job object). <c>cmd /c start</c> was not used: it
/// does not leave the job, and it would put the paths through cmd's parsing. When the job refuses breakaway (access denied)
/// the start is retried inside the job and a warning is logged. The log file is the child's stdout and stderr; it is the only
/// handle the child inherits (a handle list), and the child gets no window.
/// </summary>
public sealed class WindowsRunProcessStarter(ILogger<WindowsRunProcessStarter> logger) : IRunProcessStarter
{
    private const uint CreateBreakawayFromJob = 0x01000000;
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const int StartfUseStdHandles = 0x00000100;
    private const int ErrorAccessDenied = 5;
    private const uint HandleFlagInherit = 0x1;
    private static readonly IntPtr ProcThreadAttributeHandleList = 0x20002;

    /// <summary>The command line: the worker path quoted, then the arguments. A path with a quote in it is refused.</summary>
    public static string CommandLine(string fileName, string arguments)
    {
        if (fileName.Contains('"', StringComparison.Ordinal))
        {
            throw new ArgumentException("The worker path cannot contain a quote.", nameof(fileName));
        }

        return $"\"{fileName}\" {arguments}";
    }

    [SupportedOSPlatform("windows")]
    public IStartedProcess Start(RunStartRequest request)
    {
        var commandLine = CommandLine(request.FileName, request.Arguments);
        using var log = new FileStream(request.LogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var handle = log.SafeFileHandle.DangerousGetHandle();
        if (!SetHandleInformation(handle, HandleFlagInherit, HandleFlagInherit))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        if (TryCreate(commandLine, request.WorkingDirectory, handle, breakaway: true, out var info, out var error))
        {
            return new StartedProcess(info);
        }

        if (error == ErrorAccessDenied && TryCreate(commandLine, request.WorkingDirectory, handle, breakaway: false, out info, out error))
        {
            logger.LogWarning("The host's job object does not allow breakaway; the run started inside it and stops if the host's task stops.");
            return new StartedProcess(info);
        }

        throw new Win32Exception(error);
    }

    private static bool TryCreate(string commandLine, string workingDirectory, IntPtr logHandle, bool breakaway, out ProcessInformation info, out int error)
    {
        // A one-entry handle list: the child inherits the log handle and nothing else the host has open.
        var size = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        var attributes = Marshal.AllocHGlobal(size);
        var handles = Marshal.AllocHGlobal(IntPtr.Size);
        var initialized = false;
        try
        {
            Marshal.WriteIntPtr(handles, logHandle);
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
            {
                info = default;
                error = Marshal.GetLastWin32Error();
                return false;
            }

            initialized = true;
            if (!UpdateProcThreadAttribute(attributes, 0, ProcThreadAttributeHandleList, handles, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            {
                info = default;
                error = Marshal.GetLastWin32Error();
                return false;
            }

            var startup = new StartupInfoEx
            {
                StartupInfo = new StartupInfo
                {
                    cb = Marshal.SizeOf<StartupInfoEx>(),
                    dwFlags = StartfUseStdHandles,
                    hStdInput = IntPtr.Zero,
                    hStdOutput = logHandle,
                    hStdError = logHandle,
                },
                lpAttributeList = attributes,
            };
            var flags = CreateNoWindow | CreateUnicodeEnvironment | ExtendedStartupInfoPresent | (breakaway ? CreateBreakawayFromJob : 0);
            var mutableCommandLine = new StringBuilder(commandLine);
            if (CreateProcessW(null, mutableCommandLine, IntPtr.Zero, IntPtr.Zero, true, flags, IntPtr.Zero, workingDirectory, ref startup, out info))
            {
                CloseHandle(info.hThread);
                error = 0;
                return true;
            }

            error = Marshal.GetLastWin32Error();
            return false;
        }
        finally
        {
            if (initialized)
            {
                DeleteProcThreadAttributeList(attributes);
            }

            Marshal.FreeHGlobal(handles);
            Marshal.FreeHGlobal(attributes);
        }
    }

    private sealed class StartedProcess(ProcessInformation info) : IStartedProcess
    {
        private readonly SafeProcessHandle _handle = new(info.hProcess, ownsHandle: true);

        public bool HasExited => WaitForSingleObject(_handle, 0) == 0;

        public int? ExitCode => HasExited && GetExitCodeProcess(_handle, out var code) ? unchecked((int)code) : null;

        public void Dispose() => _handle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        string? lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles,
        uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory, ref StartupInfoEx lpStartupInfo, out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle hProcess, out uint lpExitCode);
}
