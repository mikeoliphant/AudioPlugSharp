using System.Diagnostics;
using AudioIOSharp;
using AudioIOSharp.UILayout;
using AudioPlugSharp;
using UILayout.Windowing;

namespace AudioPlugSharpStandalone;

/// <summary>
/// Runs a plugin as an application. The host owns the plugin (a <see cref="PluginInstance"/>, which is the host the
/// plugin sees), the audio device and the window: it opens the plugin's
/// editor in a window of its own and drives it as the DAW adapters do (IAudioPluginEditor: open, idle, input,
/// resize, scale, close), so the same editor code runs in a DAW and standalone.
///
/// An application of its own for a plugin built into it:
/// <code>
/// [STAThread]
/// static void Main() => StandaloneHost.ForPlugin&lt;MyPlugin&gt;().Run();
/// </code>
/// The plugin always runs in a load context of its own (<see cref="PluginLoader"/>), as in a DAW: the host's status
/// bar has its own UILayout, and UILayout supports one layout per copy.
///
/// The plugin's state is restored when it starts and saved when it closes (<see cref="SaveFolder"/>). Audio runs
/// through AudioIOSharp: ASIO, ALSA, JACK, or its internal clock (no device, the default). The audio configuration is saved
/// in the save folder too, with the last one used with each driver; <see cref="AudioDriver"/>,
/// <see cref="AudioDevice"/>, <see cref="AudioSampleRate"/> and <see cref="AudioBufferSize"/> change it for a run (and
/// from then on).
///
/// A host without a plugin of its own (the AudioPlugSharpStandalone program without one) loads plugins while it runs: its
/// window shows the list of them instead of an editor, and each has a window (<see cref="PluginRack"/>).
///
/// The status strip below the editor shows the audio device and opens the audio settings. An app that opens them from
/// its own UI hides it (<see cref="StatusStripMode"/>) and calls <see cref="IStandaloneHost.ShowAudioSettings"/>.
/// </summary>
public class StandaloneHost : IInputTarget
{
    // The plugin, for a host of one; or the plugins loaded while it runs (internal constructor without a plugin).
    readonly PluginInstance? instance;
    readonly PluginRack? rack;

    readonly PluginMixer mixer = new();
    readonly string name;
    // The plugin's editor, or one generated from its parameters (RunWindow).
    IAudioPluginEditor? editor;

    AudioEngine? engine;
    // Since the device last started or changed its format: blocks and the frames in them, and the dropouts in the first
    // second (a device can resync as it starts, before anything is heard) and after it.
    long blocks, frames, startupDropouts, dropouts;
    const double StartupSeconds = 1;
    // What went on while processing, recorded on the audio thread without allocating and logged only when processing
    // stops, so finding out about dropouts can't cause more: each dropout's position, with the garbage collections and GC
    // pause so far (process-wide, so they show whether a collection came with it), and the plugin's allocations.
    const int MaxRecordedDropouts = 64;
    readonly long[] dropoutFrames = new long[MaxRecordedDropouts];
    readonly int[] dropoutLost = new int[MaxRecordedDropouts];
    readonly int[] dropoutCollections = new int[MaxRecordedDropouts * 3];
    readonly long[] dropoutPauseTicks = new long[MaxRecordedDropouts];
    int recordedDropouts;
    readonly int[] startCollections = new int[3];
    long startPauseTicks;
    DateTime startTime;

    /// <summary>A host for a plugin built into the application (see the class summary).</summary>
    public static StandaloneHost ForPlugin<TPlugin>() where TPlugin : IAudioPlugin, new()
    {
        return new StandaloneHost(PluginLoader.Load(typeof(TPlugin)));
    }

    // The plugin must come from PluginLoader (a load context of its own).
    internal StandaloneHost(IAudioPlugin plugin)
        : this(plugin?.PluginName ?? throw new ArgumentNullException(nameof(plugin)))
    {
        instance = new PluginInstance(plugin)
        {
            AudioSettingsRequested = ShowAudioSettings,
            WindowRequested = WindowRequested,
        };

        if (!string.IsNullOrEmpty(plugin.PluginVersion))
            Title = $"{name} {plugin.PluginVersion}";

        mixer.Add(instance);
    }

    // A host for plugins loaded while it runs (PluginRack), from the installed ones and those in pluginFolders. Those in
    // pluginPaths are loaded at the start.
    internal StandaloneHost(IReadOnlyList<string> pluginFolders, IReadOnlyList<string> pluginPaths)
        : this("AudioPlugSharpStandalone", SessionStore.DefaultFolder)
    {
        rack = new PluginRack(mixer, ShowAudioSettings, pluginFolders);

        startupPlugins = pluginPaths;
    }

