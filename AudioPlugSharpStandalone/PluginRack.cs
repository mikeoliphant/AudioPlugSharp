using System.Reflection;
using AudioPlugSharp;

namespace AudioPlugSharpStandalone;

/// <summary>
/// The plugins of a host that runs several: loads and removes them while the audio runs, has a window for each one's
/// editor, and saves them as a session. Used on the UI thread. What the plugin list (<see cref="RackEditor"/>) asks for is
/// done at the next <see cref="Idle"/>: opening an editor isn't possible while the list's own editor handles input.
/// </summary>
internal class PluginRack
{
    // A plugin, or (without an instance) one of the session's that couldn't be loaded: it keeps its place and state.
    record Slot(string Path, PluginInstance? Instance, PluginWindow? Window)
    {
        // As last saved or loaded
        public byte[]? State { get; set; }

        // Of one that couldn't be loaded, for saving it again
        public bool EditorOpen { get; init; }

        public string Name => Instance?.Plugin.PluginName ?? $"{System.IO.Path.GetFileNameWithoutExtension(Path)} (not loaded)";
    }

    readonly PluginMixer mixer;
    readonly Action showAudioSettings;
    readonly IReadOnlyList<string> pluginFolders;
    readonly List<Slot> slots = new();
    readonly Queue<Action> requests = new();

    SessionStore store = new(SessionStore.DefaultFolder);
    List<AvailablePlugin> available = new();
    string message = "";
    int version;

    public PluginRack(PluginMixer mixer, Action showAudioSettings, IReadOnlyList<string> pluginFolders)
    {
        this.mixer = mixer;
        this.showAudioSettings = showAudioSettings;
        this.pluginFolders = pluginFolders;
    }

    /// <summary>The session last loaded or saved, or null.</summary>
    public string? SessionName { get; private set; }

    /// <summary>Another session: <see cref="SessionName"/> changed.</summary>
    public Action? SessionChanged { get; set; }

    /// <summary>The list of plugins, as an editor for the main window.</summary>
    public IAudioPluginEditor CreateEditor()
    {
        return PluginLoader.LoadRackEditor(
            () => version,
            () => message,
            () => slots.Select(s => s.Name).ToArray(),
            i => slots[i].Instance != null,
            FindAvailable,
            i => Request(() => Load(available[i].Path)),
            i => RequestFor(i, s => s.Window?.Open()),
            i => RequestFor(i, s => s.Window?.ToggleFullscreen()),
            i => RequestFor(i, Remove),
            () => SessionName,
            () => store.FindSessions(),
            name => store.Exists(name),
            name => Request(() => LoadSession(name)),
            name => Request(() => SaveSession(name)));
    }

    void Request(Action action)
    {
        requests.Enqueue(action);
    }

    void RequestFor(int index, Action<Slot> action)
    {
        Slot slot = slots[index];

        Request(() =>
        {
            if (slots.Contains(slot)) action(slot);
        });
    }

    string[] FindAvailable()
    {
        available = PluginScanner.Scan(pluginFolders);

        return available.Select(p => p.Name).ToArray();
    }

    void ShowMessage(string text)
    {
        message = text;
        version++;
    }

    /// <summary>Uses the sessions and settings in <paramref name="folder"/>.</summary>
    public void UseFolder(string folder)
    {
        store = new SessionStore(folder);
    }

    /// <summary>Opens the session last loaded or saved, if there is one.</summary>
    public void OpenLastSession()
    {
        if (store.LoadSettings().LastSession is string last && store.Exists(last)) LoadSession(last);
    }

    /// <summary>Loads the plugin, adds it to the running audio, and opens its editor. A failure shows in the list.</summary>
    public void Load(string path)
    {
        ShowMessage("");

        try
        {
            Open(Add(path, null));
        }
        catch (Exception e)
        {
            ShowMessage(LoadFailure(path, e));
        }
    }

    // Loads the plugin, with the state, and adds it to the running audio. If that throws, it isn't loaded.
    Slot Add(string path, byte[]? state)
    {
        PluginInstance? instance = null;

        try
        {
            instance = new PluginInstance(PluginLoader.Load(path)) { AudioSettingsRequested = showAudioSettings };

            instance.Initialize(state);

            var slot = new Slot(path, instance, new PluginWindow(instance)) { State = state };

            mixer.Add(instance);
            slots.Add(slot);
            version++;

            return slot;
        }
        catch
        {
            instance?.Dispose();

            throw;
        }
    }

    // Opens the plugin's editor. A failure shows in the list: the plugin runs without it.
    void Open(Slot slot)
    {
        try
        {
            slot.Window!.Open();
        }
        catch (Exception e)
        {
            Logger.Log($"{slot.Name}: could not open the editor: {e}");

            ShowMessage($"{slot.Name}: no editor ({e.Message})");
        }
    }

