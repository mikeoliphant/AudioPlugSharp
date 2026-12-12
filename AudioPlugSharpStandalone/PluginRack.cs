using System.Diagnostics;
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

        // The plugin's own state as of the last save or session load, to tell whether it changed since
        public byte[]? SavedState { get; set; }

        // Of one that couldn't be loaded, for saving it again
        public bool EditorOpen { get; init; }
        public WindowPosition? EditorPosition { get; init; }
        public int EditorLayer { get; init; }
        public bool EditorMaximized { get; init; }
        public EditorSize? EditorRestoredSize { get; init; }

        public string Name => Instance?.Plugin.PluginName ?? $"{System.IO.Path.GetFileNameWithoutExtension(Path)} (not loaded)";
    }

    readonly PluginMixer mixer;
    readonly Action showAudioSettings;
    readonly IReadOnlyList<string> pluginFolders;
    readonly List<Slot> slots = new();
    readonly Queue<Action> requests = new();

    // KWin and XWayland (KDE Plasma 6.5 on Wayland) can hang for good, both spinning, when X11 editor windows are closed
    // and others opened straight after: reloading a session over open editors always did, a session at startup
    // sometimes. So on Linux, nothing that opens or closes an editor's window comes sooner than this after the last one
    // (the main window counts at the first idle).
    static readonly TimeSpan WindowPause = OperatingSystem.IsLinux() ? TimeSpan.FromSeconds(0.5) : TimeSpan.Zero;

    // When an editor's window was last opened or closed (Stopwatch ticks; 0 until the first idle)
    long lastWindowChange;

    SessionStore store = new(SessionStore.DefaultFolder);
    List<AvailablePlugin> available = new();
    string message = "";
    int version;

    // Plugins added or removed since the last save or session load
    bool listChanged;

    // The question about unsaved changes the list shows (a new one has a new serial), and what follows a yes or no
    string? prompt;
    int promptSerial;
    Action? afterPrompt;

    /// <summary>The list's answers to the question about unsaved changes.</summary>
    public const int AnswerSave = 0, AnswerDontSave = 1, AnswerCancel = 2;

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
            i => RequestFor(i, slot =>
            {
                Remove(slot);

                listChanged = true;
            }),
            () => SessionName,
            () => store.FindSessions(),
            name => store.Exists(name),
            name => Request(() => AskThen($"loading {name}", () => LoadSession(name))),
            name => Request(() => SaveSession(name)),
            () => Request(() => AskThen("starting a new session", NewSession)),
            () => (promptSerial, prompt),
            (answer, name) => Request(() => Answer(answer, name)));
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

    /// <summary>The main window as it was when the host last closed, or null.</summary>
    public MainWindowPlace? LoadMainWindowPlace() => store.LoadSettings().MainWindow;

    public void SaveMainWindowPlace(MainWindowPlace place)
    {
        store.SaveSettings(store.LoadSettings() with { MainWindow = place });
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

            listChanged = true;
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

            if (instance != null) PluginLoader.Unload(instance.Plugin);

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

        WindowChanged();
    }

    void WindowChanged()
    {
        lastWindowChange = Stopwatch.GetTimestamp();
    }

    // Too soon after the last editor window was opened or closed to open or close another (WindowPause)
    bool WindowsSettling => Stopwatch.GetElapsedTime(lastWindowChange) < WindowPause;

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

        if (slot.Window!.IsOpen)
        {
            slot.Window.Close();

            WindowChanged();
        }

        mixer.Remove(slot.Instance);

        LogFailure(slot.Instance);

        slot.Instance.Dispose();

        // Its DLLs are let go at a later GC, so a rebuilt plugin can replace them
        PluginLoader.Unload(slot.Instance.Plugin);
    }

    // ---- sessions -----------------------------------------------------------------------------------------------

    // A session whose plugins are being loaded, one per idle, and the next one to load
    class SessionLoad(string name, Session session)
    {
        public string Name { get; } = name;
        public Session Session { get; } = session;
        public int Next { get; set; }

        // The editors to open once the plugins are loaded, with their layers
        public List<(Slot Slot, int Layer)> Editors { get; } = new();
    }

    SessionLoad? sessionLoad;

    // Replaces the plugins with the session's. They load one per idle, as when loaded by hand: on Linux, two editors
    // opened in one go froze the whole system.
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

        listChanged = false;

        sessionLoad = new SessionLoad(name, session);
    }

    // Loads the session's next plugin, or finishes the session once they're all loaded.
    void LoadNextSessionPlugin(SessionLoad load)
    {
        if (load.Next < load.Session.Plugins.Count)
        {
            SessionPlugin plugin = load.Session.Plugins[load.Next++];

            try
            {
                Slot slot = Add(Locate(plugin.Path), plugin.State);

                slot.Window!.Position = plugin.EditorPosition;
                slot.Window.Maximized = plugin.EditorMaximized;
                slot.Window.RestoredSize = plugin.EditorRestoredSize;

                if (plugin.EditorOpen) load.Editors.Add((slot, plugin.EditorLayer));
            }
            catch (Exception e)
            {
                slots.Add(new Slot(plugin.Path, null, null)
                {
                    State = plugin.State,
                    EditorOpen = plugin.EditorOpen,
                    EditorPosition = plugin.EditorPosition,
                    EditorLayer = plugin.EditorLayer,
                    EditorMaximized = plugin.EditorMaximized,
                    EditorRestoredSize = plugin.EditorRestoredSize,
                });
                version++;

                ShowMessage(LoadFailure(plugin.Path, e));
            }

            return;
        }

        // Then their editors, one per idle too, the lowest layer first: the one opened last is on top (in list order for
        // the same layer)
        if (load.Editors.Count > 0)
        {
            if (WindowsSettling) return;

            var next = load.Editors.MinBy(editor => editor.Layer);

            load.Editors.Remove(next);

            if (slots.Contains(next.Slot)) Open(next.Slot);

            return;
        }

        sessionLoad = null;

        // The states as the plugins give them back, not as in the file: a plugin's serializer may write them differently
        foreach (Slot slot in slots)
            slot.SavedState = CurrentState(slot);

        listChanged = false;

        UseSession(load.Name);
    }

    // No plugins, and no session (a save asks for a name).
    void NewSession()
    {
        ShowMessage("");

        foreach (Slot slot in slots.ToArray())
            Remove(slot);

        listChanged = false;

        UseSession(null);
    }

    // A plugin that isn't where it was: an installed one of the same name, if there is one.
    string Locate(string path)
    {
        if (File.Exists(path)) return path;

        string name = Path.GetFileNameWithoutExtension(path);

        return PluginScanner.Scan(pluginFolders).FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))?.Path ?? path;
    }

    // Returns whether it was saved.
    bool SaveSession(string name)
    {
        if (!SessionStore.IsValidName(name))
        {
            ShowMessage("That can't be a session's name");

            return false;
        }

        try
        {
            // The open editors' layers: the order they last had the focus in (the last one is on top)
            List<Slot> open = slots.Where(slot => slot.Window?.IsOpen == true).OrderBy(slot => slot.Window!.LastFocused).ToList();

            store.Save(name, new Session(slots.Select(slot => Saved(slot, open.IndexOf(slot))).ToList()));
        }
        catch (Exception e)
        {
            Logger.Log($"Could not save the session {name}: {e}");

            ShowMessage($"{name}: not saved ({e.Message})");

            return false;
        }

        foreach (Slot slot in slots)
            slot.SavedState = slot.State;

        listChanged = false;

        ShowMessage($"Saved {name}");

        UseSession(name);

        return true;
    }

    static SessionPlugin Saved(Slot slot, int layer)
    {
        if (slot.Instance == null)
            return new SessionPlugin(slot.Path, slot.State, slot.EditorOpen, slot.EditorPosition, slot.EditorLayer,
                slot.EditorMaximized, slot.EditorRestoredSize);

        // A plugin that can't give its state keeps the one it had
        try
        {
            slot.State = slot.Instance.GetState() ?? slot.State;
        }
        catch (Exception e)
        {
            Logger.Log($"{slot.Name}: could not get the state: {e}");
        }

        PluginWindow window = slot.Window!;

        return new SessionPlugin(slot.Path, slot.State, window.IsOpen, window.Position, Math.Max(layer, 0), window.Maximized,
            window.RestoredSize);
    }

    void UseSession(string? name)
    {
        SessionName = name;
        version++;

        store.SaveSettings(store.LoadSettings() with { LastSession = name });

        SessionChanged?.Invoke();
    }

    // ---- unsaved changes ----------------------------------------------------------------------------------------

    /// <summary>Whether plugins were added or removed, or a plugin's state changed, since the last save or session load.
    /// Asks the plugins for their states.</summary>
    public bool HasUnsavedChanges() => UnsavedChange() != null;

    // What's unsaved (the first change found), or null.
    string? UnsavedChange()
    {
        // Nothing to save while a session loads: only its plugins, as they were saved
        if (sessionLoad != null) return null;

        if (listChanged) return "plugins were added or removed";

        foreach (Slot slot in slots)
        {
            if (slot.Instance == null) continue;

            if (!CurrentState(slot).AsSpan().SequenceEqual(slot.SavedState))
                return $"{slot.Name}'s state changed";
        }

        return null;
    }

    /// <summary>
    /// Does <paramref name="proceed"/> now if nothing is unsaved; otherwise the list asks whether to save first ("Save the
    /// changes before <paramref name="what"/>?"), and it's done after Save (once saved) or Don't save, not after Cancel.
    /// </summary>
    public void AskThen(string what, Action proceed)
    {
        string? change = UnsavedChange();

        if (change == null)
        {
            proceed();

            return;
        }

        Logger.Log($"Unsaved changes before {what}: {change}");

        string session = SessionName != null ? $" to {SessionName}" : "";

        prompt = $"Save the changes{session} before {what}?";
        promptSerial++;
        afterPrompt = proceed;
        version++;
    }

    // The list's answer. Save without a session needs the name the list asked for.
    void Answer(int answer, string? name)
    {
        Action? proceed = afterPrompt;

        prompt = null;
        afterPrompt = null;
        version++;

        if ((proceed == null) || (answer == AnswerCancel)) return;

        if ((answer == AnswerSave) && !SaveSession(name ?? SessionName ?? "")) return;

        proceed();
    }

    // The plugin's state now (null for one that isn't loaded, or can't give it: as if unchanged, its last one).
    static byte[]? CurrentState(Slot slot)
    {
        if (slot.Instance == null) return slot.SavedState;

        try
        {
            return slot.Instance.GetState();
        }
        catch (Exception e)
        {
            Logger.Log($"{slot.Name}: could not get the state: {e}");

            return slot.SavedState;
        }
    }

    // ---- the host's ---------------------------------------------------------------------------------------------

    /// <summary>Does what was asked for, and runs the open editors.</summary>
    public void Idle(double secondsElapsed)
    {
        // The main window has just opened
        if (lastWindowChange == 0)
            WindowChanged();

        // While a session loads, the list's requests wait for it
        if (sessionLoad != null)
        {
            try
            {
                LoadNextSessionPlugin(sessionLoad);
            }
            catch (Exception e)
            {
                sessionLoad = null;

                Logger.Log("Plugin list: " + e);

                ShowMessage(e.Message);
            }
        }

        // Any of them may open or close windows (an editor, a session's): one at a time, WindowPause apart
        while ((sessionLoad == null) && !WindowsSettling && requests.TryDequeue(out Action? request))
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
        {
            slot.Instance?.ApplyControllerValues();
            slot.Window?.Idle(secondsElapsed);
        }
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
