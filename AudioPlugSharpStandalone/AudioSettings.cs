using System.Text.Json;
using AudioIOSharp;
using AudioPlugSharp;

namespace AudioPlugSharpStandalone;

/// <summary>A window's place relative to another's top left, in logical units.</summary>
internal record WindowOffset(int X, int Y);

/// <summary>
/// The standalone host's audio settings, kept next to the plugin's state (<c>AudioSettings.json</c> in the save
/// folder): the configuration in use, and the last one used with each driver, so choosing a driver again brings back
/// its device, channels, rate and buffer size.
///
/// The global settings (<see cref="GlobalFileName"/>, in the user's AudioPlugSharp folder) are the same, shared by every
/// standalone host: saved and loaded from the settings panel, and where a host without settings of its own starts.
/// </summary>
internal class AudioSettings
{
    public const string FileName = "AudioSettings.json";
    public const string GlobalFileName = "GlobalAudioSettings.json";

    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public AudioConfig Config { get; set; } = new();

    public Dictionary<string, AudioConfig> ByDriver { get; set; } = new();

    /// <summary>Where the user last moved the settings window: its client area's top left from the main window's
    /// (logical units), or null for the default place.</summary>
    public WindowOffset? SettingsWindow { get; set; }

    /// <summary>The configuration last used with a driver, or null.</summary>
    public AudioConfig? For(string driver) =>
        ByDriver.FirstOrDefault(d => string.Equals(d.Key, driver, StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>A configuration is in use: it's the one to start with next time, and the one to come back to for its
    /// driver.</summary>
    public void Remember(AudioConfig config)
    {
        Config = config;
        foreach (string key in ByDriver.Keys.Where(k => string.Equals(k, config.Driver, StringComparison.OrdinalIgnoreCase)).ToList())
            ByDriver.Remove(key);
        ByDriver[config.Driver] = config;
    }

    public static bool Exists(string folder, string fileName = FileName) => File.Exists(Path.Combine(folder, fileName));

    public static AudioSettings Load(string folder, string fileName = FileName)
    {
        string path = Path.Combine(folder, fileName);
        if (!File.Exists(path))
            return new AudioSettings();
        try
        {
            return JsonSerializer.Deserialize<AudioSettings>(File.ReadAllText(path), Options) ?? new AudioSettings();
        }
        catch (Exception e)
        {
            Logger.Log($"Could not read the audio settings ({fileName}), so starting from the defaults: " + e.Message);
            return new AudioSettings();
        }
    }

    /// <summary>Saves the settings. Returns false (and logs why) if they couldn't be.</summary>
    public bool Save(string folder, string fileName = FileName)
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, fileName), JsonSerializer.Serialize(this, Options));

            return true;
        }
        catch (Exception e)
        {
            Logger.Log($"Could not save the audio settings ({fileName}): " + e.Message);

            return false;
        }
    }
}