    static string LoadFailure(string path, Exception e)
    {
        Logger.Log($"Could not load {path}: {e}");

        Exception cause = e is TargetInvocationException { InnerException: Exception inner } ? inner : e;

        // The API it was built against isn't this one's
        string reason = cause is MissingMethodException or MissingFieldException or TypeLoadException
            ? "made for another version of AudioPlugSharp" : cause.Message;

        return $"{Path.GetFileNameWithoutExtension(path)}: not loaded ({reason})";
    }

    void Remove(Slot slot)
    {
        slots.Remove(slot);
        version++;

        if (slot.Instance == null) return;

        slot.Window!.Close();

        mixer.Remove(slot.Instance);

        LogFailure(slot.Instance);

        slot.Instance.Dispose();
    }

    // ---- sessions -----------------------------------------------------------------------------------------------

    // Replaces the plugins with the session's.
    void LoadSession(string name)
    {
        Session session;

        try
        {
            session = store.Load(name);
        }
        catch (Exception e)
        {
            Logger.Log($"Could not load the session {name}: {e}");

            ShowMessage($"{name}: not loaded ({e.Message})");

            return;
        }

        ShowMessage("");

        foreach (Slot slot in slots.ToArray())
            Remove(slot);

        foreach (SessionPlugin plugin in session.Plugins)
        {
            try
            {
                Slot slot = Add(Locate(plugin.Path), plugin.State);

                if (plugin.EditorOpen) Open(slot);
            }
            catch (Exception e)
            {
                slots.Add(new Slot(plugin.Path, null, null) { State = plugin.State, EditorOpen = plugin.EditorOpen });

                ShowMessage(LoadFailure(plugin.Path, e));
            }
        }

        UseSession(name);
    }

    // A plugin that isn't where it was: an installed one of the same name, if there is one.
    string Locate(string path)
    {
        if (File.Exists(path)) return path;

        string name = Path.GetFileNameWithoutExtension(path);

        return PluginScanner.Scan(pluginFolders).FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))?.Path ?? path;
    }

    void SaveSession(string name)
    {
        if (!SessionStore.IsValidName(name))
        {
            ShowMessage("That can't be a session's name");

            return;
        }

        try
        {
            store.Save(name, new Session(slots.Select(Saved).ToList()));
        }
        catch (Exception e)
        {
            Logger.Log($"Could not save the session {name}: {e}");

            ShowMessage($"{name}: not saved ({e.Message})");

            return;
        }

        ShowMessage($"Saved {name}");

        UseSession(name);
    }

    static SessionPlugin Saved(Slot slot)
    {
        if (slot.Instance == null) return new SessionPlugin(slot.Path, slot.State, slot.EditorOpen);

        // A plugin that can't give its state keeps the one it had
        try
        {
            slot.State = slot.Instance.GetState() ?? slot.State;
        }
        catch (Exception e)
        {
            Logger.Log($"{slot.Name}: could not get the state: {e}");
        }

        return new SessionPlugin(slot.Path, slot.State, slot.Window!.IsOpen);
    }

    void UseSession(string name)
    {
        SessionName = name;
        version++;

        store.SaveSettings(store.LoadSettings() with { LastSession = name });

        SessionChanged?.Invoke();
    }

    // ---- the host's ---------------------------------------------------------------------------------------------

    /// <summary>Does what was asked for, and runs the open editors.</summary>
    public void Idle(double secondsElapsed)
    {
        while (requests.TryDequeue(out Action? request))
        {
            try
            {
                request();
            }
            catch (Exception e)
            {
                Logger.Log("Plugin list: " + e);

                ShowMessage(e.Message);
            }
        }

        foreach (Slot slot in slots)
            slot.Window?.Idle(secondsElapsed);
    }

    /// <summary>The plugins' editors leave fullscreen.</summary>
    public void LeaveFullscreen()
    {
        foreach (Slot slot in slots)
            slot.Window?.LeaveFullscreen();
    }

    public void CloseWindows()
    {
        foreach (Slot slot in slots)
            slot.Window?.Close();
    }

    /// <summary>Once the audio stopped.</summary>
    public void Dispose()
    {
        foreach (Slot slot in slots)
        {
            if (slot.Instance == null) continue;

            LogFailure(slot.Instance);

            slot.Instance.Dispose();
        }
    }

    static void LogFailure(PluginInstance instance)
    {
        if (instance.ProcessFailure != null)
            Logger.Log($"{instance.Plugin.PluginName}: processing failed: {instance.ProcessFailure}");
    }
}
