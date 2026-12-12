using VrInputRelay.Core;
using VrInputRelay.Core.ViewModels;

namespace VrInputRelay.Tests;

[TestClass]
public sealed class MainViewModelTests
{
    private const string QuestId = "BluetoothLE#BluetoothLE00:1a:7d:da:71:13-2c:26:17:aa:bb:cc";
    private const string OtherId = "BluetoothLE#BluetoothLE00:1a:7d:da:71:13-2c:26:17:aa:bb:dd";

    private static readonly MainViewModelOptions Options = new()
    {
        PairingPollInterval = TimeSpan.FromMilliseconds(10),
        PairingTimeout = TimeSpan.FromSeconds(5),
        PollInterval = TimeSpan.FromHours(1)
    };

    private static (MainViewModel ViewModel, FakeService Service, FakeHelperState Helper) Create(
        IUiDispatcher? dispatcher = null,
        MainViewModelOptions? options = null,
        params FakeDevice[] devices)
    {
        var service = new FakeService();
        var helper = new FakeHelperState();
        helper.Devices.AddRange(devices);
        helper.Install(service);
        var viewModel = new MainViewModel(service, dispatcher ?? new InlineDispatcher(), "TEST-PC", options ?? Options);
        return (viewModel, service, helper);
    }

    private static (MainViewModel ViewModel, FakeService Service, FakeHelperState Helper) ReadyWithQuest()
    {
        var created = Create(devices: new FakeDevice(QuestId, "Quest 2"));
        created.Helper.Selected = QuestId;
        created.Service.SetLifecycle(ServiceLifecycle.Ready);
        Assert.IsTrue(created.ViewModel.CanStart);
        return created;
    }

    [TestMethod]
    public async Task StartIsDisabledUntilTheServiceRadioAndHeadsetAreReady()
    {
        var quest = new FakeDevice(QuestId, "Quest 2") { Readiness = "disconnected" };
        var (viewModel, service, helper) = Create(devices: quest);
        helper.Selected = QuestId;

        Assert.AreEqual(ServiceLifecycle.Starting, viewModel.Lifecycle);
        Assert.IsFalse(viewModel.CanStart);
        Assert.IsFalse(viewModel.StartForwardingCommand.CanExecute(null));
        Assert.AreEqual("Starting", viewModel.Radio.Title);
        Assert.IsTrue(viewModel.HasStartHint);

        service.SetLifecycle(ServiceLifecycle.Ready);
        Assert.IsTrue(viewModel.HelperRunning);
        Assert.AreEqual("Quest 2", viewModel.SelectedDevice?.Name);
        Assert.IsFalse(viewModel.CanStart, "A disconnected headset cannot receive input.");
        Assert.AreEqual("Quest 2 is not connected", viewModel.Headset.Title);
        Assert.AreEqual("Start is available when Quest 2 is ready.", viewModel.StartHint);

        quest.Readiness = "ready";
        helper.Radio = "Off";
        await viewModel.RefreshAsync();
        Assert.IsFalse(viewModel.CanStart, "The radio is off.");
        Assert.IsFalse(viewModel.RadioOk);
        Assert.AreEqual("Bluetooth is off", viewModel.Radio.Title);
        Assert.IsNotEmpty(viewModel.Radio.Steps);

        helper.Radio = "On";
        await viewModel.RefreshAsync();
        Assert.IsTrue(viewModel.CanStart);
        Assert.IsTrue(viewModel.StartForwardingCommand.CanExecute(null));
        Assert.IsTrue(viewModel.SendTestKeyCommand.CanExecute(null));
        Assert.AreEqual("Quest 2 is ready", viewModel.Headset.Title);
        Assert.IsFalse(viewModel.HasStartHint);

        helper.Selected = null;
        await viewModel.RefreshAsync();
        Assert.IsFalse(viewModel.CanStart, "No headset is selected.");
        Assert.AreEqual("Choose or pair a headset to start.", viewModel.StartHint);
    }

