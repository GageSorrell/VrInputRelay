using System.Text.Json;
using System.Text.Json.Nodes;

namespace VrInputRelay.Core;

/// <summary>Where the supervised service is in its life.</summary>
public enum ServiceLifecycle
{
    /// <summary>Not started, or shut down.</summary>
    Stopped,

    /// <summary>Starting for the first time, or after Retry.</summary>
    Starting,

    /// <summary>Reading commands.</summary>
    Ready,

    /// <summary>Exited unexpectedly; starting again after a delay.</summary>
    Restarting,

    /// <summary>Cannot run until the user retries.</summary>
    Failed,

    /// <summary>Ending capture and stopping the helper before the app exits.</summary>
    ShuttingDown
}

/// <summary>The forwarding service as the view model sees it.</summary>
public interface IForwarderService
{
    /// <summary>The current lifecycle state.</summary>
    ServiceLifecycle Lifecycle { get; }

    /// <summary>Raised when <see cref="Lifecycle"/> changes, with the reason for a restart or failure.</summary>
    event Action<ServiceLifecycle, Problem?>? LifecycleChanged;

    /// <summary>Raised for each service event, on a background thread.</summary>
    event Action<ServiceEvent>? EventReceived;

    /// <summary>Raised with private diagnostic text, on a background thread. Never contains keystrokes.</summary>
    event Action<string, string>? Diagnostic;

    /// <summary>Starts the service. Failures are reported through <see cref="LifecycleChanged"/>.</summary>
    Task StartAsync();

    /// <summary>Starts the service again after it failed.</summary>
    Task RestartAsync();

    /// <summary>Sends a command to the running service.</summary>
    Task<JsonElement> RequestAsync(string command, JsonObject? arguments = null, CancellationToken cancellationToken = default);

    /// <summary>Ends capture, stops the helper and the CLI, and waits for them to exit.</summary>
    Task ShutdownAsync();
}

/// <summary>Timing for <see cref="ServiceSupervisor"/>.</summary>
public sealed record SupervisorOptions
{
    /// <summary>The <c>serve --json</c> protocol version this app speaks.</summary>
    public const int SupportedProtocol = 1;

