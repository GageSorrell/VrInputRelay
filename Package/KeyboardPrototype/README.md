# BLE keyboard prototype

Run from the repository root on Windows 11 x64 with the .NET 10 SDK and an enabled Bluetooth adapter.

```powershell
dotnet build Package/KeyboardPrototype/KeyboardPrototype.csproj -c Release
dotnet run --project Package/KeyboardPrototype -c Release -- --check-adapter
dotnet run --project Package/KeyboardPrototype -c Release
```

The adapter check reports the Windows default radio and its BLE peripheral-role support. The helper uses that radio to publish a connectable, discoverable HID service (`0x1812`). Wait for `Advertising: Started (Success)` before pairing from the receiving device. WinRT can emit `Aborted (Success)` while startup is still in progress.

- `status` lists Windows BLE bonds, Boot and Report subscriptions, and whether each host is ready. For a subscribed host it also shows the link, protocol mode, suspension state, and LED bits.
- `select <device number>` targets a device from the latest status list. The selection follows the device's Windows identity for the lifetime of the helper, including when the host reconnects.
- `test` sends one A-key press and release to the selected device. `test <device number>` selects the device and sends in one command. The device must have encrypted pairing, a live link, and a subscription for its current protocol. A failed notification marks the host as waiting for reconnect.
- `start` explicitly captures physical keyboard input for the selected ready device. While capture is active, the helper suppresses those keys on Windows and forwards the HID reports over Bluetooth. Press **Ctrl+Alt+F12** from any window on the current Windows desktop to stop and restore local typing. `stop` is also available through the helper's command stream.
- `quit` stops advertising and exits.

The helper supports eight-byte Boot and Report keyboard input. Encrypted writes to Protocol Mode and HID Control Point switch modes and suspend or resume input for that host. Boot and Report LED output characteristics share that host's five-bit LED state. The helper reports LED state in the console. Captured keystrokes stay in memory inside the helper and are sent only as Bluetooth HID reports. The Windows keyboard layout on the receiving device determines how it interprets key positions.

Capture stops on target disconnect, suspend, Windows lock or suspend, loss of the input desktop, delivery failure, or helper exit. It attempts an all-keys-up report when the original Bluetooth link is still usable. Starting again requires another explicit command. The helper buffers an idle Ctrl or Alt press until it can distinguish a regular key chord from the local emergency shortcut. Windows retains control of its secure desktop and reserved shortcuts such as Ctrl+Alt+Del. Software-injected key events remain local.

Run the local checks with `dotnet run --project Package/KeyboardPrototype.Tests -c Release`. They cover protocol switching, LED writes, suspend, reconnect readiness, target isolation, scan-code translation, modifier chords, key releases, and six-key rollover.

On Windows 11 Pro build 26200, the ASUS USB-BT500 reported LE peripheral support and WinRT reported that HID advertising started. The console showed zero paired BLE devices and zero subscribers during the smoke test. Pairing, subscription, and key delivery on a physical Quest 2 are tracked in `3ol.2`.

## Quest 2 hardware test

- Windows 11 Pro 25H2 build 26200.10253, ASUS USB-BT500, Realtek driver 1.9.1038.3001.
- Quest 2 OS 2.10.0, Android 14 build UP1A.231005.007.A1, incremental build 52371960023100150.
- The headset paired directly from the **GAGEDESKTOP** entry with the D-pad icon. The PC-icon entry gave a PIN error during a reconnect attempt.
- Windows reported one connected input-report subscriber named **Quest 2** with `EncryptionAndAuthentication` protection. Both targeted notifications returned `Success`. The headset's **GAGEDESKTOP** keyboard device recorded one `KEY_A DOWN` and one `KEY_A UP`, about 55 ms apart, and the operator confirmed that one lowercase `a` appeared in the focused text field. ADB observed the events. The headset received the input through its built-in HID host.

During setup, restarting the helper left a saved bond without a working HID connection. Forgetting **GAGEDESKTOP** on the headset and removing the Quest's BLE and Classic bonds on Windows restored the D-pad pairing. Keep the helper running once it pairs for a test.

The expanded service in `3ol.3` showed one Boot and one Report subscription for the reconnected Quest 2. The selected encrypted host was ready in Report mode. The headset recorded exactly one `KEY_A DOWN` and one `KEY_A UP`, about 39 ms apart, and the operator confirmed text entry. Boot switching, LED writes, and isolation between two subscribers were verified with the local test harness.

For `3ol.4`, the operator confirmed that a key typed during capture went to the Quest and that Windows typing resumed after **Ctrl+Alt+F12**. While the target remained connected, Windows reported a successful all-keys-up notification. On a separate attempt, losing the connection stopped capture automatically and Windows reported the release as unreachable.

For `3ol.10`, the Windows helper initiated pairing with a freshly unpaired Quest 2 using WinRT custom `PairAsync`. The operator matched the numeric codes in the VR Input Relay dialog and on the Quest. Windows reported `Paired`, and the operator saw only the app’s dialog. Selecting the saved PC entry on the headset connected the keyboard with `EncryptionAndAuthentication` and active Boot and Report subscriptions. Windows reported successful press and release notifications, and the operator confirmed that a test key appeared in the Quest text field.
