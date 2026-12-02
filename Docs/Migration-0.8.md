# Migrating From 0.7 to 0.8

Version 0.8 replaces the Windows-only C++/CLI VST3 bridge with CLAP and VST3 support on Windows and Linux. Your audio code (processing, ports, parameters, MIDI) mostly stays as it is. The changes are in project setup, in editor (user interface) code, and one line for plugins that use MIDI.

## Project Setup

- Replace the **AudioPlugSharpVst3** package with **AudioPlugSharpBridge**.
- Building now creates your plugin in the output folder: **clap/MyPlugin** and **vst3/MyPlugin.vst3**. See the [README](../README.md) for where to install them.
- The VST3 plugin is now the **MyPlugin.vst3** folder that the build creates, instead of a folder you named yourself with **MyPluginBridge.vst3** in it. Remove the old folder from your VST3 folder: both have the same plugin ID, so the DAW would see the plugin twice.
- Plugins need the .NET 10 runtime (on Windows, the **.NET Desktop Runtime**).

## Existing DAW Projects

**PluginID** is now a string, for new plugins. In an existing plugin, rename it to **LegacyPluginID** and keep the number:

```csharp
LegacyPluginID = 0x1E92758E710B4947;
```

Projects saved with 0.7 then load unchanged in 0.8's VST3 plugin: the plugin ID, the parameter IDs and the saved state are the same. You can set **PluginID** as well, for the CLAP plugin's ID, but not if you have released a CLAP version without it: its projects wouldn't find the plugin. A project does not switch from the VST3 to the CLAP version of a plugin by itself.

## Editors

The DAW now provides the window, and your editor draws into it. The old editor methods are replaced:

| 0.7 | 0.8 |
|---|---|
| ShowEditor(parentWindow) | OpenEditor(window, windowType, scale) |
| HideEditor() | CloseEditor() |
| ResizeEditor(width, height) | SetEditorSize(width, height), and CanResizeEditor |
| GetDpiScale() | the scale passed to OpenEditor, and SetEditorScale when it changes |
| InitializeEditor() | (part of OpenEditor) |
| | EditorIdle (called regularly) and EditorInput (mouse and keys) |

Most plugins don't implement these themselves: the WPF and UILayout base classes do. See [Plugin Editors](Editors.md) for how editors work now.

### WPF Editors

Keep deriving from **AudioPluginWPF** and overriding **GetEditorView**. Remove any use of the **EditorWindow** property and **GetDpiScale**, which are gone. WPF editors work on Windows only.

### UILayout Editors

Instead of creating and running your own editor window, derive from **AudioPluginUILayout** (the **AudioPlugSharpUILayout** project), set **EditorWidth** and **EditorHeight**, and override **CreateEditorUI**. Your editor then works on Windows and Linux. See [UILayout Editors](Editors.md#uilayout-editors) for resizing, smooth drawing, keyboard handling and fullscreen.

## Parameters

Knobs and sliders should now call the parameter's **BeginEdit()** and **EndEdit()** around a drag, so the DAW records the movement as one gesture. See [Parameters](Editors.md#parameters).

## MIDI

Plugins no longer get MIDI by default. If yours uses notes, poly pressure or **AddMidiControllerMapping**, set **HasMidiInput = true** in its constructor. Otherwise **HandleNoteOn** and the others aren't called, and **AddMidiControllerMapping** throws.

## Stand-Alone Applications

**AudioPlugSharpHost** and **AudioPlugSharpJack** are replaced by **AudioPlugSharpStandalone**, which runs your plugin as an application on Windows and Linux, with ASIO, ALSA or JACK audio - either your plugin's DLL as it is, or an application of your own with a one-line program (`StandaloneHost.ForPlugin<MyPlugin>().Run()`). See [Creating a Stand-Alone Application](../README.md#creating-a-stand-alone-application). It has MIDI input, but no MIDI output yet.