    /// <summary>
    /// How long the CLI has to send its <c>ready</c> event. Generous, because loading the
    /// CLI's modules can take most of a minute on a disk with on-access scanning.
    /// </summary>
    public TimeSpan ReadyTimeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>How long a command may take. Advertising can take up to 15 seconds to start.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a graceful shutdown may take before the process tree is killed.</summary>
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>Delays before each automatic restart. When they run out, the service fails.</summary>
    public IReadOnlyList<TimeSpan> RestartDelays { get; init; } =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10)];

    /// <summary>A run this long resets the restart count.</summary>
    public TimeSpan StableAfter { get; init; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// Runs <c>vr-input-relay serve --json</c>, restarts it when it exits
/// unexpectedly, and shuts it down, with the native helper, when the app exits.
/// </summary>
public sealed class ServiceSupervisor(ICliLauncher launcher, SupervisorOptions? options = null) : IForwarderService
{
    private readonly SupervisorOptions options = options ?? new SupervisorOptions();
    private readonly CancellationTokenSource lifetime = new();
    private readonly Lock gate = new();
    private readonly Queue<string> recentErrors = new();
    private ServiceClient? client;
    private ICliProcess? process;
    private Task? shutdown;
    private int restartAttempt;
    private DateTimeOffset readyAt;
    private int generation;

    /// <inheritdoc />
    public ServiceLifecycle Lifecycle { get; private set; } = ServiceLifecycle.Stopped;

    /// <inheritdoc />
    public event Action<ServiceLifecycle, Problem?>? LifecycleChanged;

    /// <inheritdoc />
    public event Action<ServiceEvent>? EventReceived;

    /// <inheritdoc />
    public event Action<string, string>? Diagnostic;

    /// <inheritdoc />
    public Task StartAsync()
    {
        lock (gate)
        {
            if (Lifecycle is not (ServiceLifecycle.Stopped or ServiceLifecycle.Failed) || shutdown is not null)
                return Task.CompletedTask;
            Lifecycle = ServiceLifecycle.Starting;
        }
        Notify(ServiceLifecycle.Starting, null);
        return LaunchAsync();
    }

    /// <inheritdoc />
    public Task RestartAsync()
    {
        lock (gate)
        {
            if (Lifecycle != ServiceLifecycle.Failed || shutdown is not null)
                return Task.CompletedTask;
            restartAttempt = 0;
            Lifecycle = ServiceLifecycle.Starting;
        }
        Notify(ServiceLifecycle.Starting, null);
        return LaunchAsync();
    }

    /// <inheritdoc />
    public Task<JsonElement> RequestAsync(
        string command,
        JsonObject? arguments = null,
        CancellationToken cancellationToken = default)
    {
        ServiceClient? current;
        lock (gate)
            current = Lifecycle == ServiceLifecycle.Ready ? client : null;
        if (current is null)
            return Task.FromException<JsonElement>(new ServiceUnavailableException(ServiceUnavailableException.NotRunning));
        Diagnostic?.Invoke("command", command);
        return current.RequestAsync(command, arguments, cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public Task ShutdownAsync()
    {
        lock (gate)
        {
            shutdown ??= ShutdownCoreAsync();
            return shutdown;
        }
    }

    private async Task ShutdownCoreAsync()
    {
        ServiceClient? current;
        ICliProcess? running;
        lock (gate)
        {
            current = client;
            running = process;
            Lifecycle = ServiceLifecycle.ShuttingDown;
        }
        Notify(ServiceLifecycle.ShuttingDown, null);
        await lifetime.CancelAsync();

        if (running is not null)
        {
            if (current is not null && !running.Exited.IsCompleted)
            {
                try
                {
                    /* The service answers, then ends capture and stops the helper before it exits. */
                    await current.RequestAsync("shutdown", timeout: options.ShutdownTimeout);
                }
                catch (ServiceProblemException)
                {
                    /* Closing stdin below stops it too. */
                }
            }
            running.CloseInput();
            if (await Task.WhenAny(running.Exited, Task.Delay(options.ShutdownTimeout)) != running.Exited)
            {
                Diagnostic?.Invoke("service", "The service did not exit in time; ending it.");
                running.Kill();
                await Task.WhenAny(running.Exited, Task.Delay(TimeSpan.FromSeconds(2)));
            }
            running.Dispose();
            current?.Dispose();
        }

        lock (gate)
        {
            client = null;
            process = null;
            Lifecycle = ServiceLifecycle.Stopped;
        }
        Notify(ServiceLifecycle.Stopped, null);
    }

    private async Task LaunchAsync()
    {
        ICliProcess launched;
        int current;
        try
        {
            launched = launcher.Launch(OnErrorLine);
        }
        catch (CliLaunchException error)
        {
            Fail(error.Problem);
            return;
        }

        var connection = new ServiceClient(launched, options.RequestTimeout);
        var ready = new TaskCompletionSource<ReadyEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EventReceived += message =>
        {
            if (message is ReadyEvent readyEvent)
                ready.TrySetResult(readyEvent);
            EventReceived?.Invoke(message);
        };
        connection.Diagnostic += text => Diagnostic?.Invoke("service", text);

        lock (gate)
        {
            if (shutdown is not null)
            {
                launched.Kill();
                launched.Dispose();
                connection.Dispose();
                return;
            }
            current = ++generation;
            client = connection;
            process = launched;
            recentErrors.Clear();
        }
        Diagnostic?.Invoke("service", $"Started the CLI (process {launched.Id}).");
        connection.Start();
        _ = WatchAsync(launched, connection, current);

        var first = await Task.WhenAny(ready.Task, launched.Exited, Task.Delay(options.ReadyTimeout, lifetime.Token).ContinueWith(_ => { }, TaskScheduler.Default));
        if (first != ready.Task)
        {
            if (!launched.Exited.IsCompleted && !lifetime.IsCancellationRequested)
            {
                Diagnostic?.Invoke("service", "The CLI did not report ready in time; ending it.");
                launched.Kill();
            }
            /* WatchAsync reports the exit and decides whether to restart. */
            return;
        }

        var readyEvent = await ready.Task;
        if (readyEvent.Protocol != SupervisorOptions.SupportedProtocol)
        {
            lock (gate)
                generation++;
            launched.CloseInput();
            launched.Kill();
            _ = launched.Exited.ContinueWith(_ =>
            {
                launched.Dispose();
                connection.Dispose();
            }, TaskScheduler.Default);
            Fail(new Problem(
                "ProtocolMismatch",
                $"The command-line tool speaks service protocol {readyEvent.Protocol}, but this app needs {SupervisorOptions.SupportedProtocol}.",
                ["Update the app and the command-line tool from the same checkout, then select Retry."]));
            return;
        }

        lock (gate)
        {
            if (generation != current || shutdown is not null)
                return;
            readyAt = DateTimeOffset.UtcNow;
            Lifecycle = ServiceLifecycle.Ready;
        }
        Notify(ServiceLifecycle.Ready, null);
    }

    private async Task WatchAsync(ICliProcess watched, ServiceClient connection, int current)
    {
        int code = await watched.Exited;
        /* Let the reader drain the last lines, so the final events still arrive. */
        await Task.WhenAny(connection.Completion, Task.Delay(TimeSpan.FromSeconds(1)));

        TimeSpan? delay = null;
        Problem problem;
        ServiceLifecycle next;
        lock (gate)
        {
            if (generation != current || shutdown is not null)
                return;
            client = null;
            process = null;
            if (Lifecycle == ServiceLifecycle.Ready && DateTimeOffset.UtcNow - readyAt >= options.StableAfter)
                restartAttempt = 0;

            if (restartAttempt >= options.RestartDelays.Count)
            {
                problem = new Problem(
                    "ServiceFailed",
                    $"The forwarding service keeps stopping (exit code {code}).",
                    ["Select Retry to start it again.", "Open Diagnostics below for details."]);
                Lifecycle = next = ServiceLifecycle.Failed;
            }
            else
            {
                delay = options.RestartDelays[restartAttempt++];
                problem = new Problem(
                    "ServiceExited",
                    $"The forwarding service stopped unexpectedly (exit code {code}). Restarting it.",
                    ["Windows typing is restored."]);
                Lifecycle = next = ServiceLifecycle.Restarting;
            }
        }

        string detail = LastError() is { } last ? $" Last message: {last}" : "";
        Diagnostic?.Invoke("service", $"The CLI exited with code {code}.{detail}");
        watched.Dispose();
        connection.Dispose();
        Notify(next, problem);
        if (delay is null)
            return;

        try
        {
            await Task.Delay(delay.Value, lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        await LaunchAsync();
    }

    private void Fail(Problem problem)
    {
        lock (gate)
        {
            if (shutdown is not null)
                return;
            client = null;
            process = null;
            Lifecycle = ServiceLifecycle.Failed;
        }
        Notify(ServiceLifecycle.Failed, problem);
    }

    private void OnErrorLine(string line)
    {
        lock (gate)
        {
            recentErrors.Enqueue(line);
            while (recentErrors.Count > 20)
                recentErrors.Dequeue();
        }
        Diagnostic?.Invoke("cli", line);
    }

    private string? LastError()
    {
        lock (gate)
            return recentErrors.Count == 0 ? null : recentErrors.Last();
    }

    /* Called without the gate held, so handlers may call back into the supervisor. */
    private void Notify(ServiceLifecycle lifecycle, Problem? problem) => LifecycleChanged?.Invoke(lifecycle, problem);
}
