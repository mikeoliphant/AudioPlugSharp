using System.Text;

namespace AudioPlugSharpBridge.Interop;

/// <summary>
/// The format ids of a plugin, from its PluginID and LegacyPluginID. Projects find plugins by them: none of this may
/// ever change.
/// </summary>
internal static class PluginIds
{
    // The ABI's fixed string, less its terminating zero
    public const int MaxBytes = 127;

    /// <summary>Throws if the plugin has no usable id.</summary>
    public static void Check(IAudioPlugin plugin)
    {
        if (string.IsNullOrWhiteSpace(plugin.PluginID))
        {
            if (plugin.LegacyPluginID == 0)
                throw new InvalidOperationException("The plugin has no ID: set PluginID (for example \"com.mycompany.myplugin\") in its constructor");

            return;
        }

        if (Encoding.UTF8.GetByteCount(plugin.PluginID) > MaxBytes)
            throw new InvalidOperationException($"PluginID is longer than {MaxBytes} bytes: {plugin.PluginID}");
    }

    /// <summary>The PluginID; without one, the number as hex, as before 0.8.0.</summary>
    public static string Clap(IAudioPlugin plugin) =>
        string.IsNullOrWhiteSpace(plugin.PluginID) ? $"audioplugsharp.{plugin.LegacyPluginID:x16}" : plugin.PluginID;

    /// <summary>The legacy number; without one, the PluginID's hash.</summary>
    public static ulong Vst3(IAudioPlugin plugin) =>
        (plugin.LegacyPluginID != 0) ? plugin.LegacyPluginID : Hash(plugin.PluginID);

    /// <summary>FNV-1a (64 bits) of the text's UTF-8.</summary>
    public static ulong Hash(string text)
    {
        ulong hash = 0xcbf29ce484222325;

        foreach (byte b in Encoding.UTF8.GetBytes(text))
            hash = unchecked((hash ^ b) * 0x100000001b3);

        return hash;
    }
}
