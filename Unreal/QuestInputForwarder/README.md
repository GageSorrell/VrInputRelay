# Quest Input Forwarder for Unreal Engine

Copy `QuestInputForwarder` into your project's `Plugins` directory or the engine's `Engine/Plugins` directory. To use this checkout directly, create a directory junction from PowerShell:

```powershell
New-Item -ItemType Junction -Path '<YourProject>/Plugins/QuestInputForwarder' -Target '<Checkout>/Unreal/QuestInputForwarder'
```

Enable **Quest Input Forwarder** in the Plugins window and restart the editor. The **Quest Input** dropdown appears after the Play controls, to the right of **Meta XR Simulator** when the Meta editor plugin is enabled.

Open the menu to see the app connection and paired headsets. The selected headset is listed first. The menu connects to an already running app. Use **Launch Quest Input Forwarder** to start it in the notification area. The app must support the `QuestInputForwarder.Control` pipe. It registers its executable path when it starts. To select a different installation, set **App Path Override** under **Editor Preferences → Plugins → Quest Input Forwarder**.

**Forward keyboard during VR Preview** defaults to off and is saved in the project's per-user editor settings. This release stores the preference. Starting and stopping forwarding with VR Preview is tracked in QuestInput-vic.2.

The editor integration requires Win64. The runtime control-pipe code is enabled on Win64 in Debug, DebugGame, and Development.

## Build and test

Package the plugin with `Engine/Build/BatchFiles/RunUAT.bat BuildPlugin -Plugin="<absolute path to QuestInputForwarder.uplugin>" -Package="<output directory>" -TargetPlatforms=Win64`. In an editor with the plugin enabled, run the **QuestInputForwarder** automation tests. They use a private fake control pipe and do not launch or control the desktop app.

Licensed under the [MIT License](LICENSE).