    // A host of one keeps its things in a folder named after its plugin; a host of several, in the user's AudioPlugSharp
    // folder, with its sessions.
    StandaloneHost(string name, string? saveFolder = null)
    {
        this.name = name;
        Title = name;

        SaveFolder = defaultSaveFolder = saveFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), name);
    }

    readonly string defaultSaveFolder;
    readonly IReadOnlyList<string> startupPlugins = [];

    // Whether MIDI inputs are offered: for a plugin that takes MIDI, and always for plugins loaded while it runs.
    bool HasMidiInput => instance?.HasMidiInput ?? true;

    /// <summary>The plugin, for a host of one.</summary>
    public IAudioPlugin? Plugin => instance?.Plugin;

    /// <summary>Where the plugin's state is kept between runs (as by AudioPlugSharp 0.7's standalone hosts), and the
    /// audio settings. A host of several plugins keeps its sessions and settings there too (by default the user's
    /// AudioPlugSharp folder).</summary>
    public string SaveFolder { get; set; }

    /// <summary>The window's title: by default the plugin's name and version. A host of several plugins puts its session's
    /// name before it. Set before <see cref="Run"/>.</summary>
    public string Title { get; set; }

    /// <summary>The audio driver to use instead of the saved one (None, ASIO, ALSA, JACK). Another driver starts from the
    /// configuration last used with it. Set before <see cref="Run"/>.</summary>
    public string? AudioDriver { get; set; }

    /// <summary>The device to use instead of the saved one. Set before <see cref="Run"/>.</summary>
    public string? AudioDevice { get; set; }

    /// <summary>The sample rate to use instead of the saved one. Set before <see cref="Run"/>.</summary>
    public int? AudioSampleRate { get; set; }

    /// <summary>The buffer size to use instead of the saved one. Set before <see cref="Run"/>.</summary>
    public int? AudioBufferSize { get; set; }

    /// <summary>When the status strip shows: <see cref="StatusStripMode.Always"/> (the default), or
    /// <see cref="StatusStripMode.WhenNeeded"/> for an app that opens the audio settings itself
    /// (<see cref="IStandaloneHost.ShowAudioSettings"/>). Set before <see cref="Run"/>.</summary>
    public StatusStripMode StatusStripMode { get; set; } = StatusStripMode.Always;

    /// <summary>The audio engine, while <see cref="Run"/> runs.</summary>
    public AudioEngine? Engine => engine;

    /// <summary>
    /// Runs the plugin until its window is closed, then saves its state. Call on the thread that should own the
    /// window (the application's main thread, marked [STAThread] on Windows).
    /// </summary>
    public void Run()
    {
        // Also for applications of their own (ForPlugin); once per process.
        Logger.LogUnhandledExceptions();

        if (instance != null)
        {
            instance.Initialize(LoadState());
        }

        settings = LoadAudioSettings();
        engine = new AudioEngine(StartupConfig(settings), AudioEngine.PlatformDrivers(name), LastConfigFor);
        engine.Log += (level, message) => Logger.Log($"Audio: {message}");
        engine.StateChanged += () => audioStateChanged = true; // shown in the status strip, on the UI thread
        var client = mainClient = new Client(this);
        try
        {
            // The device opens while the window does (an ASIO driver can take a second or more); its configuration is
            // saved once it's open (Idle).
            startup = Task.Run(async () =>
            {
                await engine.Start();
                await engine.Attach(client);
            });

            RunWindow();
        }
        finally
        {
            // The engine's work doesn't need this thread, so waiting here is safe.
            FinishStartup(wait: true);

            engine.Detach(client).GetAwaiter().GetResult();
            settings.Remember(engine.Config);
            engine.Dispose();
            if (mixer.Stop())
                ReportProcessing();
            SaveState();
            settings.SaveIn(SaveFolder);
            instance?.Dispose();
            rack?.Dispose();
            mixer.Dispose();
            if (instance?.ProcessFailure != null) Logger.Log("Processing failed: " + instance.ProcessFailure);
        }
    }

    // ---- the plugin's state (a host of one) ---------------------------------------------------------------------

    string SaveFile => Path.Combine(SaveFolder, "SaveData");

    byte[]? LoadState()
    {
        if (!File.Exists(SaveFile)) return null;

        try
        {
            return File.ReadAllBytes(SaveFile);
        }
        catch (Exception e)
        {
            Logger.Log("Could not load the saved state: " + e);

            return null;
        }
    }

    void SaveState()
    {
        if (instance == null) return;

        try
        {
            byte[] data = instance.GetState() ?? [];
            Directory.CreateDirectory(SaveFolder);
            File.WriteAllBytes(SaveFile, data);
        }
        catch (Exception e)
        {
            Logger.Log("Could not save the state: " + e);
        }
    }

    StandaloneAudioSettings settings = new();
    IAudioClient? mainClient;

    // Opening the device at startup, until it's done.
    Task? startup;

    // [UI thread] Once the device opened at startup (or failed to), saves the configuration in use. With wait, waits
    // for it first (when the window has closed).
    void FinishStartup(bool wait)
    {
        if (startup == null || (!wait && !startup.IsCompleted))
            return;

        try
        {
            startup.GetAwaiter().GetResult();

            settings.Remember(engine!.Config);
            settings.SaveIn(SaveFolder);
        }
        catch (Exception e)
        {
            Logger.Log("Audio didn't start: " + e);
        }

        startup = null;
    }

    // The saved configuration, with this run's choices on top. Another driver starts from what was last used with it.
    AudioConfig StartupConfig(StandaloneAudioSettings settings)
    {
        AudioConfig c = settings.Config;

        // Nothing chosen yet, here or globally: the platform's usual device (WASAPI's Default on Windows), with an input
        // only for a plugin that takes audio in (the multi-plugin host has none yet).
        if (!StandaloneAudioSettings.Exists(SaveFolder) && !StandaloneAudioSettings.Exists(GlobalSettingsFolder, StandaloneAudioSettings.GlobalFileName))
            c = AudioEngine.DefaultConfig(inputs: instance?.HasAudioInput ?? false);
        if (AudioDriver != null && !string.Equals(AudioDriver, c.Driver, StringComparison.OrdinalIgnoreCase))
            c = settings.For(AudioDriver) is AudioConfig last ? last with { Driver = AudioDriver } : new AudioConfig { Driver = AudioDriver };
        return WithoutUnusedMidi(c with
        {
            Device = AudioDevice ?? c.Device,
            SampleRate = AudioSampleRate ?? c.SampleRate,
            BufferSize = AudioBufferSize ?? c.BufferSize,
        });
    }

    // The configuration last used with a driver, for the engine to go back to.
    AudioConfig? LastConfigFor(string driver) => settings.For(driver) is AudioConfig c ? WithoutUnusedMidi(c) : null;

    // No MIDI inputs opened for a plugin that doesn't take MIDI (a WinMM input can be open in only one program).
    AudioConfig WithoutUnusedMidi(AudioConfig config) => HasMidiInput ? config : config with { MidiInputs = null };

    /// <summary>Dropouts while running, since the device last started or changed its format (after its first second;
    /// see <see cref="StartupDropouts"/>): the device's resyncs and callbacks that overran (ASIO), JACK's xruns, and the
    /// internal clock falling behind.</summary>
    public long Dropouts => Interlocked.Read(ref dropouts);

    /// <summary>Dropouts in the first second after the device started or changed its format: a device can resync as it
    /// starts, before anything is heard.</summary>
    public long StartupDropouts => Interlocked.Read(ref startupDropouts);

    // ---- the plugin on the device -------------------------------------------------------------------------------

    /// <summary>The host as the audio engine's client: it runs the plugin.</summary>
    class Client(StandaloneHost host) : IAudioClient
    {
        public void Prepare(AudioFormat format) => host.Prepare(format);

        public void Process(in AudioBuffers buffers) => host.ProcessBlock(buffers);
    }

    // The device opened, or its format changed (the engine calls this while nothing processes): the plugin is set up
    // for the device's rate and buffer size, and its ports for the device's channels.
    void Prepare(AudioFormat format)
    {
        if (mixer.Stop())
            ReportProcessing();

        mixer.Start(format);
        startTime = DateTime.Now;
        for (int g = 0; g < 3; g++)
            startCollections[g] = GC.CollectionCount(g);
        startPauseTicks = GC.GetTotalPauseDuration().Ticks;
        Logger.Log($"Audio: {format.SampleRate} Hz, {format.MaxFrames} frames, inputs [{string.Join(", ", format.Inputs)}], outputs [{string.Join(", ", format.Outputs)}], " +
                   $"MIDI inputs [{string.Join(", ", format.MidiInputs)}]");
    }

    // ---- audio thread -------------------------------------------------------------------------------------------

    void ProcessBlock(in AudioBuffers buffers)
    {
        if (!mixer.ProcessBlock(buffers))
            return;

        int frames = buffers.Frames;
        int lost = buffers.Xruns + (buffers.Skipped > 0 ? 1 : 0);
        if (lost > 0)
        {
            Interlocked.Add(ref this.frames < StartupSeconds * mixer.SampleRate ? ref startupDropouts : ref dropouts, lost);
            if (recordedDropouts < MaxRecordedDropouts)
            {
                int r = recordedDropouts++;
                dropoutFrames[r] = this.frames;
                dropoutLost[r] = lost;
                for (int g = 0; g < 3; g++)
                    dropoutCollections[r * 3 + g] = GC.CollectionCount(g);
                dropoutPauseTicks[r] = GC.GetTotalPauseDuration().Ticks;
            }
        }
        blocks++;
        Volatile.Write(ref this.frames, this.frames + frames);
    }

    // Processing stopped (the device closed or changed its format): how it went, in the log.
    // Times are from when processing started (logged), so they line up with the plugin's own log lines.
    void ReportProcessing()
    {
        Logger.Log($"Audio: started {startTime:HH:mm:ss.fff}: {blocks} blocks at {mixer.SampleRate} Hz ({frames / mixer.SampleRate:F1} s), " +
                   $"{Interlocked.Read(ref dropouts)} dropout(s) while running, {Interlocked.Read(ref startupDropouts)} while starting");

        var collections = Enumerable.Range(0, 3).Select(g => GC.CollectionCount(g) - startCollections[g]).ToArray();
        double pause = TimeSpan.FromTicks(GC.GetTotalPauseDuration().Ticks - startPauseTicks).TotalMilliseconds;
        Logger.Log($"Audio: GCs while processing: gen0 {collections[0]}, gen1 {collections[1]}, gen2 {collections[2]} " +
                   $"(total pause {pause:F1} ms); the plugin allocated {mixer.AllocatedBytes:N0} bytes on the audio thread");

        foreach (PluginInstance plugin in mixer.Plugins.Where(p => p.AllocatedBytes > 0))
        {
            Logger.Log($"Audio: {plugin.Plugin.PluginName} allocated {plugin.AllocatedBytes:N0} bytes in {plugin.AllocatingBlocks} " +
                       $"block(s), the first at {plugin.FirstAllocationFrame / mixer.SampleRate:F2} s");
        }

        foreach (PluginInstance plugin in mixer.Plugins.Where(p => p.DroppedMidiEvents > 0))
        {
            Logger.Log($"Audio: {plugin.Plugin.PluginName} sent {plugin.DroppedMidiEvents:N0} MIDI event(s) that were dropped " +
                       "(outside the audio thread's processing, or over the limit of a block)");
        }

        if (recordedDropouts > 0)
        {
            var lines = new List<string>();
            int[] previous = startCollections;
            long previousPause = startPauseTicks;
            for (int r = 0; r < recordedDropouts; r++)
            {
                var gens = new List<string>();
                for (int g = 0; g < 3; g++)
                {
                    int since = dropoutCollections[r * 3 + g] - previous[g];
                    if (since > 0)
                        gens.Add($"gen{g} {since}");
                }
                double sincePause = TimeSpan.FromTicks(dropoutPauseTicks[r] - previousPause).TotalMilliseconds;
                string what = dropoutFrames[r] < StartupSeconds * mixer.SampleRate ? ", starting" : "";
                string gc = gens.Count > 0 ? $"GCs since the last: {string.Join(", ", gens)}, {sincePause:F1} ms pause" : "no GC since the last";
                lines.Add($"{dropoutFrames[r] / mixer.SampleRate:F2} s ({dropoutLost[r]}{what}; {gc})");
                previous = dropoutCollections[(r * 3)..(r * 3 + 3)];
                previousPause = dropoutPauseTicks[r];
            }
            long total = Interlocked.Read(ref dropouts) + Interlocked.Read(ref startupDropouts);
            long unrecorded = total - dropoutLost.Take(recordedDropouts).Sum();
            Logger.Log($"Audio: dropouts at {string.Join("; ", lines)}{(unrecorded > 0 ? $"; and {unrecorded} more" : "")}");
        }

        blocks = frames = 0;
        Interlocked.Exchange(ref dropouts, 0);
        Interlocked.Exchange(ref startupDropouts, 0);
        recordedDropouts = 0;
        mixer.ResetAllocatedBytes();
    }

    // ---- window and editor (UI thread) --------------------------------------------------------------------------
    //
    // The window's client area is the editor with the status strip below it, the full width. The editor keeps the
    // size it asks for; the window is sized around the two. Without an editor (or editor support), the editor is one
    // generated from the plugin's parameters, in a load context of its own as a plugin's is (the strip alone for a
    // plugin without parameters). If the strip can't be created (no OpenGL), the window is the editor alone.

    NativeWindow? window, editorWindow;
    StatusStrip? strip;
    bool editorOpen;
    double scale = 1;
    // The scale the editor draws at for the window's (GetEditorScale: it can round it); its sizes use it.
    double editorScale = 1;
    int uiThreadId;
    // The window's width without an editor (the strip alone), and the generated editor's least: the strip's items fit.
    const uint NoEditorWidth = 400;

    void RunWindow()
    {
        uiThreadId = Environment.CurrentManagedThreadId;

        // Sessions and settings are in the save folder, if it's given
        if ((rack != null) && (SaveFolder != defaultSaveFolder)) rack.UseFolder(SaveFolder);

        // The plugin's editor (or one generated for it), or the list of plugins, at its size when the host last closed
        editor = rack != null ? rack.CreateEditor() : instance!.CreateEditor(NoEditorWidth);

        MainWindowPlace? place = rack?.LoadMainWindowPlace();

        if (place != null) editor!.SetEditorSize(place.Width, place.Height);

        bool showEditor = editor != null;

        uint width = showEditor ? editor!.EditorWidth : NoEditorWidth, height = showEditor ? editor!.EditorHeight : 0;
        int stripHeight = StatusStrip.Height;

        window = NativeWindow.CreateTopLevel(Title, (int)width, (int)height + stripHeight, showEditor && editor!.CanResizeEditor);

        // Where it was: first for the scale of the monitor it opens on, then again at its size (onto the screen)
        if (place != null) window.SetClientPosition(place.X, place.Y);

        scale = window.Scale;
        editorScale = showEditor ? EditorScaleFor(scale) : scale;

        window.SetClientSize(EditorPixels(width), EditorPixels(height) + Pixels(stripHeight));

        // Before the editor's window: a window gives keyboard focus to the child created last, which should be the
        // editor's.
        try
        {
            strip = new StatusStrip(window, EditorPixels(height), window.ClientWidth, Pixels(stripHeight), scale,
                s => new AudioSettingsPanel(engine!, mainClient!, new AudioSettingsPanelOptions
                {
                    ShowMidiInputs = HasMidiInput,
                    Applied = AudioConfigApplied,
                    Close = () => s.SetOpen(false),
                    LoadGlobal = LoadGlobalAudioConfig,
                    SaveGlobal = SaveGlobalAudioConfig,
                    Log = message => Logger.Log(message),
                }));

            strip.Clicked += () =>
            {
                if (editorOpen && !stripDetached) editorWindow!.Focus(); // keys stay the editor's
            };

            strip.OpenChanged += PanelOpenChanged;
            strip.TotalHeightChanged += StripHeightChanged;
        }
        catch (Exception e)
        {
            Logger.Log("No status strip: " + e.Message);

            if (!showEditor) height = 100;

            window.SetClientSize(EditorPixels(width), EditorPixels(height));
        }

        if (showEditor)
        {
            editorWindow = window.CreateChild(0, 0, window.ClientWidth, EditorPixels(height));
            editor!.OpenEditor(editorWindow.Handle, (EditorWindowType)editorWindow.WindowType, editorScale);
            editorOpen = true;

            editorWindow.KeepControl(); // a MonoGame editor (an older AudioPlugSharpUILayout) wraps the window with SDL

            editorWindow.InputTarget = this;
            editorWindow.Resized += EditorWindowResized;
        }

        // Hidden from the start (WhenNeeded), before the window shows
        UpdateStripShown();

        window.Resized += ArrangeChildren;
        window.ScaleChanged += ScaleChanged;
        window.CloseHandler = () =>
        {
            // Unsaved changes: the list asks first, and quits after Save or Don't save (the loop's end closes everything)
            if (rack?.HasUnsavedChanges() == true)
            {
                rack.AskThen("closing", WindowLoop.Quit);

                return false;
            }

            SaveMainWindowPlace();

            rack?.CloseWindows();
            CloseEditor(); // while their windows still exist
            CloseStrip();

            return true;
        };
        window.Closed += WindowLoop.Quit;

        if (place != null) window.SetClientPosition(place.X, place.Y);

        if (place?.Maximized == true) window.SetState(WindowState.Maximized);

        if (editor != null) normalListSize = (editor.EditorWidth, editor.EditorHeight);

        using (WindowLoop.StartTimer(TimeSpan.FromSeconds(1 / 60.0), Idle))
        {
            window.Show();
            editorWindow?.Focus();

            OpenStartupPlugins();

            try
            {
                WindowLoop.Run();
            }
            finally
            {
                // Quit after the question about unsaved changes: the window is still there
                SaveMainWindowPlace();

                rack?.CloseWindows();
                CloseEditor();
                CloseStrip();
                window.Dispose();
            }
        }
    }

    // The host of several plugins opens its window where it was, with the plugin list at its size. Not once the window
    // is gone (closed by its close button: saved then).
    void SaveMainWindowPlace()
    {
        if ((rack == null) || (window == null) || (window.Handle == 0) || (editor == null)) return;

        var (x, y) = window.ClientPosition;

        WindowState state = window.State;

        // Maximized or minimized: the size it's restored to
        var (width, height) = (state == WindowState.Normal) ? (editor.EditorWidth, editor.EditorHeight) : normalListSize;

        rack.SaveMainWindowPlace(new MainWindowPlace(x, y, width, height, state == WindowState.Maximized));
    }

    // The plugin list's size while the window was last neither maximized nor minimized
    (uint Width, uint Height) normalListSize;

    // Plugins loaded while it runs: those given, or else the last session. Sessions are in the save folder, if it's given.
    // They load at an idle, once the loop runs and the device's startup is done: their editors' windows (and GL contexts)
    // aren't made before the host's window has been through the loop, nor while the device's startup starts the plugins
    // on its own thread (on Linux, restoring a session at startup froze the whole system).
    void OpenStartupPlugins()
    {
        if (rack == null) return;

        rack.SessionChanged = () => window!.SetTitle(rack.SessionName != null ? $"{rack.SessionName} - {Title}" : Title);

        startupPluginsPending = true;
    }

    bool startupPluginsPending;

    void LoadStartupPlugins()
    {
        startupPluginsPending = false;

        foreach (string path in startupPlugins)
            rack!.Load(path);

        if (startupPlugins.Count == 0) rack!.OpenLastSession();
    }

    int Pixels(uint units) => Math.Max(1, (int)Math.Round(units * scale));

    int Pixels(int units) => Pixels((uint)units);

    // The editor's sizes (and the window's without an editor, where editorScale is the window's).
    int EditorPixels(uint units) => Math.Max(1, (int)Math.Round(units * editorScale));

    uint EditorUnits(int pixels) => (uint)Math.Max(1, Math.Round(pixels / editorScale));

    double EditorScaleFor(double windowScale)
    {
        double effective = editor!.GetEditorScale(windowScale);

        return (effective > 0) && !double.IsInfinity(effective) ? effective : windowScale;
    }

    // The strip's height in the main window: none while it's out of it, or hidden.
    int StripPixels => (strip != null) && !stripDetached && strip.IsShown ? Pixels(strip.TotalHeight) : 0;

    // The configured audio device isn't the one running (AudioStatus.HasDeviceWarning).
    bool deviceWarning;

    // Whether the strip shows in the main window: always, or for an app that hides it (WhenNeeded), while it has a
    // device warning, while the settings are open in it (they couldn't detach), and without an editor (the strip is the
    // window).
    bool StripNeeded => (StatusStripMode == StatusStripMode.Always) || (editorWindow == null) || deviceWarning ||
        (PanelOpen && !stripDetached);

    // Shows or hides the strip as it's needed, and sizes the window to match.
    void UpdateStripShown()
    {
        if ((strip == null) || (strip.IsShown == StripNeeded)) return;

        strip.SetShown(StripNeeded);

        if (!stripDetached) SizeWindowToContent();
    }

    // The strip is out of the main window (in a window of its own), or about to be.
    bool stripDetached;

    // The strip below the editor in the main window, unless it's out of it.
    void PlaceStrip(int y, int width)
    {
        if (!stripDetached) strip?.SetBounds(y, width, StripPixels);
    }

    // [UI thread] The settings panel moved the engine to a configuration: it's the one to start with next time.
    void AudioConfigApplied(AudioConfig config)
    {
        settings.Remember(config);
        settings.SaveIn(SaveFolder);
    }

    // The global audio settings are in the user's AudioPlugSharp folder, shared by every standalone host; with a save folder
    // given (--save-folder, tests), in there instead.
    string GlobalSettingsFolder => SaveFolder == defaultSaveFolder ? SessionStore.DefaultFolder : SaveFolder;

    // The host's own audio settings; without any yet, the global ones (not their settings window's place, which is the
    // host's).
    StandaloneAudioSettings LoadAudioSettings()
    {
        if (StandaloneAudioSettings.Exists(SaveFolder) || !StandaloneAudioSettings.Exists(GlobalSettingsFolder, StandaloneAudioSettings.GlobalFileName))
            return StandaloneAudioSettings.LoadFrom(SaveFolder);

        Logger.Log("Audio: no settings of its own yet, so starting from the global ones");

        StandaloneAudioSettings global = StandaloneAudioSettings.LoadFrom(GlobalSettingsFolder, StandaloneAudioSettings.GlobalFileName);

        global.SettingsWindow = null;

        return global;
    }

    AudioConfig? LoadGlobalAudioConfig()
    {
        if (!StandaloneAudioSettings.Exists(GlobalSettingsFolder, StandaloneAudioSettings.GlobalFileName)) return null;

        return StandaloneAudioSettings.LoadFrom(GlobalSettingsFolder, StandaloneAudioSettings.GlobalFileName).Config;
    }

    // A host without MIDI saves no MIDI inputs: the global ones stay as they were.
    bool SaveGlobalAudioConfig(AudioConfig config)
    {
        StandaloneAudioSettings global = StandaloneAudioSettings.LoadFrom(GlobalSettingsFolder, StandaloneAudioSettings.GlobalFileName);

        if (!HasMidiInput) config = config with { MidiInputs = global.For(config.Driver)?.MidiInputs };

        global.Remember(config);
        global.SettingsWindow = null;

        return global.SaveIn(GlobalSettingsFolder, StandaloneAudioSettings.GlobalFileName);
    }

    bool PanelOpen => strip?.IsOpen == true;

    // The user can resize the window for an editor that can take another size, and while the settings panel is open in
    // it, whatever the editor (a fixed one keeps its size: ArrangeChildren).
    bool WindowResizable => (PanelOpen && !stripDetached) || (editorOpen && editor!.CanResizeEditor);

    // The window's client area for the editor at its size (or the strip alone), and the strip. The settings panel needs
    // a minimum width: the window widens to it while the panel is open, and the editor keeps its size (the reverse of
    // ArrangeChildren).
    // Not while the editor is fullscreen (out of the window, at the monitor's size): the window keeps its size for when
    // the editor comes back.
    void SizeWindowToContent()
    {
        if (EditorFullscreen) return;

        int width = editorOpen ? EditorPixels(editor!.EditorWidth) : Pixels(NoEditorWidth);

        if (PanelOpen && !stripDetached)
        {
            int panelWidth = Pixels(AudioSettingsPanel.MinWidth);

            if (!editorOpen) width = Math.Max(width, panelWidth);
            else if (width >= editorWidthAtOpen) width = Math.Max(panelWidth, editorWidthAtOpen) + width - editorWidthAtOpen;
        }

        int height = editorOpen ? EditorPixels(editor!.EditorHeight) : 0;

        window!.SetClientSize(width, height + StripPixels);
    }

    // The open settings panel, in the main window, needs another height than it did: the window's height follows, and
    // its width stays. A window the user made higher keeps its height, if that's enough (but an editor that can be
    // resized took the room, and keeps it).
    void StripHeightChanged(int oldStripHeight)
    {
        if (EditorFullscreen) return;

        int editorHeight = editorOpen ? EditorPixels(editor!.EditorHeight) : 0;
        int height = window!.ClientHeight;
        int needed = editorHeight + StripPixels;

        bool editorTakesRoom = editorOpen && editor!.CanResizeEditor;

        if (!editorTakesRoom && (height > editorHeight + Pixels(oldStripHeight)))
            needed = Math.Max(needed, height);

        // The same size: the strip's room in it changes
        if (needed == height)
            ArrangeChildren(window.ClientWidth, height);
        else
            window.SetClientSize(window.ClientWidth, needed);
    }

    // The editor's size (pixels) when the settings panel opened.
    int editorWidthAtOpen;
    int editorHeightAtOpen;

    // The editor's window is out of the main window, covering its monitor.
    bool EditorFullscreen => editorOpen && editorWindow!.IsFullscreen;

    // The panel opened or closed. With an editor, the strip and panel move out into a window of their own below the
    // editor, and the main window keeps only the editor; they come back when the panel closes. Where windows can't
    // detach (and without an editor), the window grows downward for the panel (and widens to its minimum), and back,
    // and the user can resize it while the panel is open.
    void PanelOpenChanged()
    {
        if (PanelOpen && editorWindow != null)
        {
            editorWidthAtOpen = editorWindow.ClientWidth;
            editorHeightAtOpen = editorWindow.ClientHeight;

            // The panel's own width, whatever the main window's (the user can make it bigger)
            int width = Pixels(AudioSettingsPanel.MinWidth);

            // The main window down to the editor first: the strip's window is placed from it.
            stripDetached = true;

            SizeWindowToContent();

            int height = Pixels(strip!.TotalHeight);
            int x, y;

            if (settings.SettingsWindow is WindowOffset moved)
            {
                // Where the user last moved it
                x = (int)Math.Round(moved.X * scale);
                y = (int)Math.Round(moved.Y * scale);
            }
            else
            {
                // Centered on the window. Both frames are alike (this window's insets are the settings window's too),
                // so centering the client areas centers the frames. The window is the editor's size now (on X11 it may
                // not have taken it yet).
                x = (editorWindow.ClientWidth - width) / 2;
                y = (editorWindow.ClientHeight - height) / 2;
            }

            stripDetached = strip.Detach($"{name}: Audio", x, y, width, height);
        }
        else if (!PanelOpen && stripDetached)
        {
            RememberSettingsWindow();

            stripDetached = false;

            // Before it's back: attaching hides it if it isn't needed (WhenNeeded)
            strip!.SetShown(StripNeeded);

            strip.Attach(editorWindow!.ClientHeight, window!.ClientWidth, Pixels(strip.TotalHeight));
        }

        // Shown for the panel where it couldn't detach
        strip?.SetShown(StripNeeded);

        window!.SetResizable(WindowResizable);

        SizeWindowToContent();
    }

    // The window's client area changed (the user resized it, or SizeWindowToContent): the editor takes all but the
    // strip at the bottom. While the editor is fullscreen its size is stored for when it comes back.
    //
    // While the settings panel is open, the window can be wider than the editor (the panel's minimum width): then the
    // editor keeps the width it had, the window's width beyond that and the panel's minimum goes to the editor, and a
    // window narrower than the editor narrows it. A window too short for the editor and the panel (Windows keeps a
    // window about as tall as the screen at most) cuts off the panel's bottom, not the editor.
    //
    // An editor that can't be resized keeps its size whatever the window's (resizable while the panel is open), with the
    // strip below it. Without an editor, the strip takes the window.
    void ArrangeChildren(int width, int height)
    {
        if (!editorOpen)
        {
            PlaceStrip(0, width);

            return;
        }

        if (!editor!.CanResizeEditor)
        {
            int fixedHeight = EditorPixels(editor.EditorHeight);

            editorWindow!.SetClientSize(EditorPixels(editor.EditorWidth), fixedHeight);
            PlaceStrip(fixedHeight, width);

            return;
        }

        int editorHeight = Math.Max(1, height - StripPixels);
        int editorWidth = width;

        if (PanelOpen && !stripDetached)
        {
            int extra = width - Math.Max(Pixels(AudioSettingsPanel.MinWidth), editorWidthAtOpen);

            editorWidth = extra >= 0 ? editorWidthAtOpen + extra : Math.Min(width, editorWidthAtOpen);

            editorHeight = Math.Max(editorHeight, Math.Min(editorHeightAtOpen, height));
        }

        editorWindow?.SetClientSize(editorWidth, editorHeight);
        PlaceStrip(editorWindow != null ? editorHeight : 0, width);
    }

    void Idle(double secondsElapsed)
    {
        FinishStartup(wait: false);

        // Once the device's startup is done (FinishStartup clears it): the plugins start on this thread, as when loaded by hand
        if (startupPluginsPending && (startup == null)) LoadStartupPlugins();

        instance?.ApplyControllerValues();

        if (editorOpen)
        {
            ApplyWindowRequests();
            editor!.EditorIdle(secondsElapsed);
        }

        rack?.Idle(secondsElapsed);

        if (audioSettingsRequested)
        {
            audioSettingsRequested = false;

            if (strip != null)
            {
                // No settings window over the fullscreen editor: it leaves fullscreen first
                if (EditorFullscreen) instance?.SetEditorFullscreen(false);

                rack?.LeaveFullscreen();

                strip.SetOpen(true);
            }
            else
            {
                Logger.Log("No audio settings: the status strip couldn't be created");
            }
        }

        UpdateStatus(secondsElapsed);
    }

    // ---- audio settings (any thread) ----------------------------------------------------------------------------

    volatile bool audioSettingsRequested;

    /// <summary>Opens the audio settings, as the strip's Audio button does (see
    /// <see cref="IStandaloneHost.ShowAudioSettings"/>). Can be called from any thread; they open at the next idle.</summary>
    public void ShowAudioSettings()
    {
        audioSettingsRequested = true;
    }

    bool IInputTarget.HandleInput(in WindowInputEvent e)
    {
        if (!editorOpen) return false;
        var inputEvent = new EditorInputEvent
        {
            Type = (EditorInputEventType)e.Type,
            Modifiers = (EditorModifiers)e.Modifiers,
            X = e.X,
            Y = e.Y,
            Button = (EditorMouseButton)e.Button,
            WheelDelta = e.WheelDelta,
            Key = e.Key,
            Character = e.Character,
        };
        return editor!.EditorInput(in inputEvent);
    }

    // The editor's window changed size: the user resized the main window, or the editor went fullscreen or back.
    void EditorWindowResized(int width, int height)
    {
        if (!editorOpen || !editor!.CanResizeEditor) return;
        uint units = EditorUnits(width), unitsHigh = EditorUnits(height);
        if (units == editor.EditorWidth && unitsHigh == editor.EditorHeight) return;
        bool took = editor.SetEditorSize(units, unitsHigh);

        instance?.EditorSizeChanged(editor);

        if (window!.State == WindowState.Normal) normalListSize = (editor.EditorWidth, editor.EditorHeight);

        if (!took && !editorWindow!.IsFullscreen)
            SizeWindowToContent(); // the size it took instead
    }

    // The main window moved to a monitor with another scale: the editor and strip redraw at it, at the same logical
    // size.
    void ScaleChanged(double newScale)
    {
        if (newScale == scale) return;

        scale = newScale;

        if (editorOpen)
        {
            editorScale = EditorScaleFor(scale);

            editor!.SetEditorScale(editorScale);
        }
        else
        {
            editorScale = scale;
        }

        strip?.SetScale(scale);

        SizeWindowToContent();
    }

    void CloseEditor()
    {
        if (!editorOpen) return;
        editorWindow!.SetFullscreen(false);
        editorWindow.SetCursorVisible(true);
        editorOpen = false;
        editor!.CloseEditor();
        instance?.ClearWindowRequests();
    }

    // Where the user moved the settings window, if they did: it opens there next time (saved with the audio settings).
    void RememberSettingsWindow()
    {
        if ((strip == null) || !stripDetached || !strip.TryGetDetachedPosition(out int x, out int y))
            return;

        settings.SettingsWindow = new WindowOffset((int)Math.Round(x / scale), (int)Math.Round(y / scale));
    }

    void CloseStrip()
    {
        RememberSettingsWindow();

        strip?.Dispose();
        strip = null;
        stripDetached = false;
    }

    // ---- status strip (UI thread) -------------------------------------------------------------------------------

    volatile bool audioStateChanged = true;
    AudioState? audioState;
    double sinceStatus;
    long statusBusyTicks, statusFrames;
    double loadPercent = double.NaN;
    const double StatusInterval = 0.5;

    // The engine's state when it changes; the load and dropouts twice a second.
    void UpdateStatus(double secondsElapsed)
    {
        if (strip == null || engine == null) return;

        bool changed = false;

        if (audioStateChanged || audioState == null)
        {
            audioStateChanged = false;
            audioState = engine.State;
            changed = true;

            // An open settings panel follows MIDI inputs coming and going
            strip.Panel?.AudioStateChanged(audioState);

            // A device warning shows the strip even when it's hidden (WhenNeeded)
            deviceWarning = AudioStatus.HasDeviceWarning(audioState);

            UpdateStripShown();
        }

        sinceStatus += secondsElapsed;

        if (sinceStatus >= StatusInterval)
        {
            sinceStatus = 0;

            long busy = mixer.BusyTicks, processed = Volatile.Read(ref frames);
            long busyDelta = busy - statusBusyTicks, framesDelta = processed - statusFrames;
            statusBusyTicks = busy;
            statusFrames = processed;

            // The time processing took, as a share of the time the audio covered. Frames start again from 0 when the
            // device restarts: that interval is skipped.
            if (framesDelta > 0 && mixer.SampleRate > 0)
                loadPercent = busyDelta / (double)Stopwatch.Frequency / (framesDelta / mixer.SampleRate) * 100;

            changed = true;
        }

        if (changed)
            strip.Show(StatusStrip.Describe(audioState, mixer.IsProcessing ? loadPercent : double.NaN, Interlocked.Read(ref dropouts)));

        strip.Tick(secondsElapsed);
    }

    // ---- the editor's window requests (any thread) --------------------------------------------------------------

    void WindowRequested()
    {
        if (Environment.CurrentManagedThreadId == uiThreadId) ApplyWindowRequests();
    }

    // [UI thread] The latest cursor and fullscreen requests (an editor rendering on its own thread asks from there).
    void ApplyWindowRequests()
    {
        if (!editorOpen || (instance == null)) return;

        if (instance.TakeCursorRequest() is bool cursorVisible) editorWindow!.SetCursorVisible(cursorVisible);

        // No settings window over the fullscreen editor (nor one left behind it, nor about to open): it closes first (at
        // the strip's next tick), and the request waits for that.
        if ((instance.FullscreenRequest is bool wanted) && (wanted != editorWindow!.IsFullscreen) && (stripDetached || (strip?.IsOpening == true)))
        {
            strip!.SetOpen(false);

            return;
        }

        if ((instance.TakeFullscreenRequest() is bool fullscreen) && (!fullscreen || editor!.CanResizeEditor))
        {
            bool wasFullscreen = editorWindow!.IsFullscreen;

            instance.IsEditorFullscreen = editorWindow.SetFullscreen(fullscreen);

            // Back in the window, which kept its size: the editor and strip laid out in it again (the strip may have
            // come or gone, or been put back, meanwhile)
            if (wasFullscreen && !instance.IsEditorFullscreen) ArrangeChildren(window!.ClientWidth, window.ClientHeight);
        }
    }
}