    [TestMethod]
    public async Task StartAndStopMoveBetweenIdleAndForwarding()
    {
        var (viewModel, service, helper) = ReadyWithQuest();
        int ended = 0;
        viewModel.ForwardingEnded += (_, _) => ended++;

        await viewModel.StartForwardingCommand.ExecuteAsync(null);

        Assert.IsTrue(viewModel.IsForwarding);
        Assert.IsFalse(viewModel.ShowStart);
        Assert.IsFalse(viewModel.CanStart);
        Assert.IsTrue(viewModel.StopForwardingCommand.CanExecute(null));
        Assert.IsFalse(viewModel.CanChooseDevice);
        Assert.IsFalse(viewModel.CanForgetDevice);
        Assert.IsFalse(viewModel.CanPair);
        Assert.AreEqual("Forwarding to Quest 2", viewModel.Headset.Title);
        Assert.AreEqual("Forwarding to Quest 2", viewModel.StatusSummary);

        await viewModel.StopForwardingCommand.ExecuteAsync(null);
        /* The helper also publishes the end of capture as a state event. */
        service.Emit(new StateChangedEvent(helper.ToServiceState(), "sessionStopped"));

        Assert.IsFalse(viewModel.IsForwarding);
        Assert.IsTrue(viewModel.CanStart);
        Assert.AreEqual(0, ended, "A stop from the app is not reported as unexpected.");
        Assert.IsFalse(viewModel.IsNoticeOpen);
        Assert.AreEqual(1, service.Count("session.start"));
        Assert.AreEqual(1, service.Count("session.stop"));
    }

    [TestMethod]
    public async Task AnEmergencyReleaseUpdatesTheUi()
    {
        var (viewModel, service, helper) = ReadyWithQuest();
        var ended = new List<string>();
        viewModel.ForwardingEnded += (title, _) => ended.Add(title);
        await viewModel.StartForwardingCommand.ExecuteAsync(null);
        Assert.IsTrue(viewModel.IsForwarding);

        /* Ctrl+Alt+F12 in the helper ends capture without any command from the app. */
        helper.Active = false;
        service.Emit(new StateChangedEvent(helper.ToServiceState(), "sessionStopped"));

        Assert.IsFalse(viewModel.IsForwarding);
        Assert.IsTrue(viewModel.ShowStart);
        Assert.IsTrue(viewModel.CanStart);
        Assert.IsTrue(viewModel.IsNoticeOpen);
        Assert.AreEqual(NoticeSeverity.Informational, viewModel.NoticeSeverity);
        Assert.AreEqual("Forwarding stopped", viewModel.NoticeTitle);
        StringAssert.Contains(viewModel.NoticeMessage, "Windows typing is restored");
        CollectionAssert.AreEqual(new[] { "Forwarding stopped" }, ended);

        /* Starting again clears the notice. */
        await viewModel.StartForwardingCommand.ExecuteAsync(null);
        Assert.IsFalse(viewModel.IsNoticeOpen);
    }

    [TestMethod]
    public async Task AFailedStartShowsTheProblemAndStaysIdle()
    {
        var (viewModel, service, _) = ReadyWithQuest();
        service.Handlers["session.start"] = _ => throw new ServiceCommandException(
            new Problem("NotReady", "The selected device is not ready.", ["Wake the headset."]));

        await viewModel.StartForwardingCommand.ExecuteAsync(null);

        Assert.IsFalse(viewModel.IsForwarding);
        Assert.IsFalse(viewModel.IsBusy);
        Assert.IsTrue(viewModel.IsNoticeOpen);
        Assert.AreEqual(NoticeSeverity.Error, viewModel.NoticeSeverity);
        Assert.AreEqual("Could not start forwarding", viewModel.NoticeTitle);
        Assert.AreEqual("The selected device is not ready.", viewModel.NoticeMessage);
        CollectionAssert.Contains(viewModel.NoticeSteps.ToArray(), "Wake the headset.");
        Assert.IsTrue(viewModel.CanStart);
    }

