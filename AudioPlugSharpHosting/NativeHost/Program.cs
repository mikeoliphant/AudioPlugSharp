using AudioPlugSharp;
using AudioPlugSharpStandalone;

namespace NativeHost;

/// <summary>NativeHost &lt;file&gt; [plugin id] [--audio &lt;driver&gt;] [--save-folder &lt;folder&gt;]: runs a CLAP or VST3 plugin as an
/// application.</summary>
static class Program
{
    const string Usage = "Usage: NativeHost <file> [plugin id] [--audio <driver>] [--save-folder <folder>]";

    [STAThread]
    static int Main(string[] args)
    {
        var names = new List<string>();
        string? driver = null;
        string? saveFolder = null;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--audio" && i + 1 < args.Length)
                driver = args[++i];
            else if (args[i] == "--save-folder" && i + 1 < args.Length)
                saveFolder = args[++i];
            else
                names.Add(args[i]);
        }

        if (names.Count is 0 or > 2 || names.Any(name => name.StartsWith("--")))
        {
            Console.Error.WriteLine(Usage);

            return 2;
        }

        Logger.LogUnhandledExceptions();

        try
        {
            return Run(names[0], names.Count > 1 ? names[1] : null, driver, saveFolder);
        }
        catch (Exception e)
        {
            string message = (e.InnerException ?? e).Message;

            Logger.Log($"Could not run {names[0]}: {e}");
            Console.Error.WriteLine($"Could not run {names[0]}: {message}");

            return 1;
        }
        finally
        {
            Logger.FlushAndShutdown();
        }
    }

    static int Run(string file, string? id, string? driver, string? saveFolder)
    {
        ChosenPlugin.Choose(file, id);

        // Creates the plugin, here on the main thread
        StandaloneHost host = StandaloneHost.ForPlugin<ChosenPlugin>();

        // Not the standalone's default, a folder with the plugin's name: that may be the plugin's own
        host.SaveFolder = saveFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PluginHost", host.Plugin!.PluginID);

        host.AudioDriver = driver;

        try
        {
            host.Run();
        }
        finally
        {
            (host.Plugin as IDisposable)?.Dispose();
        }

        return 0;
    }
}
