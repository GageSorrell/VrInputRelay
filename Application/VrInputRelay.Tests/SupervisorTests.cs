using System.Collections.Concurrent;
using VrInputRelay.Core;

namespace VrInputRelay.Tests;

[TestClass]
public sealed class SupervisorTests
{
    private static readonly SupervisorOptions Fast = new()
    {
        ReadyTimeout = TimeSpan.FromMilliseconds(500),
        RequestTimeout = TimeSpan.FromSeconds(2),
        ShutdownTimeout = TimeSpan.FromMilliseconds(300),
        RestartDelays = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]
    };

    private static (ServiceSupervisor Supervisor, ConcurrentQueue<(ServiceLifecycle Lifecycle, Problem? Problem)> Changes) Create(
        ICliLauncher launcher,
        SupervisorOptions? options = null)
    {
        var supervisor = new ServiceSupervisor(launcher, options ?? Fast);
        var changes = new ConcurrentQueue<(ServiceLifecycle, Problem?)>();
        supervisor.LifecycleChanged += (lifecycle, problem) => changes.Enqueue((lifecycle, problem));
        return (supervisor, changes);
    }

    [TestMethod]
    public async Task StartBecomesReadyAfterTheReadyEvent()
    {
        var launcher = new FakeLauncher(_ => FakeLauncher.Healthy());
        var (supervisor, changes) = Create(launcher);

        await supervisor.StartAsync();

        Assert.AreEqual(ServiceLifecycle.Ready, supervisor.Lifecycle);
        CollectionAssert.AreEqual(
            new[] { ServiceLifecycle.Starting, ServiceLifecycle.Ready },
            changes.Select(change => change.Lifecycle).ToArray());
        var result = await supervisor.RequestAsync("status");
        Assert.AreEqual(System.Text.Json.JsonValueKind.Object, result.ValueKind);
        await supervisor.ShutdownAsync();
    }

    [TestMethod]
    public async Task ALaunchFailureFailsWithItsProblemAndDoesNotRestart()
    {
        var launcher = new FakeLauncher(_ => FakeLauncher.Healthy())
        {
            FailWith = new Problem("NodeNotFound", "Node.js was not found.", ["Install Node.js."])
        };
        var (supervisor, changes) = Create(launcher);

        await supervisor.StartAsync();

        Assert.AreEqual(ServiceLifecycle.Failed, supervisor.Lifecycle);
        Assert.AreEqual("NodeNotFound", changes.Last().Problem?.Code);
        Assert.IsEmpty(launcher.Launched);
        await Assert.ThrowsExactlyAsync<ServiceUnavailableException>(() => supervisor.RequestAsync("status"));
    }

    [TestMethod]
    public async Task AnUnexpectedExitRestartsUntilTheDelaysRunOutThenRetryStartsAgain()
    {
        var launcher = new FakeLauncher(_ => FakeLauncher.Healthy());
        var (supervisor, changes) = Create(launcher);
        await supervisor.StartAsync();

        for (int crash = 0; crash < 3; crash++)
        {
            int launched = launcher.Launched.Count;
            launcher.Launched[^1].Exit(7);
            if (crash < 2)
            {
                await Waits.UntilAsync(() => launcher.Launched.Count == launched + 1 && supervisor.Lifecycle == ServiceLifecycle.Ready,
                    TimeSpan.FromSeconds(5), "the service restarts");
            }
        }

        await Waits.UntilAsync(() => supervisor.Lifecycle == ServiceLifecycle.Failed, TimeSpan.FromSeconds(5), "the service fails");
        Assert.HasCount(3, launcher.Launched);
        Assert.AreEqual(2, changes.Count(change => change.Lifecycle == ServiceLifecycle.Restarting));
        Assert.AreEqual("ServiceExited", changes.First(change => change.Lifecycle == ServiceLifecycle.Restarting).Problem?.Code);
        Assert.AreEqual("ServiceFailed", changes.Last().Problem?.Code);
        Assert.IsTrue(launcher.Launched.All(process => process.Disposed));

        await supervisor.RestartAsync();
        Assert.AreEqual(ServiceLifecycle.Ready, supervisor.Lifecycle);
        Assert.HasCount(4, launcher.Launched);
        await supervisor.ShutdownAsync();
    }

    [TestMethod]
    public async Task AServiceThatNeverReportsReadyIsKilledAndRestarted()
    {
        var launcher = new FakeLauncher(index => index == 0 ? new FakeCliProcess() : FakeLauncher.Healthy());
        var (supervisor, _) = Create(launcher);

        await supervisor.StartAsync();
        await Waits.UntilAsync(() => supervisor.Lifecycle == ServiceLifecycle.Ready, TimeSpan.FromSeconds(5), "the second launch is ready");

        Assert.IsTrue(launcher.Launched[0].Killed);
        Assert.HasCount(2, launcher.Launched);
        await supervisor.ShutdownAsync();
    }

    [TestMethod]
    public async Task AProtocolMismatchFailsWithoutRestarting()
    {
        var launcher = new FakeLauncher(_ =>
        {
            var process = new FakeCliProcess();
            process.EmitReady(protocol: 99);
            return process;
        });
        var (supervisor, changes) = Create(launcher);

        await supervisor.StartAsync();
        await Task.Delay(100);

        Assert.AreEqual(ServiceLifecycle.Failed, supervisor.Lifecycle);
        Assert.AreEqual("ProtocolMismatch", changes.Last().Problem?.Code);
        Assert.HasCount(1, launcher.Launched);
        Assert.IsTrue(launcher.Launched[0].Killed);
    }

    [TestMethod]
    public async Task ShutdownAsksTheServiceToStopAndWaitsForItToExit()
    {
        var launcher = new FakeLauncher(_ => FakeLauncher.Healthy());
        var (supervisor, changes) = Create(launcher);
        await supervisor.StartAsync();

        await supervisor.ShutdownAsync();

        var process = launcher.Launched.Single();
        Assert.IsTrue(process.Commands.Any(command => (string?)command["command"] == "shutdown"));
        Assert.IsTrue(process.Exited.IsCompleted);
        Assert.IsFalse(process.Killed);
        Assert.IsTrue(process.Disposed);
        Assert.AreEqual(ServiceLifecycle.Stopped, supervisor.Lifecycle);
        Assert.AreEqual(ServiceLifecycle.ShuttingDown, changes.Reverse().Skip(1).First().Lifecycle);
        await Task.Delay(50);
        Assert.HasCount(1, launcher.Launched, "Shutting down must not trigger a restart.");
    }

    [TestMethod]
    public async Task ShutdownKillsAServiceThatDoesNotExit()
    {
        var launcher = new FakeLauncher(_ =>
        {
            var process = new FakeCliProcess { ExitOnInputClosed = false };
            process.EmitReady();
            return process;
        });
        var (supervisor, _) = Create(launcher);
        await supervisor.StartAsync();

        await supervisor.ShutdownAsync();

        var process = launcher.Launched.Single();
        Assert.IsTrue(process.InputClosed);
        Assert.IsTrue(process.Killed);
        Assert.AreEqual(ServiceLifecycle.Stopped, supervisor.Lifecycle);
    }

    [TestMethod]
    public async Task StartingAfterShutdownDoesNothing()
    {
        var launcher = new FakeLauncher(_ => FakeLauncher.Healthy());
        var (supervisor, _) = Create(launcher);
        await supervisor.StartAsync();
        await supervisor.ShutdownAsync();

        await supervisor.StartAsync();

        Assert.HasCount(1, launcher.Launched);
        Assert.AreEqual(ServiceLifecycle.Stopped, supervisor.Lifecycle);
    }
}
