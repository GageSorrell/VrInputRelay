using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VrInputRelay.Core;

/// <summary>A command failed. The problem says why and what to do.</summary>
public class ServiceProblemException(Problem problem) : Exception(problem.Message)
{
    /// <summary>The explanation shown to the user.</summary>
    public Problem Problem { get; } = problem;
}

/// <summary>The service answered a command with an error, or did not answer in time.</summary>
public sealed class ServiceCommandException(Problem problem) : ServiceProblemException(problem);

/// <summary>The service is not running, so the command was not sent or got no answer.</summary>
public sealed class ServiceUnavailableException(Problem problem) : ServiceProblemException(problem)
{
    /// <summary>The problem used when no service process is reading commands.</summary>
    public static Problem NotRunning { get; } = new(
        "ServiceUnavailable",
        "The forwarding service is not running.",
        ["Wait for it to restart, or select Retry."]);
}

/// <summary>The CLI could not be found or started.</summary>
public sealed class CliLaunchException(Problem problem) : ServiceProblemException(problem);

/// <summary>A running <c>vr-input-relay serve --json</c> process, seen as lines.</summary>
public interface ICliProcess : IDisposable
{
    /// <summary>The process id.</summary>
    int Id { get; }

    /// <summary>Completes with the exit code when the process exits.</summary>
    Task<int> Exited { get; }

    /// <summary>Reads one stdout line; null at end of output.</summary>
    Task<string?> ReadLineAsync(CancellationToken cancellationToken = default);

    /// <summary>Writes one stdin line.</summary>
    Task WriteLineAsync(string line, CancellationToken cancellationToken = default);

    /// <summary>Closes stdin, which ends the service.</summary>
    void CloseInput();

    /// <summary>Ends the process and everything it started.</summary>
    void Kill();
}

/// <summary>Starts the CLI in service mode.</summary>
public interface ICliLauncher
{
    /// <summary>
    /// Starts the service. <paramref name="onErrorLine"/> receives each stderr line.
    /// Throws <see cref="CliLaunchException"/> when the CLI cannot start.
    /// </summary>
    ICliProcess Launch(Action<string> onErrorLine);
}

/// <summary>
/// Speaks the <c>serve --json</c> protocol over one process: numbered commands on
/// stdin, and responses and events on stdout, one JSON object per line.
/// </summary>
public sealed class ServiceClient : IDisposable
{
    private readonly ICliProcess process;
    private readonly TimeSpan requestTimeout;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> pending = new();
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool closed;
    private int nextId;
    private int started;

    /// <summary>Wraps a process. Call <see cref="Start"/> after subscribing to events.</summary>
    public ServiceClient(ICliProcess process, TimeSpan requestTimeout)
    {
        this.process = process;
        this.requestTimeout = requestTimeout;
    }

    /// <summary>Raised for each event line, on the reading thread.</summary>
    public event Action<ServiceEvent>? EventReceived;

    /// <summary>Raised for lines that are not part of the protocol, on the reading thread.</summary>
    public event Action<string>? Diagnostic;

    /// <summary>Completes when the process's output ends.</summary>
    public Task Completion => completion.Task;

    /// <summary>Starts reading the process's output. Later calls do nothing.</summary>
    public ServiceClient Start()
    {
        if (Interlocked.Exchange(ref started, 1) == 0)
            _ = Task.Run(ReadAsync);
        return this;
    }

    /// <summary>
    /// Sends a command and waits for its result. Throws <see cref="ServiceCommandException"/>
    /// for an error response or a timeout and <see cref="ServiceUnavailableException"/> when
    /// the process has ended.
    /// </summary>
    public async Task<JsonElement> RequestAsync(
        string command,
        JsonObject? arguments = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        int id = Interlocked.Increment(ref nextId);
        var message = new JsonObject { ["command"] = command, ["id"] = id };
        if (arguments is not null)
        {
            foreach (var (key, value) in arguments)
                message[key] = value?.DeepClone();
        }

        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = answer;
        if (closed)
        {
            pending.TryRemove(id, out _);
            throw new ServiceUnavailableException(ServiceUnavailableException.NotRunning);
        }

        try
        {
            await writeGate.WaitAsync(cancellationToken);
            try
            {
                await process.WriteLineAsync(message.ToJsonString(), cancellationToken);
            }
            finally
            {
                writeGate.Release();
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            pending.TryRemove(id, out _);
            throw new ServiceUnavailableException(ServiceUnavailableException.NotRunning);
        }
        catch
        {
            pending.TryRemove(id, out _);
            throw;
        }

        try
        {
            return await answer.Task.WaitAsync(timeout ?? requestTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            pending.TryRemove(id, out _);
            throw new ServiceCommandException(new Problem(
                "Timeout",
                $"The forwarding service did not answer {command} in time.",
                ["Try again. If it keeps happening, turn Bluetooth off and on in Windows."]));
        }
        catch (OperationCanceledException)
        {
            pending.TryRemove(id, out _);
            throw;
        }
    }

    /// <inheritdoc />
    public void Dispose() => writeGate.Dispose();

    private async Task ReadAsync()
    {
        try
        {
            while (await process.ReadLineAsync() is { } line)
                Handle(line);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Diagnostic?.Invoke($"Reading service output failed: {error.Message}");
        }
        finally
        {
            closed = true;
            foreach (var id in pending.Keys)
            {
                if (pending.TryRemove(id, out var answer))
                    answer.TrySetException(new ServiceUnavailableException(ServiceUnavailableException.NotRunning));
            }
            completion.TrySetResult();
        }
    }

    private void Handle(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(line);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            Diagnostic?.Invoke("Ignored a service line that is not JSON.");
            return;
        }

        switch (Json.String(root, "type"))
        {
            case "response":
                int id = Json.Int(root, "id");
                if (!pending.TryRemove(id, out var answer))
                {
                    Diagnostic?.Invoke($"Ignored a response to unknown command #{id}.");
                    return;
                }
                if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
                {
                    answer.TrySetResult(root.TryGetProperty("result", out var result) ? result : default);
                }
                else
                {
                    answer.TrySetException(new ServiceCommandException(root.TryGetProperty("error", out var error)
                        ? Problem.Parse(error)
                        : new Problem("Unknown", "The command failed.")));
                }
                return;
            case "event":
                EventReceived?.Invoke(ServiceEvent.Parse(root));
                return;
            default:
                Diagnostic?.Invoke("Ignored a service line with no known type.");
                return;
        }
    }
}
