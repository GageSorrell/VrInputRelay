using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using VrInputRelay.Core;
using VrInputRelay.Core.ViewModels;

[assembly: DoNotParallelize]

namespace VrInputRelay.Tests;

/// <summary>An in-memory CLI process. Tests write its stdout and read its stdin.</summary>
internal sealed class FakeCliProcess : ICliProcess
{
    private static int nextId = 1000;
    private readonly Channel<string?> output = Channel.CreateUnbounded<string?>();
    private readonly TaskCompletionSource<int> exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Answers each command line; return null to stay silent.</summary>
    public Func<JsonObject, object?>? Responder { get; set; }

    /// <summary>Whether closing stdin ends the process, as the real service does.</summary>
    public bool ExitOnInputClosed { get; set; } = true;

    public ConcurrentQueue<JsonObject> Commands { get; } = new();

    public bool InputClosed { get; private set; }

    public bool Killed { get; private set; }

    public bool Disposed { get; private set; }

    public int Id { get; } = Interlocked.Increment(ref nextId);

    public Task<int> Exited => exited.Task;

    public void Emit(object message) => output.Writer.TryWrite(JsonSerializer.Serialize(message));

    public void EmitRaw(string line) => output.Writer.TryWrite(line);

    public void EmitReady(int protocol = 1) => Emit(new { type = "event", @event = "ready", protocol, version = "0.1.0" });

    public void Exit(int code)
    {
        output.Writer.TryComplete();
        exited.TrySetResult(code);
    }

    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await output.Reader.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    public Task WriteLineAsync(string line, CancellationToken cancellationToken = default)
    {
        if (InputClosed || exited.Task.IsCompleted)
            throw new IOException("The pipe is closed.");
        var command = JsonNode.Parse(line)!.AsObject();
        Commands.Enqueue(command);
        if (Responder?.Invoke(command) is { } reply)
            Emit(reply);
        return Task.CompletedTask;
    }

    public void CloseInput()
    {
        InputClosed = true;
        if (ExitOnInputClosed)
            Exit(0);
    }

    public void Kill()
    {
        Killed = true;
        Exit(-1);
    }

    public void Dispose() => Disposed = true;

    /// <summary>A success response to a command.</summary>
    public static object Ok(JsonObject command, object? result = null) =>
        new { type = "response", id = (int)command["id"]!, ok = true, result = result ?? new { } };

    /// <summary>A failure response to a command.</summary>
    public static object Fail(JsonObject command, string code, string message) =>
        new { type = "response", id = (int)command["id"]!, ok = false, error = new { code, guidance = new[] { "Do something." }, message } };
}

/// <summary>Launches fake processes and records them.</summary>
internal sealed class FakeLauncher : ICliLauncher
{
    private readonly Func<int, FakeCliProcess> create;

    public FakeLauncher(Func<int, FakeCliProcess> create) => this.create = create;

    public List<FakeCliProcess> Launched { get; } = [];

    public Problem? FailWith { get; set; }

    public ICliProcess Launch(Action<string> onErrorLine)
    {
        if (FailWith is { } problem)
            throw new CliLaunchException(problem);
        var process = create(Launched.Count);
        lock (Launched)
            Launched.Add(process);
        return process;
    }

    /// <summary>A process that reports ready and answers every command, including shutdown.</summary>
    public static FakeCliProcess Healthy()
    {
        var process = new FakeCliProcess();
        process.Responder = command =>
        {
            if ((string?)command["command"] == "shutdown")
            {
                var reply = FakeCliProcess.Ok(command);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(20);
                    process.Exit(0);
                });
                return reply;
            }
            return FakeCliProcess.Ok(command);
        };
        process.EmitReady();
        return process;
    }
}

/// <summary>A scripted forwarding service for view-model tests.</summary>
internal sealed class FakeService : IForwarderService
{
    public ServiceLifecycle Lifecycle { get; private set; } = ServiceLifecycle.Starting;

    public event Action<ServiceLifecycle, Problem?>? LifecycleChanged;

    public event Action<ServiceEvent>? EventReceived;

    public event Action<string, string>? Diagnostic;

    public Dictionary<string, Func<JsonObject?, object>> Handlers { get; } = [];

    public List<(string Command, JsonObject? Arguments)> Requests { get; } = [];

    public int Restarts { get; private set; }

    public Task StartAsync() => Task.CompletedTask;

    public Task RestartAsync()
    {
        Restarts++;
        return Task.CompletedTask;
    }

    public Task ShutdownAsync() => Task.CompletedTask;

    public Task<JsonElement> RequestAsync(string command, JsonObject? arguments = null, CancellationToken cancellationToken = default)
    {
        Requests.Add((command, arguments));
        Diagnostic?.Invoke("command", command);
        if (Lifecycle != ServiceLifecycle.Ready)
            return Task.FromException<JsonElement>(new ServiceUnavailableException(ServiceUnavailableException.NotRunning));
        if (!Handlers.TryGetValue(command, out var handler))
            return Task.FromException<JsonElement>(new ServiceCommandException(new Problem("UnknownCommand", $"No handler for {command}.")));
        try
        {
            return Task.FromResult(JsonSerializer.SerializeToElement(handler(arguments)));
        }
        catch (ServiceProblemException error)
        {
            return Task.FromException<JsonElement>(error);
        }
    }