    [TestMethod]
    public async Task AServiceRestartEndsForwardingAndAFailureOffersRetry()
    {
        var (viewModel, service, helper) = ReadyWithQuest();
        int ended = 0;
        viewModel.ForwardingEnded += (_, _) => ended++;
        await viewModel.StartForwardingCommand.ExecuteAsync(null);

        service.SetLifecycle(ServiceLifecycle.Restarting, new Problem("ServiceExited", "The forwarding service stopped unexpectedly (exit code 1). Restarting it."));

        Assert.IsFalse(viewModel.IsForwarding);
        Assert.AreEqual(1, ended);
        Assert.IsEmpty(viewModel.Devices);
        Assert.IsNull(viewModel.SelectedDevice);
        Assert.IsFalse(viewModel.CanStart);
        Assert.IsFalse(viewModel.CanPair);
        Assert.AreEqual(NoticeSeverity.Warning, viewModel.NoticeSeverity);
        Assert.AreEqual("Restarting the forwarding service", viewModel.NoticeTitle);
        Assert.AreEqual("Restarting", viewModel.Radio.Title);
        Assert.IsFalse(viewModel.RetryCommand.CanExecute(null));

        service.SetLifecycle(ServiceLifecycle.Failed, new Problem("ServiceFailed", "The forwarding service keeps stopping (exit code 1).", ["Select Retry to start it again."]));

        Assert.IsTrue(viewModel.IsServiceFailed);
        Assert.AreEqual(NoticeSeverity.Error, viewModel.NoticeSeverity);
        Assert.AreEqual("The forwarding service keeps stopping (exit code 1).", viewModel.NoticeMessage);
        Assert.AreEqual("Service stopped", viewModel.StatusSummary);
        Assert.IsTrue(viewModel.RetryCommand.CanExecute(null));
        await viewModel.RetryCommand.ExecuteAsync(null);
        Assert.AreEqual(1, service.Restarts);

        /* A new helper starts idle. */
        helper.Active = false;
        service.SetLifecycle(ServiceLifecycle.Ready);

        Assert.IsFalse(viewModel.IsNoticeOpen, "The service notice closes once it runs again.");
        Assert.HasCount(1, viewModel.Devices);
        Assert.IsTrue(viewModel.CanStart);
    }

    [TestMethod]
    public async Task AHelperExitClearsTheHeadsetsUntilStatusRecovers()
    {
        var (viewModel, service, _) = ReadyWithQuest();

        service.Emit(new HelperStoppedEvent(false, new Problem("HelperExited", "The native helper exited unexpectedly.", ["Run doctor."])));

        Assert.IsFalse(viewModel.HelperRunning);
        Assert.IsEmpty(viewModel.Devices);
        Assert.IsFalse(viewModel.CanStart);
        Assert.AreEqual("The Bluetooth helper stopped", viewModel.NoticeTitle);

        /* The next command starts the helper again. */
        await viewModel.RefreshAsync();

        Assert.IsTrue(viewModel.HelperRunning);
        Assert.IsTrue(viewModel.CanStart);
        Assert.IsFalse(viewModel.IsNoticeOpen);
    }

    [TestMethod]
    public async Task AStatusFailureExplainsItselfAndClearsWhenStatusRecovers()
    {
        var (viewModel, service, helper) = ReadyWithQuest();
        service.Handlers["status"] = _ => throw new ServiceCommandException(
            new Problem("ProviderBusy", "Another program is using the keyboard provider.", ["Close the other vr-input-relay window."]));

        await viewModel.RefreshAsync();

        Assert.IsFalse(viewModel.CanStart);
        Assert.AreEqual("Bluetooth is not available", viewModel.NoticeTitle);
        Assert.AreEqual("Another program is using the keyboard provider.", viewModel.NoticeMessage);

        service.Handlers["status"] = _ => helper.Status();
        await viewModel.RefreshAsync();

        Assert.IsTrue(viewModel.CanStart);
        Assert.IsFalse(viewModel.IsNoticeOpen);
    }

