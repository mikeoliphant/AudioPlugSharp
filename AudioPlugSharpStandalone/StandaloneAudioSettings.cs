using AudioIOSharp;
using AudioPlugSharp;

namespace AudioPlugSharpStandalone;

/// <summary>A window's place relative to another's top left, in logical units.</summary>
internal record WindowOffset(int X, int Y);

/// <summary>
/// The standalone host's audio settings (AudioIOSharp's <see cref="AudioSettings"/>), kept next to the plugin's state
/// (<c>AudioSettings.json</c> in the save folder), with where the user last moved the settings window.
///
/// The global settings (<see cref="GlobalFileName"/>, in the user's AudioPlugSharp folder) are the same, shared by every
/// standalone host: saved and loaded from the settings panel, and where a host without settings of its own starts.
/// </summary>
internal class StandaloneAudioSettings : AudioSettings
{
    public const string FileName = "AudioSettings.json";
    public const string GlobalFileName = "GlobalAudioSettings.json";

    /// <summary>Where the user last moved the settings window: its client area's top left from the main window's
    /// (logical units), or null for the default place.</summary>
    public WindowOffset? SettingsWindow { get; set; }

    public static bool Exists(string folder, string fileName = FileName) => File.Exists(Path.Combine(folder, fileName));

    /// <summary>The settings in a folder; new ones if there are none, or they can't be read (logged).</summary>
    public static StandaloneAudioSettings LoadFrom(string folder, string fileName = FileName) =>
        Load<StandaloneAudioSettings>(Path.Combine(folder, fileName), Logger.Log);

    /// <summary>Saves the settings in a folder. Returns false (and logs why) if they couldn't be.</summary>
    public bool SaveIn(string folder, string fileName = FileName) => Save(Path.Combine(folder, fileName), Logger.Log);
}
