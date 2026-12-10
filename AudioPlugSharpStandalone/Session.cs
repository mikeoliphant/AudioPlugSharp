using System.Text.Json;
using AudioPlugSharp;

namespace AudioPlugSharpStandalone;

/// <summary>Where a window's client area's top left is on the screen (pixels).</summary>
internal record WindowPosition(int X, int Y);

/// <summary>An editor's size (units).</summary>
internal record EditorSize(uint Width, uint Height);

/// <summary>
/// A plugin in a session: where it is, its state, whether its editor is open, where the editor's window was (null if
/// it was never open), its window's layer among the session's open editors (a higher one is above), and whether the
/// window was maximized, with the editor's size to restore it to. Otherwise the editor's size is the plugin's, in its
/// state.
/// </summary>
internal record SessionPlugin(string Path, byte[]? State, bool EditorOpen, WindowPosition? EditorPosition = null,
    int EditorLayer = 0, bool EditorMaximized = false, EditorSize? EditorRestoredSize = null);

/// <summary>The plugins of a host that runs several, as saved.</summary>
internal record Session(IReadOnlyList<SessionPlugin> Plugins);

/// <summary>
/// The main window as it was: where its client area was (pixels), the plugin list's size (units), and whether it was
/// maximized (the position and size are then the ones it's restored to).
/// </summary>
internal record MainWindowPlace(int X, int Y, uint Width, uint Height, bool Maximized = false);

/// <summary>What the host of several plugins remembers between runs, whatever the session
/// (<c>MultiHostSettings.json</c>).</summary>
internal record StandaloneSettings
{
    /// <summary>The session last loaded or saved: opened at the start.</summary>
    public string? LastSession { get; init; }

    /// <summary>The main window when the host last closed: it opens there.</summary>
    public MainWindowPlace? MainWindow { get; init; }
}

/// <summary>
/// The sessions and the settings, in a folder: the user's AudioPlugSharp folder by default (where the logs are). A session
/// is a file named after it in the <c>Sessions</c> subfolder.
/// </summary>
internal class SessionStore
{
    const string Extension = ".json";

    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    readonly string sessionFolder;
    readonly string settingsFile;

    public SessionStore(string folder)
    {
        sessionFolder = Path.Combine(folder, "Sessions");
        settingsFile = Path.Combine(folder, "MultiHostSettings.json");
    }

    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AudioPlugSharp");

    /// <summary>The saved sessions' names.</summary>
    public string[] FindSessions()
    {
        if (!Directory.Exists(sessionFolder)) return [];

        return Directory.EnumerateFiles(sessionFolder, "*" + Extension)
            .Select(file => Path.GetFileNameWithoutExtension(file))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public bool Exists(string name) => IsValidName(name) && File.Exists(FileFor(name));

    /// <summary>Whether a session can have this name: it's a file's.</summary>
    public static bool IsValidName(string name) =>
        (name.Length > 0) && (name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0) && !name.StartsWith('.');

    public Session Load(string name)
    {
        return JsonSerializer.Deserialize<Session>(File.ReadAllText(FileFor(name)), Options) is { Plugins: not null } session
            ? session : throw new InvalidDataException("The session's file has no plugins");
    }

    public void Save(string name, Session session)
    {
        Write(FileFor(name), JsonSerializer.Serialize(session, Options));
    }

    public StandaloneSettings LoadSettings()
    {
        if (!File.Exists(settingsFile)) return new StandaloneSettings();

        try
        {
            return JsonSerializer.Deserialize<StandaloneSettings>(File.ReadAllText(settingsFile), Options) ?? new StandaloneSettings();
        }
        catch (Exception e)
        {
            Logger.Log("Could not read the settings, so starting from the defaults: " + e.Message);

            return new StandaloneSettings();
        }
    }

    public void SaveSettings(StandaloneSettings settings)
    {
        try
        {
            Write(settingsFile, JsonSerializer.Serialize(settings, Options));
        }
        catch (Exception e)
        {
            Logger.Log("Could not save the settings: " + e.Message);
        }
    }

    string FileFor(string name) => Path.Combine(sessionFolder, name + Extension);

    // Beside the file, then in its place: a failed write leaves the old one.
    static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        string temporary = path + ".tmp";

        File.WriteAllText(temporary, text);
        File.Move(temporary, path, overwrite: true);
    }
}
