using System.Text.Json.Nodes;
using VrInputRelay.Core;

namespace VrInputRelay.Tests;

[TestClass]
public sealed class ServiceClientTests
{
    [TestMethod]
    public async Task RequestWritesANumberedCommandAndReturnsItsResult()
    {
        using var process = new FakeCliProcess
        {
            Responder = command => FakeCliProcess.Ok(command, new { session = "active", advertising = "Started" })
        };
        using var client = new ServiceClient(process, TimeSpan.FromSeconds(5)).Start();

        var result = await client.RequestAsync("advertising.start", new JsonObject { ["discoverable"] = true });

        Assert.IsTrue(process.Commands.TryDequeue(out var sent));
        Assert.AreEqual("advertising.start", (string?)sent["command"]);
        Assert.AreEqual(1, (int)sent["id"]!);
        Assert.IsTrue((bool)sent["discoverable"]!);
        Assert.AreEqual("active", result.GetProperty("session").GetString());
    }

    [TestMethod]
    public async Task AnErrorResponseCarriesTheProblemAndItsSteps()
    {
        using var process = new FakeCliProcess { Responder = command => FakeCliProcess.Fail(command, "NotReady", "The headset is asleep.") };
        using var client = new ServiceClient(process, TimeSpan.FromSeconds(5)).Start();

        var error = await Assert.ThrowsExactlyAsync<ServiceCommandException>(() => client.RequestAsync("session.start"));

        Assert.AreEqual("NotReady", error.Problem.Code);
        Assert.AreEqual("The headset is asleep.", error.Problem.Message);
        CollectionAssert.AreEqual(new[] { "Do something." }, error.Problem.Guidance.ToArray());
    }

    [TestMethod]
    public async Task PendingRequestsFailWhenTheProcessOutputEnds()
    {
        using var process = new FakeCliProcess();
        using var client = new ServiceClient(process, TimeSpan.FromSeconds(30)).Start();

        var pending = client.RequestAsync("status");
        process.Exit(1);

        await Assert.ThrowsExactlyAsync<ServiceUnavailableException>(() => pending);
        await client.Completion;
        await Assert.ThrowsExactlyAsync<ServiceUnavailableException>(() => client.RequestAsync("status"));
    }

    [TestMethod]
    public async Task EventsAreParsedAndStrayLinesBecomeDiagnostics()
    {
        using var process = new FakeCliProcess();
        using var client = new ServiceClient(process, TimeSpan.FromSeconds(5));
        var events = new List<ServiceEvent>();
        var diagnostics = new List<string>();
        client.EventReceived += events.Add;
        client.Diagnostic += diagnostics.Add;
        client.Start();

        process.EmitRaw("not json");
        process.EmitRaw("");
        process.Emit(new { type = "event", @event = "state", advertising = "Started", discoverable = true, selectedDeviceId = "q", session = "active", reason = "sessionStarted" });
        process.Emit(new { type = "event", @event = "stopped", reason = "exited", error = new { code = "HelperExited", guidance = Array.Empty<string>(), message = "It crashed." } });
        process.Emit(new { type = "response", id = 42, ok = true, result = new { } });
        process.Exit(0);
        await client.Completion;

        Assert.HasCount(2, events);
        var state = (StateChangedEvent)events[0];
        Assert.IsTrue(state.State.SessionActive);
        Assert.AreEqual("q", state.State.SelectedDeviceId);
        Assert.AreEqual("sessionStarted", state.Reason);
        var stopped = (HelperStoppedEvent)events[1];
        Assert.IsFalse(stopped.Requested);
        Assert.AreEqual("HelperExited", stopped.Error?.Code);
        Assert.HasCount(2, diagnostics);
    }

    [TestMethod]
    public async Task ACommandWithNoAnswerTimesOut()
    {
        using var process = new FakeCliProcess();
        using var client = new ServiceClient(process, TimeSpan.FromMilliseconds(50)).Start();

        var error = await Assert.ThrowsExactlyAsync<ServiceCommandException>(() => client.RequestAsync("status"));

        Assert.AreEqual("Timeout", error.Problem.Code);
    }
}
