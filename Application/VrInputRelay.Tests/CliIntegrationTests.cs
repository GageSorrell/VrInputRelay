using System.Diagnostics;
using VrInputRelay.Core;
using VrInputRelay.Core.ViewModels;

namespace VrInputRelay.Tests;

/// <summary>
/// Runs the real CLI in service mode with the package's scripted helper
/// (<c>Package/Test/Fixture/FakeHelper.ts</c>), so no Bluetooth is needed.
/// </summary>
[TestClass]
public sealed class CliIntegrationTests
{
    private string temporary = "";

    [TestInitialize]
    public void CreateTemporaryFolder()
    {
        temporary = Path.Combine(Path.GetTempPath(), "vr-input-relay-app-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
    }

    [TestCleanup]
    public void RemoveTemporaryFolder()
    {
        try
        {
            Directory.Delete(temporary, recursive: true);
        }
        catch (IOException)
        {
            /* A process may still hold a file for a moment. */
        }
    }

    private static string PackageRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string package = Path.Combine(directory.FullName, "Package");
            if (File.Exists(Path.Combine(package, "Source", "Main.ts")))
                return package;
        }
        Assert.Inconclusive("The Package folder was not found.");
        return "";
    }

    private CliCommand ServiceCommand(string mode, string pidFile)
    {
        string package = PackageRoot();
        CliCommand command;
        try
        {
            command = CliLocator.Locate(AppContext.BaseDirectory, name => name == CliLocator.CliVariable
                ? Path.Combine(package, "Source", "Main.ts")
                : Environment.GetEnvironmentVariable(name));
        }
        catch (CliLaunchException error)
        {
            Assert.Inconclusive(error.Message);
            throw;
        }
        if (!Directory.Exists(Path.Combine(package, "..", "node_modules", "effect")))
            Assert.Inconclusive("Run npm install first.");

        return command with
        {
            Environment = new Dictionary<string, string?>
            {
                ["VR_INPUT_RELAY_HELPER"] = Path.Combine(package, "Test", "Fixture", "FakeHelper.ts"),
                ["FAKE_HELPER_MODE"] = mode,
                ["FAKE_HELPER_PID_FILE"] = pidFile,
                ["LOCALAPPDATA"] = temporary
            }
        };
    }

    private static async Task<int> ReadPidAsync(string pidFile)
    {
        await Waits.UntilAsync(() => File.Exists(pidFile) && File.ReadAllText(pidFile).Length > 0, TimeSpan.FromSeconds(60), "the helper starts");
        return int.Parse(File.ReadAllText(pidFile));
    }

    private static async Task AssertExitsAsync(int pid, string what)
    {
        await Waits.UntilAsync(() => !IsRunning(pid), TimeSpan.FromSeconds(10), $"the {what} exits");
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task TheRealCliForwardsReportsAnEmergencyReleaseAndShutsDownWithTheHelper()
    {
        string pidFile = Path.Combine(temporary, "helper.pid");
        var command = ServiceCommand("release", pidFile);
        ICliProcess? cli = null;
        var launcher = new RecordingLauncher(new CliLauncher(() => command), process => cli = process);
        var supervisor = new ServiceSupervisor(launcher);
        using var ui = new TestUiThread();
        var viewModel = await ui.InvokeAsync(() => new MainViewModel(supervisor, ui, "TEST-PC"));
        var ended = 0;
        viewModel.ForwardingEnded += (_, _) => ended++;

        await supervisor.StartAsync();
        Assert.AreEqual(ServiceLifecycle.Ready, supervisor.Lifecycle);
        await ui.WaitUntilAsync(() => viewModel.HasDevices && viewModel.RadioOk, TimeSpan.FromSeconds(60), "status lists the fake Quest");
        Assert.IsFalse(await ui.InvokeAsync(() => viewModel.CanStart), "Nothing is selected yet.");

        await ui.RunAsync(() => viewModel.SelectDeviceCommand.ExecuteAsync(viewModel.Devices[0]));
        await ui.WaitUntilAsync(() => viewModel.CanStart, TimeSpan.FromSeconds(10), "the selected Quest is ready");

        await ui.RunAsync(() => viewModel.StartForwardingCommand.ExecuteAsync(null));
        /* The fake helper simulates Ctrl+Alt+F12 200 ms after capture starts. */
        await ui.WaitUntilAsync(() => !viewModel.IsForwarding && viewModel.NoticeTitle == "Forwarding stopped", TimeSpan.FromSeconds(10), "the release reaches the UI");
        Assert.AreEqual(1, ended);
        Assert.IsTrue(await ui.InvokeAsync(() => viewModel.CanStart));

        int helper = await ReadPidAsync(pidFile);
        Assert.IsNotNull(cli);
        int cliPid = cli.Id;
        await supervisor.ShutdownAsync();

        Assert.AreEqual(ServiceLifecycle.Stopped, supervisor.Lifecycle);
        await AssertExitsAsync(cliPid, "CLI");
        await AssertExitsAsync(helper, "helper");
        await ui.InvokeAsync(() =>
        {
            viewModel.Dispose();
            return 0;
        });
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task ClosingTheJobKillsTheCliAndHelperIfTheAppDies()
    {
        string pidFile = Path.Combine(temporary, "helper.pid");
        var ready = new TaskCompletionSource();
        var cli = CliProcess.Start(ServiceCommand("normal", pidFile), _ => { });
        _ = Task.Run(async () =>
        {
            while (await cli.ReadLineAsync() is { } line)
            {
                if (line.Contains("\"started\""))
                    ready.TrySetResult();
            }
        });
        await ready.Task.WaitAsync(TimeSpan.FromMinutes(3));
        int helper = await ReadPidAsync(pidFile);
        int cliPid = cli.Id;

        /* No shutdown command and stdin left open: only the job object ends them. */
        cli.Dispose();

        await AssertExitsAsync(cliPid, "CLI");
        await AssertExitsAsync(helper, "helper");
    }

    [TestMethod]
    [Timeout(300_000, CooperativeCancellation = true)]
    public async Task ACliThatKeepsCrashingFailsWithItsOutputInDiagnostics()
    {
        var located = ServiceCommand("normal", Path.Combine(temporary, "unused.pid"));
        var crashing = located with
        {
            Arguments = ["-e", "process.stderr.write('boom from the CLI\\n'); process.exit(3)"]
        };
        var supervisor = new ServiceSupervisor(new CliLauncher(() => crashing), new SupervisorOptions
        {
            RestartDelays = [TimeSpan.FromMilliseconds(50)]
        });
        var diagnostics = new List<string>();
        Problem? failure = null;
        supervisor.Diagnostic += (_, text) =>
        {
            lock (diagnostics)
                diagnostics.Add(text);
        };
        supervisor.LifecycleChanged += (lifecycle, problem) =>
        {
            if (lifecycle == ServiceLifecycle.Failed)
                failure = problem;
        };

        await supervisor.StartAsync();
        await Waits.UntilAsync(() => supervisor.Lifecycle == ServiceLifecycle.Failed, TimeSpan.FromSeconds(30), "the service gives up");

        Assert.AreEqual("ServiceFailed", failure?.Code);
        StringAssert.Contains(failure?.Message, "exit code 3");
        lock (diagnostics)
            Assert.IsTrue(diagnostics.Any(text => text.Contains("boom from the CLI")), string.Join("\n", diagnostics));
        await Assert.ThrowsExactlyAsync<ServiceUnavailableException>(() => supervisor.RequestAsync("status"));
    }

    private sealed class RecordingLauncher(ICliLauncher inner, Action<ICliProcess> record) : ICliLauncher
    {
        public ICliProcess Launch(Action<string> onErrorLine)
        {
            var process = inner.Launch(onErrorLine);
            record(process);
            return process;
        }
    }
}
