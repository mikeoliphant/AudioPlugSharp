using AudioPlugSharp;
using UILayout.Windowing;

namespace AudioPlugSharpStandalone;

/// <summary>
/// A plugin's editor in a window of its own, when the host runs several. Closing it (or <see cref="Close"/>) closes only
/// the editor, as in a DAW: the plugin runs on, and <see cref="Open"/> shows its editor again. Used on the UI thread.
/// </summary>
internal class PluginWindow
{
    const int KeyF11 = 0x7A;
    const uint GeneratedEditorMinWidth = 400;

    readonly PluginInstance instance;
    readonly int uiThreadId = Environment.CurrentManagedThreadId;

    IAudioPluginEditor? editor;
    NativeWindow? window;
    NativeWindow? editorWindow;
    double editorScale = 1;
    bool fullscreenKeyDown;

    public PluginWindow(PluginInstance instance)
    {
        this.instance = instance;

        instance.WindowRequested = () =>
        {
            if (Environment.CurrentManagedThreadId == uiThreadId) ApplyRequests();
        };
    }

    public bool IsOpen => window != null;

    /// <summary>Opens the editor's window, or brings it up if it's open. Does nothing for a plugin without an editor.</summary>
    public void Open()
    {
        if (window != null)
        {
            window.Show();
            editorWindow!.Focus();

            return;
        }

        editor ??= instance.CreateEditor(GeneratedEditorMinWidth);

        if (editor == null) return;

        window = NativeWindow.CreateTopLevel(instance.Plugin.PluginName, (int)editor.EditorWidth, (int)editor.EditorHeight, editor.CanResizeEditor);

        try
        {
            editorScale = EditorScaleFor(window.Scale);

            SizeWindow();

            editorWindow = window.CreateChild(0, 0, window.ClientWidth, window.ClientHeight);
            editor.OpenEditor(editorWindow.Handle, (EditorWindowType)editorWindow.WindowType, editorScale);
        }
        catch
        {
            window.Dispose();
            window = editorWindow = null;

            throw;
        }

        editorWindow.KeepControl(); // after the editor wrapped the window (SDL)

        editorWindow.Input += EditorInput;
        editorWindow.Resized += EditorWindowResized;

        window.Resized += WindowResized;
        window.ScaleChanged += ScaleChanged;

        window.CloseRequested += () =>
        {
            CloseEditor(); // while its window still exists

            return true;
        };

        window.Closed += () => window = editorWindow = null;

        window.Show();
        editorWindow.Focus();
    }

    public void Close()
    {
        if (window == null) return;

        CloseEditor();

        NativeWindow closing = window;

        window = editorWindow = null;

        closing.Dispose();
    }

    public void Idle(double secondsElapsed)
    {
        if (editorWindow == null) return;

        ApplyRequests();

        // The window leaves fullscreen on its own when it's closed while fullscreen
        instance.IsEditorFullscreen = editorWindow.IsFullscreen;

        editor!.EditorIdle(secondsElapsed);
    }

    /// <summary>Makes the editor fullscreen, or puts it back (if it can be resized).</summary>
    public void ToggleFullscreen()
    {
        Open();

        instance.SetEditorFullscreen(!instance.IsEditorFullscreen);
    }

    public void LeaveFullscreen()
    {
        if (editorWindow?.IsFullscreen == true) instance.SetEditorFullscreen(false);
    }

    void CloseEditor()
    {
        if (editorWindow == null) return;

        editorWindow.SetFullscreen(false);
        editorWindow.SetCursorVisible(true);
        editor!.CloseEditor();

        instance.ClearWindowRequests();
        fullscreenKeyDown = false;
    }

    // The latest cursor and fullscreen requests (an editor rendering on its own thread asks from there).
    void ApplyRequests()
    {
        if (editorWindow == null) return;

        if (instance.TakeCursorRequest() is bool cursorVisible) editorWindow.SetCursorVisible(cursorVisible);

        if ((instance.TakeFullscreenRequest() is bool fullscreen) && (!fullscreen || editor!.CanResizeEditor))
            instance.IsEditorFullscreen = editorWindow.SetFullscreen(fullscreen);
    }

    bool EditorInput(in WindowInputEvent e)
    {
        if (editorWindow == null) return false;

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

        if (editor!.EditorInput(in inputEvent)) return true;

        // F11, for an editor that doesn't use it
        if (e.Key != KeyF11) return false;

        if (e.Type == WindowInputEventType.KeyUp) fullscreenKeyDown = false;

        if ((e.Type != WindowInputEventType.KeyDown) || fullscreenKeyDown) return false;

        fullscreenKeyDown = true;

        ToggleFullscreen();

        return true;
    }

    int Pixels(uint units) => Math.Max(1, (int)Math.Round(units * editorScale));

    uint Units(int pixels) => (uint)Math.Max(1, Math.Round(pixels / editorScale));

    double EditorScaleFor(double windowScale)
    {
        double effective = editor!.GetEditorScale(windowScale);

        return (effective > 0) && !double.IsInfinity(effective) ? effective : windowScale;
    }

    void SizeWindow()
    {
        window!.SetClientSize(Pixels(editor!.EditorWidth), Pixels(editor.EditorHeight));
    }

    // While the editor is fullscreen its size is stored for when it comes back.
    void WindowResized(int width, int height)
    {
        editorWindow?.SetClientSize(width, height);
    }

    // The editor's window changed size: the user resized the window, or the editor went fullscreen or back.
    void EditorWindowResized(int width, int height)
    {
        if ((editorWindow == null) || !editor!.CanResizeEditor) return;

        uint units = Units(width), unitsHigh = Units(height);

        if (units == editor.EditorWidth && unitsHigh == editor.EditorHeight) return;

        bool took = editor.SetEditorSize(units, unitsHigh);

        instance.EditorSizeChanged(editor);

        if (!took && !editorWindow.IsFullscreen)
            SizeWindow(); // the size it took instead
    }

    // The window moved to a monitor with another scale: the same logical size.
    void ScaleChanged(double newScale)
    {
        if (editorWindow == null) return;

        editorScale = EditorScaleFor(newScale);

        editor!.SetEditorScale(editorScale);

        if (!editorWindow.IsFullscreen) SizeWindow();
    }
}
