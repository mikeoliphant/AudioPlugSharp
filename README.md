# AudioPlugSharp
Easily create CLAP and VST3 audio plugins in C#

AudioPlugSharp lets you write audio plugins in C# and use them in DAWs on Windows and Linux, as CLAP and VST3 plugins. User interfaces can be created with [UILayout](https://github.com/mikeoliphant/UILayout) (Windows and Linux) or WPF (Windows only) - see [Plugin Editors](Docs/Editors.md).

macOS is not currently directly supported. If you are interested in Mac support, and are willing to do some testing, please open an issue.

# Current Release

The current version is 0.8, which makes CLAP and VST3 plugins for Windows and Linux. Coming from 0.7? See [Upgrading From Earlier Versions](#upgrading-from-earlier-versions).

NuGet packages are available:

[AudioPlugSharp](https://www.nuget.org/packages/AudioPlugSharp) (Needed for all plugins)

[AudioPlugSharpBridge](https://www.nuget.org/packages/AudioPlugSharpBridge) (Needed to load your plugin in a DAW - it creates the CLAP and VST3 plugin files)

[AudioPlugSharpUILayout](https://www.nuget.org/packages/AudioPlugSharpUILayout) (Also needed for UILayout user interfaces)

[AudioPlugSharpWPF](https://www.nuget.org/packages/AudioPlugSharpWPF) (Also needed for WPF user interfaces)

[AudioPlugSharpStandalone](https://www.nuget.org/packages/AudioPlugSharpStandalone) (For running your plugin as an application of its own - see [Creating a Stand-Alone Application](#creating-a-stand-alone-application))

# Plugin Project Setup and Deployment

## NuGet Packages
Add the **AudioPlugSharpBridge** package to your plugin project (it brings in AudioPlugSharp). When you build, it creates your plugin in the output folder, ready to install:

- **clap/MyPlugin** - copy this folder to your CLAP plugin folder (**C:\Program Files\Common Files\CLAP** on Windows, **~/.clap** on Linux)
- **vst3/MyPlugin.vst3** - copy this to your VST3 plugin folder (**C:\Program Files\Common Files\VST3** on Windows, **~/.vst3** on Linux)

The plugin is created for the platform you build on. To create Linux plugins on Windows (or the other way around), add for example **-p:AudioPlugSharpBridgeRuntimeIdentifier=linux-x64** (or **linux-arm64**, **win-x64**) to your build.

## Plugin ID
Set **PluginID** in your plugin's constructor to a unique name such as **com.mycompany.myplugin**. DAW projects find your plugin by it, so never change it once you have released the plugin.

## Latency
If your plugin delays the sound, set **LatencySamples** in **InitializeProcessing**, so DAWs can compensate for it. You can change it later (but not from **Process**): the DAW then restarts your plugin's processing. While bypassed, the plugin should still delay the sound by that much.

If something else needs **InitializeProcessing** to run again, call **Host.RequestRestart()** (not from **Process**).

## State
What your plugin saves besides its parameters goes in a class derived from **AudioPluginSaveState** (set **SaveStateData** in the constructor). When something in it changes, such as a loaded file, call **Host.StateChanged()** once, so the DAW knows that the project needs saving. Parameters don't need it.

## Static Data
A class's static constructor (and its static field initializers) runs the first time the class is used. Before the DAW starts your plugin's audio, AudioPlugSharp runs your **Process** once on silence, so what that reaches is set up off the audio thread. If a class with expensive static data (a large table, a file, anything that allocates) is first used only on another path - a note, a parameter change, real input - its setup runs on the audio thread. Use it once beforehand instead, for example in **InitializeProcessing**. The log shows each activation's audio-thread allocations.

## Requirements
Plugins need the .NET 10 runtime (or newer) to be installed. On Windows, install the **.NET Desktop Runtime**, which also covers WPF.

On Linux, plugins work on Ubuntu 22.04 or newer (or similarly recent distributions), on x64 and arm64. To install the .NET runtime on Ubuntu:

```bash
sudo apt update
sudo apt install dotnet-runtime-10.0
```

On Ubuntu 22.04, first add the .NET backports repository with ```sudo add-apt-repository ppa:dotnet/backports```.

## Logs
AudioPlugSharp writes its logs to **%APPDATA%\AudioPlugSharp** on Windows (**~/.config/AudioPlugSharp** on Linux): one file per session, keeping the last ten. If a plugin doesn't load at all - for example because the .NET runtime is missing - look in **native.log** there.

## Upgrading From Earlier Versions
Plugins written for version 0.7 need some changes, mostly in their user interface code: the DAW now provides the window your editor draws into. The C++/CLI bridge (**AudioPlugSharpVst3**) is replaced by **AudioPlugSharpBridge**. See the [migration notes](Docs/Migration-0.8.md) for details.

# Examples

The [Examples](Examples) folder has a project for each of these:

- **[SimpleExample](Examples/SimpleExample/SimpleExamplePlugin.cs)**: a mono gain with no editor of its own. The simplest plugin.
- **[MidiExample](Examples/MidiExample/MidiExamplePlugin.cs)**: a simple sine-wave synthesizer, playing MIDI notes.
- **[ParameterEditorExample](Examples/ParameterEditorExample/ParameterEditorExamplePlugin.cs)**: a drive (mono in, stereo out) whose editor is generated automatically from its parameters.
- **[UILayoutExample](Examples/UILayoutExample/UILayoutExamplePlugin.cs)**: a gain, pan and mute (mono in, stereo out) with an editor of its own built with UILayout.
- **[WPFExample](Examples/WPFExample/WPFExamplePlugin.cs)**: a gain and pan (mono in, stereo out) with a WPF editor. Windows only.

Here are some examples of some larger projects using AudioPlugSharp:

[ChartPlayer](https://github.com/mikeoliphant/ChartPlayer), an app for playing along to song charts synchronized to music recordings.

[Stompbox](https://github.com/mikeoliphant/StompboxUI), guitar amplifier and effects simulation.


# Creating a Stand-Alone Application

**AudioPlugSharpStandalone** runs your plugin as an application, on Windows and Linux, with its editor and a status bar showing the audio device and how busy the plugin is. Build it from this repository, then start it with your plugin's DLL from its build output:

```bash
dotnet build AudioPlugSharpStandalone -c Release
AudioPlugSharpStandalone/bin/Release/net10.0/AudioPlugSharpStandalone path/to/MyPlugin.dll
```

Audio goes through ASIO (Windows), ALSA (Linux) or JACK (where it is installed). Click **Audio** in the status bar to choose the driver, device, channels, sample rate and buffer size, and to test them with a tone or by looping the inputs back. Your choices and the plugin's state are saved, in a folder named after the plugin in your application data folder.

Your plugin's channels go to the chosen channels in order. A mono plugin plays on the first two outputs, and a single input channel feeds all of your plugin's inputs.

Options:

- **--save-folder <folder>** - keep the plugin's state and audio settings somewhere else
- **--audio <driver>**, **--audio-device <name>**, **--sample-rate <hz>**, **--buffer-size <frames>** - choose the audio device from the command line
- **--list-audio** - list the audio drivers and their devices

To make an application of your own for your plugin, create a console project that references the **AudioPlugSharpStandalone** package and your plugin project, with this as its program:

```csharp
using AudioPlugSharpStandalone;

class Program
{
    [STAThread]
    static void Main() => StandaloneHost.ForPlugin<MyPlugin>().Run();
}
```

Also add `<TieredCompilation>false</TieredCompilation>` to the project's properties, as AudioPlugSharpStandalone does: it avoids dropouts at small buffer sizes.

For a plugin that takes MIDI (**HasMidiInput = true** in its constructor), choose the MIDI inputs in the **Audio** settings. MIDI output is not supported yet.

# AudioPlugSharp Building Instructions

You will need the .NET 10 SDK, CMake (https://cmake.org) and a C++ compiler (Visual Studio on Windows; GCC or Clang and the X11 development files, such as **libx11-dev**, on Linux). On Ubuntu:

```bash
sudo apt install dotnet-sdk-10.0 cmake g++ libx11-dev
```

From a shell, run the following:

```bash
git clone --recursive https://github.com/mikeoliphant/AudioPlugSharp
cd AudioPlugSharp
cmake -S AudioPlugSharpBridge/Native -B build
cmake --build build --config Release
```

This builds everything, including CLAP and VST3 versions of the examples in **build/bin/clap** and **build/bin/vst3**. You can also load **AudioPlugSharp.sln** in Visual Studio to work on the C# code.
