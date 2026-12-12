using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace VrInputRelay.Core;

/// <summary>How to run the CLI: an executable, its arguments, and its environment.</summary>
public sealed record CliCommand(
    string Executable,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string?>? Environment = null);

/// <summary>Starts the CLI as a child process that cannot outlive this app.</summary>
public sealed class CliLauncher(Func<CliCommand> locate) : ICliLauncher
{
    /// <inheritdoc />
    public ICliProcess Launch(Action<string> onErrorLine) => CliProcess.Start(locate(), onErrorLine);
}

/// <summary>
/// A CLI child process with redirected, UTF-8 standard streams. It runs in a job
/// object that kills the CLI and the native helper it starts if this app exits
/// without shutting them down.
/// </summary>
public sealed class CliProcess : ICliProcess
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Process process;
    private readonly JobObject? job;
    private readonly TaskCompletionSource<int> exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private CliProcess(Process process, JobObject? job)
    {
        this.process = process;
        this.job = job;
    }

    /// <inheritdoc />
    public int Id => process.Id;

    /// <inheritdoc />
    public Task<int> Exited => exited.Task;

    /// <summary>Starts a command. Throws <see cref="CliLaunchException"/> if it cannot start.</summary>
    public static CliProcess Start(CliCommand command, Action<string> onErrorLine)
    {
        var info = new ProcessStartInfo(command.Executable)
        {
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Utf8,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            UseShellExecute = false,
            WorkingDirectory = command.WorkingDirectory
        };
        foreach (var argument in command.Arguments)
            info.ArgumentList.Add(argument);
        if (command.Environment is not null)
        {
            foreach (var (name, value) in command.Environment)
            {
                if (value is null)
                    info.Environment.Remove(name);
                else
                    info.Environment[name] = value;
            }
        }

        var process = new Process { EnableRaisingEvents = true, StartInfo = info };
        process.ErrorDataReceived += (_, line) =>
        {
            if (line.Data is not null)
                onErrorLine(line.Data);
        };

        try
        {
            process.Start();
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            process.Dispose();
            throw new CliLaunchException(new Problem(
                "CliNotStarted",
                $"The forwarding service could not start: {error.Message}",
                ["Check that Node.js is installed and on PATH.", "Run `npm install` in the repository."]));
        }

        var job = JobObject.TryCreateKillOnClose();
        job?.TryAssign(process);
        var cli = new CliProcess(process, job);
        process.Exited += (_, _) => cli.OnExited();
        process.StandardInput.NewLine = "\n";
        process.StandardInput.AutoFlush = false;
        process.BeginErrorReadLine();
        if (process.HasExited)
            cli.OnExited();
        return cli;
    }

    /// <inheritdoc />
    public Task<string?> ReadLineAsync(CancellationToken cancellationToken = default) =>
        process.StandardOutput.ReadLineAsync(cancellationToken).AsTask();

    /// <inheritdoc />
    public async Task WriteLineAsync(string line, CancellationToken cancellationToken = default)
    {
        await process.StandardInput.WriteLineAsync(line.AsMemory(), cancellationToken);
        await process.StandardInput.FlushAsync(cancellationToken);
    }

    /// <inheritdoc />
    public void CloseInput()
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            /* The process already exited. */
        }
    }

    /// <inheritdoc />
    public void Kill()
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            /* Already exited. */
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        /* Closing the job kills anything still running in it, including the helper. */
        job?.Dispose();
        process.Dispose();
    }

    private void OnExited()
    {
        int code;
        try
        {
            code = process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            code = -1;
        }
        exited.TrySetResult(code);
    }
}

/// <summary>A Windows job object that kills its processes when its handle closes.</summary>
internal sealed partial class JobObject : IDisposable
{
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;

    private nint handle;

    private JobObject(nint handle) => this.handle = handle;

    public static JobObject? TryCreateKillOnClose()
    {
        nint handle = CreateJobObjectW(0, null);
        if (handle == 0)
            return null;

        var limits = new ExtendedLimit { Basic = new BasicLimit { LimitFlags = KillOnJobClose } };
        if (!SetInformationJobObject(handle, ExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimit>()))
        {
            CloseHandle(handle);
            return null;
        }
        return new JobObject(handle);
    }

    public bool TryAssign(Process process)
    {
        try
        {
            return AssignProcessToJobObject(handle, process.Handle);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        nint current = Interlocked.Exchange(ref handle, 0);
        if (current != 0)
            CloseHandle(current);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimit
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimit
    {
        public BasicLimit Basic;
        public IoCounters Io;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateJobObjectW(nint attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(nint job, int infoClass, ref ExtendedLimit info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, nint process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
