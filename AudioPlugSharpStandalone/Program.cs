using System.Runtime.InteropServices;
using AudioIOSharp;
using AudioPlugSharp;

namespace AudioPlugSharpStandalone;

/// <summary>
/// AudioPlugSharpStandalone: runs any AudioPlugSharp plugin from its build output as an application. Without a plugin (or
/// with several), it runs several plugins at once, loaded from its window: those installed (CLAP, VST3).
/// <code>
/// AudioPlugSharpStandalone [options] [&lt;plugin.dll&gt; ...]
///   --plugins &lt;folder&gt;       another folder with plugins that can be loaded (can be repeated)
///   --save-folder &lt;folder&gt;   where the plugin's state and audio settings are kept (default: a folder named after
///                             the plugin in the user's application data)
///   --audio &lt;driver&gt;         None (the internal clock), ASIO, ALSA or JACK
///   --audio-device &lt;name&gt;    the driver's device
///   --sample-rate &lt;hz&gt;       the device's sample rate
///   --buffer-size &lt;frames&gt;   the device's buffer size
///   --console                 shows the log in a console (Windows: a console window, unless started from a terminal)
/// AudioPlugSharpStandalone --list-audio
/// </code>
/// Audio choices are saved, and used from then on.
/// </summary>
static class Program
{
    const string Usage = """
        Usage: AudioPlugSharpStandalone [options] [<plugin.dll> ...]
          --plugins <folder>       another folder with plugins to load from (can be repeated)
          --save-folder <folder>   where the plugin's state and audio settings are kept
          --audio <driver>         None (the internal clock), ASIO, ALSA or JACK
          --audio-device <name>    the driver's device
          --sample-rate <hz>       the device's sample rate
          --buffer-size <frames>   the device's buffer size
          --console                shows the log in a console
        AudioPlugSharpStandalone --list-audio   lists the audio drivers and their devices
        """;

    [STAThread]
    static int Main(string[] args)
    {
        bool console = args.Contains("--console");

        UseConsole(console);

        if (console)
            Logger.WriteToStdErr = true;

        Logger.LogUnhandledExceptions();

        try
        {
            return Run(args);
        }
        catch (UsageException)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }
    }

    static int Run(string[] args)
    {
        string? saveFolder = null, driver = null, device = null;
        var pluginPaths = new List<string>();
        var pluginFolders = new List<string>();
        int? sampleRate = null, bufferSize = null;
        bool listAudio = false;
        for (int i = 0; i < args.Length; i++)
        {
            string? Value() => i + 1 < args.Length ? args[++i] : null;
            switch (args[i])
            {
                case "--plugins": pluginFolders.Add(Value() ?? throw Fail()); break;
                case "--save-folder": saveFolder = Value() ?? throw Fail(); break;
                case "--audio": driver = Value() ?? throw Fail(); break;
                case "--audio-device": device = Value() ?? throw Fail(); break;
                case "--sample-rate": sampleRate = Number(Value()); break;
                case "--buffer-size": bufferSize = Number(Value()); break;
                case "--list-audio": listAudio = true; break;
                case "--console": break; // Main
                default:
                    if (args[i].StartsWith("--"))
                        throw Fail();
                    pluginPaths.Add(args[i]);
                    break;
            }
        }

        if (listAudio)
            return ListAudio();

        StandaloneHost host;

        if ((pluginPaths.Count == 1) && (pluginFolders.Count == 0))
        {
            try
            {
                host = new StandaloneHost(PluginLoader.Load(pluginPaths[0]));
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"Could not load {pluginPaths[0]}: {e.Message}");

                return 1;
            }
        }
        else
        {
            host = new StandaloneHost(pluginFolders, pluginPaths);
        }

        host.AudioDriver = driver;
        host.AudioDevice = device;
        host.AudioSampleRate = sampleRate;
        host.AudioBufferSize = bufferSize;

        if (saveFolder != null) host.SaveFolder = Path.GetFullPath(saveFolder);
        try
        {
            host.Run();
        }
        finally
        {
            Logger.FlushAndShutdown(); // the log is written on a thread of its own: its last lines, before the process ends
        }
        return 0;
    }

    // Windows: the program is a GUI one (WinExe), with no console of its own. Started from a terminal, it writes to the
    // terminal's console; with --console, it opens one. Output already redirected (to a file or a pipe) stays as it is.
    static void UseConsole(bool open)
    {
        if (!OperatingSystem.IsWindows())
            return;

        if (GetStdHandle(StdErrorHandle) != 0)
            return;

        if (!AttachConsole(AttachParentProcess) && open)
            AllocConsole();
    }

    const int StdErrorHandle = -12;
    const int AttachParentProcess = -1;

    [DllImport("kernel32.dll")]
    static extern nint GetStdHandle(int handle);

    [DllImport("kernel32.dll")]
    static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll")]
    static extern bool AllocConsole();

    static int Number(string? value) => int.TryParse(value, out int n) && n > 0 ? n : throw Fail();

    static UsageException Fail() => new();

    class UsageException : Exception;

    // Every driver's devices, with their channels, rates and buffer sizes.
    static int ListAudio()
    {
        using var engine = new AudioEngine(new AudioConfig(), AudioEngine.PlatformDrivers("AudioPlugSharpStandalone"));
        foreach (AudioDriver driver in engine.Drivers)
        {
            Console.WriteLine($"{driver.DriverName}:");
            foreach (string device in driver.Devices().GetAwaiter().GetResult())
            {
                try
                {
                    AudioDeviceInfo info = driver.Info(device).GetAwaiter().GetResult();
                    Console.WriteLine($"  {device}");
                    Console.WriteLine($"    inputs:       {(info.Inputs.Count > 0 ? string.Join(", ", info.Inputs) : "(none)")}");
                    Console.WriteLine($"    outputs:      {(info.Outputs.Count > 0 ? string.Join(", ", info.Outputs) : "(none)")}");
                    Console.WriteLine($"    sample rates: {string.Join(", ", info.SampleRates)} (now {info.DefaultSampleRate})");
                    Console.WriteLine($"    buffer sizes: {string.Join(", ", info.BufferSizes)} (preferred {info.DefaultBufferSize})");
                    Console.WriteLine($"    MIDI inputs:  {(info.MidiInputs.Count > 0 ? string.Join(", ", info.MidiInputs) : "(none)")}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  {device}: {ex.Message}");
                }
            }
        }
        return 0;
    }
}
