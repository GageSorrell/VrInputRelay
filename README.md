# VR Input Relay

Use a Windows PC's physical keyboard as a Bluetooth Low Energy keyboard for a Meta Quest 2. The headset uses its built-in Bluetooth settings. Forwarding starts when you explicitly select **Start forwarding** or run the CLI's `start` command.

## Local setup

- Windows 11 x64 with an enabled Bluetooth adapter and a Windows driver that supports the BLE peripheral role. `doctor` checks the default adapter.
- Node.js 26.15.0 and npm 12.0.2 or newer on `PATH`.
- The .NET 10 SDK with the x64 .NET Desktop Runtime. The WinUI build restores its Windows App SDK and Windows SDK Build Tools through NuGet.

Run these commands from the repository root in PowerShell.

```powershell
npm install
npm run build
npm test
npm run cli -- doctor
npm run app
```

The root build builds the native Bluetooth helper, compiles the TypeScript CLI, and builds the WinUI app. The CLI and app commands build the CLI and native helper automatically. Tests cover the TypeScript package, native helper, and app. Run `npm run lint` for the TypeScript lint checks and `npm run check -w vr-input-relay` for type checking.

The CLI entry point is `Package/Distribution/Main.js`, the helper is under `Package/Distribution/KeyboardPrototype`, and the app is under `Application/VrInputRelay.App/Distribution`. .NET projects put intermediate files in their `Intermediate` directories.

In VS Code, open `VrInputRelay.code-workspace` with the Microsoft C# extension installed. Select **Build and launch VR Input Relay** in **Run and Debug** and press **F5**. The profile runs the root build and then launches the WinUI app.

## Pair and forward

Use one interface at a time. To switch to the CLI, quit the app from its tray icon so it releases the Bluetooth provider.

### Desktop app

1. Run `npm run app` and click **Pair a headset**.
2. On the Quest, open **Settings → Devices → Bluetooth → Pair new device** to make the headset discoverable. Guided pairing looks for a Bluetooth name starting with **Quest** or **Meta Quest**.
3. Compare the code in the **VR Input Relay** dialog with the code on the Quest and select **Pair** on both. If the keyboard does not connect automatically, select the saved PC entry on the Quest. Wait for the headset to become ready in the app.
4. Focus a text field on the Quest and click **Start forwarding** in the Windows app. Click **Stop forwarding** or press **Ctrl+Alt+F12** on the PC to restore local typing.

### CLI

```powershell
npm run cli -- pair
npm run cli -- devices
npm run cli -- start --device 1
```

While `pair` is running, use the same headset Bluetooth menu and pairing prompts as in the app. Replace `1` with the headset's number from `devices`, or use its name. Keep `start` running while typing on the headset. **Ctrl+Alt+F12** restores Windows typing. Follow the CLI prompt to forward again, or press **Ctrl+C** to exit.

Windows can show an **Add a device** notification if you select an unpaired PC entry on the Quest before the VR Input Relay dialog appears. Cancel that pairing on the Quest and return to **Pair new device**. Windows handles the notification for that headset-initiated request.

## Forget a headset

In the desktop app, stop forwarding, select the headset, click **Forget headset**, and confirm. With the desktop app closed, you can also use the CLI. Replace `1` with the number shown by `devices`, or pass the headset's name or ID.

```powershell
npm run cli -- devices
npm run cli -- forget --device 1
```

This removes the pairing from Windows. To pair again, remove the PC's keyboard entry from the headset's Bluetooth settings first.

## Paired headset receives no input

1. Wake the headset and focus a text field. Select the headset and explicitly start forwarding. If the app shows the headset is ready, **Send a test key (the letter A)** checks delivery to the focused field.
2. Check the selected device's readiness in the app or run `npm run cli -- status` with the app closed. A saved pairing can still be disconnected or waiting for the headset to subscribe to keyboard input. Select the PC's keyboard entry in the Quest Bluetooth menu to reconnect, then start forwarding again once it is ready.
3. If the connection or code confirmation stalls, stop the CLI or quit the app, toggle Bluetooth off and back on in Windows, and retry. If the saved bond still fails, follow the steps above to forget the headset and pair again.
4. If advertising fails or the keyboard never appears, close other instances of the app or CLI and run `npm run cli -- doctor`. Check that the default radio is on and reports BLE peripheral support. Update the adapter driver or use an adapter with peripheral-role support if required.

## Keyboard and Bluetooth limits

- The PC is discoverable over Bluetooth while advertising. Forwarding targets one ready headset at a time and sends physical keyboard input as standard HID reports. The Quest's keyboard layout determines which characters appear. Software-injected keys stay on Windows. Mouse and controller input are outside the scope of keyboard forwarding.
- **Ctrl+Alt+F12** is reserved for stopping forwarding locally. **Ctrl+Alt+Del** and the Windows secure desktop remain under Windows control.
- A headset disconnect or suspend, PC lock or suspend, loss of the input desktop, or delivery failure stops capture and restores local typing. Start forwarding again after the headset returns to Ready.

Released under the [MIT License](LICENSE).
