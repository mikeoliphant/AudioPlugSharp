using System.Runtime.InteropServices;

namespace AudioPlugSharpStandalone;

/// <summary>A plugin that can be loaded: the name of its assembly, and where it is.</summary>
internal record AvailablePlugin(string Name, string Path);

/// <summary>
/// Finds the AudioPlugSharp plugins installed in the CLAP and VST3 folders, from their files alone (no plugin is loaded):
/// the assembly with the .clap's or .vst3's name, beside the bridge. Plugins made with AudioPlugSharp before 0.8 have no
/// bridge, and WPF editors aren't supported here: neither is listed. A plugin found more than once (both formats, or
/// several folders) is listed once, as its most recently built copy.
/// </summary>
internal static class PluginScanner
{
    const string BridgeFile = "AudioPlugSharpBridge.dll";
    const string WpfFile = "AudioPlugSharpWPF.dll";

    /// <summary>Finds the plugins in the default folders and in <paramref name="moreFolders"/>.</summary>
    public static List<AvailablePlugin> Scan(IEnumerable<string> moreFolders)
    {
        var found = new Dictionary<string, (AvailablePlugin Plugin, DateTime Built)>(StringComparer.OrdinalIgnoreCase);

        foreach (string folder in moreFolders.Concat(DefaultFolders()))
        {
            if (!Directory.Exists(folder)) continue;

            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };

            foreach (string bridge in Directory.EnumerateFiles(folder, BridgeFile, options))
            {
                string? path = PluginIn(Path.GetDirectoryName(bridge)!);

                if (path == null) continue;

                string name = Path.GetFileNameWithoutExtension(path);
                DateTime built = File.GetLastWriteTimeUtc(path);

                // The newest copy: an older one may be built against an AudioPlugSharp this host can't load
                if (found.TryGetValue(name, out var other) && (other.Built >= built)) continue;

                found[name] = (new AvailablePlugin(name, path), built);
            }
        }

        return found.Values.Select(f => f.Plugin).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // The plugin's assembly in a folder that has the bridge, or null.
    static string? PluginIn(string folder)
    {
        if (File.Exists(Path.Combine(folder, WpfFile))) return null;

        // A CLAP folder: <Name>.clap beside <Name>.dll
        foreach (string clap in Directory.EnumerateFiles(folder, "*.clap"))
        {
            string path = Path.ChangeExtension(clap, ".dll");

            if (File.Exists(path)) return path;
        }

        // A VST3 bundle: <Name>.vst3/Contents/<platform>/<Name>.dll
        string? contents = Path.GetDirectoryName(folder);
        string? bundle = Path.GetDirectoryName(contents);

        if ((Path.GetFileName(contents) == "Contents") && (bundle != null) && bundle.EndsWith(".vst3", StringComparison.OrdinalIgnoreCase))
        {
            string path = Path.Combine(folder, Path.GetFileNameWithoutExtension(bundle) + ".dll");

            if (File.Exists(path) && Path.GetFileName(folder) == PlatformFolder) return path;
        }

        return null;
    }

    static string PlatformFolder
    {
        get
        {
            string architecture = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "x86_64",
                Architecture.Arm64 => OperatingSystem.IsWindows() ? "arm64" : "aarch64",
                _ => "",
            };

            return architecture + (OperatingSystem.IsWindows() ? "-win" : "-linux");
        }
    }

    static IEnumerable<string> DefaultFolders()
    {
        foreach (string format in new[] { "CLAP", "VST3" })
        {
            if (OperatingSystem.IsWindows())
            {
                yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Common", format);
                yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), format);
            }
            else
            {
                string name = format.ToLowerInvariant();

                yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "." + name);
                yield return Path.Combine("/usr/local/lib", name);
                yield return Path.Combine("/usr/lib", name);
            }
        }
    }
}