    public void SetLifecycle(ServiceLifecycle lifecycle, Problem? problem = null)
    {
        Lifecycle = lifecycle;
        LifecycleChanged?.Invoke(lifecycle, problem);
    }

    public void Emit(ServiceEvent message) => EventReceived?.Invoke(message);

    public int Count(string command) => Requests.Count(request => request.Command == command);
}

/// <summary>Mutable helper state that fake handlers report.</summary>
internal sealed class FakeHelperState
{
    public string Radio { get; set; } = "On";

    public string Advertising { get; set; } = "Started";

    public bool Discoverable { get; set; } = true;

    public string? Selected { get; set; }

    public bool Active { get; set; }

    public List<FakeDevice> Devices { get; } = [];

    public object State() => new
    {
        advertising = Advertising,
        discoverable = Discoverable,
        selectedDeviceId = Selected,
        session = Active ? "active" : "idle"
    };

    public object DeviceList() => new { devices = Devices.Select(Device).ToArray() };

    public object Status() => new
    {
        adapter = new { lowEnergy = true, name = "Test adapter", peripheralRole = true, radio = Radio },
        advertising = Advertising,
        discoverable = Discoverable,
        devices = Devices.Select(Device).ToArray(),
        selectedDeviceId = Selected,
        session = Active ? "active" : "idle"
    };

    public ServiceState ToServiceState() => new(Advertising, Discoverable, Selected, Active);

    private object Device(FakeDevice device) => new
    {
        bootSubscribed = false,
        connected = device.Readiness != "disconnected",
        id = device.Id,
        name = device.Name,
        paired = true,
        protection = "EncryptionAndAuthentication",
        protocol = "Report",
        readiness = device.Readiness,
        reportSubscribed = device.Readiness == "ready",
        selected = string.Equals(device.Id, Selected, StringComparison.OrdinalIgnoreCase),
        suspended = device.Readiness == "suspended"
    };

    /// <summary>Installs handlers on a fake service that read and change this state.</summary>
    public void Install(FakeService service)
    {
        service.Handlers["status"] = _ => Status();
        service.Handlers["devices"] = _ => DeviceList();
        service.Handlers["device.select"] = arguments =>
        {
            string id = (string)arguments!["device"]!;
            var device = Devices.FirstOrDefault(entry => entry.Id == id)
                ?? throw new ServiceCommandException(new Problem("UnknownDevice", "No paired device matches."));
            Selected = device.Id;
            return new { device = Device(device) };
        };
        service.Handlers["advertising.start"] = arguments =>
        {
            Advertising = "Started";
            Discoverable = (bool)arguments!["discoverable"]!;
            return State();
        };
        service.Handlers["pairing.start"] = _ =>
        {
            Advertising = "Started";
            Discoverable = true;
            return State();
        };
        service.Handlers["pairing.stop"] = _ => new { };
        service.Handlers["session.start"] = _ =>
        {
            Active = true;
            return State();
        };
        service.Handlers["session.stop"] = _ =>
        {
            Active = false;
            return State();
        };
        service.Handlers["key.test"] = _ => new { };
    }
}

internal sealed record FakeDevice(string Id, string Name)
{
    public string Readiness { get; set; } = "ready";
}

/// <summary>Runs posted actions immediately on the caller's thread.</summary>
internal sealed class InlineDispatcher : IUiDispatcher
{
    public void Post(Action action) => action();
}

/// <summary>
/// A single UI-like thread with its own synchronization context, so awaits in the
/// view model resume on it, as they do on the WinUI thread.
/// </summary>
internal sealed class TestUiThread : SynchronizationContext, IUiDispatcher, IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> queue = [];
    private readonly Thread thread;

    public TestUiThread()
    {
        thread = new Thread(() =>
        {
            SetSynchronizationContext(this);
            foreach (var (callback, state) in queue.GetConsumingEnumerable())
                callback(state);
        }) { IsBackground = true, Name = "Test UI thread" };
        thread.Start();
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        if (!queue.IsAddingCompleted)
            queue.Add((d, state));
    }

    public void Post(Action action) => Post(_ => action(), null);

    public Task<T> InvokeAsync<T>(Func<T> function)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try
            {
                done.SetResult(function());
            }
            catch (Exception error)
            {
                done.SetException(error);
            }
        });
        return done.Task;
    }

    public async Task RunAsync(Func<Task> action)
    {
        var task = await InvokeAsync(action);
        await task;
    }

    public async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string because)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!await InvokeAsync(condition))
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting until {because}.");
            await Task.Delay(25);
        }
    }

    public void Dispose()
    {
        queue.CompleteAdding();
        thread.Join(TimeSpan.FromSeconds(2));
        queue.Dispose();
    }
}

internal static class Waits
{
    public static async Task UntilAsync(Func<bool> condition, TimeSpan timeout, string because)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting until {because}.");
            await Task.Delay(10);
        }
    }
}
