using System.Reflection;
using AudioPlugSharp;

namespace AudioPlugSharpStandalone;

/// <summary>
/// The plugins of a host that runs several: loads and removes them while the audio runs, and has a window for each one's
/// editor. Used on the UI thread. What the plugin list (<see cref="RackEditor"/>) asks for is done at the next
/// <see cref="Idle"/>: opening an editor isn't possible while the list's own editor handles input.
/// </summary>
internal class PluginRack
{
    record Slot(PluginInstance Instance, PluginWindow Window);

    readonly PluginMixer mixer;
    readonly Action showAudioSettings;
    readonly IReadOnlyList<string> pluginFolders;
    readonly List<Slot> slots = new();
    readonly Queue<Action> requests = new();

    List<AvailablePlugin> available = new();
    string message = "";
    int version;

    public PluginRack(PluginMixer mixer, Action showAudioSettings, IReadOnlyList<string> pluginFolders)
    {
        this.mixer = mixer;
        this.showAudioSettings = showAudioSettings;
        this.pluginFolders = pluginFolders;
    }

    /// <summary>The list of plugins, as an editor for the main window.</summary>
    public IAudioPluginEditor CreateEditor()
    {
        return PluginLoader.LoadRackEditor(
            () => version,
            () => message,
            () => slots.Select(s => s.Instance.Plugin.PluginName).ToArray(),
            FindAvailable,
            i => requests.Enqueue(() => Load(available[i].Path)),
            i => RequestFor(i, s => s.Window.Open()),
            i => RequestFor(i, s => s.Window.ToggleFullscreen()),
            i => RequestFor(i, Remove));
    }

    void RequestFor(int index, Action<Slot> action)
    {
        Slot slot = slots[index];

        requests.Enqueue(() =>
        {
            if (slots.Contains(slot)) action(slot);
        });
    }

    string[] FindAvailable()
    {
        available = PluginScanner.Scan(pluginFolders);

        return available.Select(p => p.Name).ToArray();
    }

    /// <summary>Loads the plugin, adds it to the running audio, and opens its editor. A failure shows in the list.</summary>
    public void Load(string path)
    {
        PluginInstance? instance = null;

        message = "";
        version++;

        try
        {
            instance = new PluginInstance(PluginLoader.Load(path)) { AudioSettingsRequested = showAudioSettings };

            instance.Initialize();

            var slot = new Slot(instance, new PluginWindow(instance));

            mixer.Add(instance);
            slots.Add(slot);

            slot.Window.Open();
        }
        catch (Exception e)
        {
            Logger.Log($"Could not load {path}: {e}");

            // Not in the list: it isn't running. In the list, it runs without its editor.
            bool running = slots.Any(s => s.Instance == instance);

            if (!running) instance?.Dispose();

            // The API it was built against isn't this one's
            Exception cause = e is TargetInvocationException { InnerException: Exception inner } ? inner : e;

            string reason = cause is MissingMethodException or MissingFieldException or TypeLoadException
                ? "made for another version of AudioPlugSharp" : cause.Message;

            message = $"{Path.GetFileNameWithoutExtension(path)}: {(running ? "no editor" : "not loaded")} ({reason})";
        }
    }

    void Remove(Slot slot)
    {
        slots.Remove(slot);
        version++;

        slot.Window.Close();

        mixer.Remove(slot.Instance);

        LogFailure(slot.Instance);

        slot.Instance.Dispose();
    }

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

                message = e.Message;
                version++;
            }
        }

        foreach (Slot slot in slots)
            slot.Window.Idle(secondsElapsed);
    }

    /// <summary>The plugins' editors leave fullscreen.</summary>
    public void LeaveFullscreen()
    {
        foreach (Slot slot in slots)
            slot.Window.LeaveFullscreen();
    }

    public void CloseWindows()
    {
        foreach (Slot slot in slots)
            slot.Window.Close();
    }

    /// <summary>Once the audio stopped.</summary>
    public void Dispose()
    {
        foreach (Slot slot in slots)
        {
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