    [TestMethod]
    public async Task ChoosingAHeadsetSendsItsIdAndAFailureKeepsTheCurrentChoice()
    {
        var (viewModel, service, helper) = Create(devices: [new FakeDevice(QuestId, "Quest 2"), new FakeDevice(OtherId, "Quest 2 (Work)")]);
        helper.Selected = QuestId;
        service.SetLifecycle(ServiceLifecycle.Ready);
        var selectionNotices = 0;
        viewModel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(MainViewModel.SelectedDevice))
                selectionNotices++;
        };

        await viewModel.SelectDeviceCommand.ExecuteAsync(viewModel.Devices[1]);

        Assert.AreEqual(OtherId, (string?)service.Requests.Last(request => request.Command == "device.select").Arguments?["device"]);
        Assert.AreEqual("Quest 2 (Work)", viewModel.SelectedDevice?.Name);

        service.Handlers["device.select"] = _ => throw new ServiceCommandException(new Problem("SessionActive", "Stop capture first."));
        selectionNotices = 0;
        await viewModel.SelectDeviceCommand.ExecuteAsync(viewModel.Devices[0]);

        Assert.AreEqual("Quest 2 (Work)", viewModel.SelectedDevice?.Name);
        Assert.IsGreaterThan(0, selectionNotices, "The view is told to show the real selection again.");
        Assert.AreEqual("Could not choose that headset", viewModel.NoticeTitle);
    }

    [TestMethod]
    public async Task ForgettingAHeadsetClearsItsSelectionAndKeepsOtherHeadsets()
    {
        var quest = new FakeDevice(QuestId, "Quest 2") { Readiness = "disconnected" };
        var (viewModel, service, helper) = Create(devices: [quest, new FakeDevice(OtherId, "Quest 2 (Work)")]);
        helper.Selected = QuestId;
        service.SetLifecycle(ServiceLifecycle.Ready);
        var target = viewModel.SelectedDevice!;
        Assert.IsTrue(viewModel.CanForgetDevice);

        service.Handlers["device.unpair"] = _ => throw new ServiceCommandException(new Problem("Bluetooth", "Unpairing failed."));
        await viewModel.ForgetDeviceAsync(target);
        Assert.AreSame(target, viewModel.SelectedDevice);
        Assert.AreEqual("Could not forget that headset", viewModel.NoticeTitle);

        service.Handlers["device.unpair"] = arguments =>
        {
            Assert.AreEqual(QuestId, (string?)arguments?["device"]);
            helper.Devices.Remove(quest);
            helper.Selected = null;
            return new { };
        };
        await viewModel.ForgetDeviceAsync(target);

        Assert.IsNull(viewModel.SelectedDevice);
        Assert.AreEqual(OtherId, viewModel.Devices.Single().Id);
        Assert.IsFalse(viewModel.CanForgetDevice);
        Assert.AreEqual("Headset forgotten", viewModel.NoticeTitle);
        await viewModel.ForgetDeviceAsync(target);
        Assert.AreEqual(2, service.Count("device.unpair"));
    }

    [TestMethod]
    public async Task PairingWaitsForConfirmationThenSelectsTheNewHeadset()
    {
        using var ui = new TestUiThread();
        var (viewModel, service, helper) = await ui.InvokeAsync(() =>
        {
            var created = Create(ui, devices: new FakeDevice(OtherId, "Quest 2 (Work)"));
            created.Helper.Selected = OtherId;
            created.Helper.Advertising = "Created";
            created.Helper.Discoverable = false;
            created.Service.SetLifecycle(ServiceLifecycle.Ready);
            return created;
        });

        var pairing = await ui.InvokeAsync(() => viewModel.PairCommand.ExecuteAsync(null));
        await ui.WaitUntilAsync(() => viewModel.IsPairing && service.Count("devices") >= 2, TimeSpan.FromSeconds(5), "pairing polls devices");
        Assert.IsFalse(await ui.InvokeAsync(() => viewModel.CanStart), "Start waits for pairing to finish.");
        Assert.IsTrue(await ui.InvokeAsync(() => helper.Discoverable));

        var quest = new FakeDevice(QuestId, "Quest 2") { Readiness = "notEncrypted" };
        await ui.InvokeAsync(() =>
        {
            helper.Devices.Add(quest);
            return 0;
        });
        await ui.WaitUntilAsync(() => viewModel.PairingStage == PairingStage.Confirming, TimeSpan.FromSeconds(5), "the headset asks to confirm the code");
        StringAssert.Contains(await ui.InvokeAsync(() => viewModel.PairingStatus), "VR Input Relay");

        await ui.InvokeAsync(() => quest.Readiness = "ready");
        await pairing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1, service.Count("pairing.stop"));

        await ui.InvokeAsync(() =>
        {
            Assert.IsFalse(viewModel.IsPairing);
            Assert.AreEqual(QuestId, helper.Selected);
            Assert.AreEqual("Quest 2", viewModel.SelectedDevice?.Name);
            Assert.AreEqual(NoticeSeverity.Success, viewModel.NoticeSeverity);
            Assert.AreEqual("Paired with Quest 2", viewModel.NoticeTitle);
            Assert.IsTrue(viewModel.CanStart);
            return 0;
        });
    }

    [TestMethod]
    public async Task PairingTimesOutWithSteps()
    {
        var (viewModel, service, _) = Create(options: Options with { PairingTimeout = TimeSpan.FromMilliseconds(50) });
        service.SetLifecycle(ServiceLifecycle.Ready);

        await viewModel.PairCommand.ExecuteAsync(null);

        Assert.IsFalse(viewModel.IsPairing);
        Assert.AreEqual(NoticeSeverity.Warning, viewModel.NoticeSeverity);
        Assert.AreEqual("Pairing timed out", viewModel.NoticeTitle);
        CollectionAssert.AreEqual(viewModel.PairingSteps.ToArray(), viewModel.NoticeSteps.ToArray());
        StringAssert.Contains(viewModel.PairingSteps[2], "TEST-PC");
    }

    [TestMethod]
    public async Task PairingCanBeCanceled()
    {
        using var ui = new TestUiThread();
        var (viewModel, service, _) = await ui.InvokeAsync(() =>
        {
            var created = Create(ui);
            created.Service.SetLifecycle(ServiceLifecycle.Ready);
            return created;
        });

        var pairing = await ui.InvokeAsync(() => viewModel.PairCommand.ExecuteAsync(null));
        await ui.WaitUntilAsync(() => viewModel.IsPairing && service.Count("devices") >= 1, TimeSpan.FromSeconds(5), "pairing starts");
        await ui.InvokeAsync(() =>
        {
            viewModel.CancelPairingCommand.Execute(null);
            return 0;
        });
        await pairing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1, service.Count("pairing.stop"));

        Assert.IsFalse(await ui.InvokeAsync(() => viewModel.IsPairing));
        Assert.IsFalse(await ui.InvokeAsync(() => viewModel.IsNoticeOpen));
    }

    [TestMethod]
    public void AStartupErrorAndAnUnrestoredSelectionAreExplained()
    {
        var (viewModel, service, _) = Create();
        service.SetLifecycle(ServiceLifecycle.Ready);

        service.Emit(new ServiceErrorEvent(new Problem("AdapterUnavailable", "No Bluetooth adapter is available.", ["Turn Bluetooth on."])));

        Assert.AreEqual("The Bluetooth helper could not start", viewModel.NoticeTitle);
        CollectionAssert.AreEqual(new[] { "Turn Bluetooth on." }, viewModel.NoticeSteps.ToArray());

        service.Emit(new SelectionNotRestoredEvent(QuestId, "The device is not paired."));

        Assert.AreEqual(NoticeSeverity.Warning, viewModel.NoticeSeverity);
        Assert.AreEqual("Your saved headset is not available", viewModel.NoticeTitle);
    }

    [TestMethod]
    public void DiagnosticsStayPrivate()
    {
        var (viewModel, service, helper) = ReadyWithQuest();

        service.Emit(new StateChangedEvent(helper.ToServiceState(), "selection"));
        service.Emit(new ProtocolErrorEvent("helperProtocolError", "Unexpected", $"Bad line about {QuestId}"));

        string log = viewModel.Diagnostics.Export();
        Assert.DoesNotContain("00:1a:7d:da:71:13", log);
        Assert.DoesNotContain("2c:26:17:aa:bb:cc", log);
        StringAssert.Contains(log, "••:••:••:••:bb:cc");
        StringAssert.Contains(log, "headset selected");
        Assert.DoesNotContain("command  status", log, "Polling is not logged.");
    }

    [TestMethod]
    public void TheDiagnosticsLogIsBoundedAndClean()
    {
        var log = new DiagnosticsLog(capacity: 3);
        for (int index = 0; index < 5; index++)
            log.Add("test", $"line {index}");
        log.Add("test", "bell\u0007 and " + new string('x', 400));

        Assert.HasCount(3, log.Entries);
        Assert.AreEqual("line 3", log.Entries[0].Text);
        Assert.DoesNotContain("\u0007", log.Entries[2].Text);
        Assert.EndsWith("…", log.Entries[2].Text);
        Assert.AreEqual("AB-••:••:••:••:44:55", DiagnosticsLog.Sanitize("AB-00:11:22:33:44:55"));
    }
}
