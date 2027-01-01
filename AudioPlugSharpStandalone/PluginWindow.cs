using AudioPlugSharp;
using UILayout.Windowing;

namespace AudioPlugSharpStandalone;

/// <summary>
/// A plugin's editor in a window of its own, when the host runs several. Not owned by the main window: an owned window
/// stays above its owner, so a maximized or fullscreen editor would hide the plugin list for good. Closing it (or <see cref="Close"/>) closes only the editor, as in a DAW: the plugin runs on, and
/// <see cref="Open"/> shows its editor again, where it was. Used on the UI thread.
/// </summary>
internal class PluginWindow : IInputTarget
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

    // Where the window was when it closed, or is to open (from a session), and whether it was maximized then
    WindowPosition? position;
    bool maximized;

    // The editor's size while the window was last neither maximized nor minimized
    EditorSize? normalSize;

    // Focus order across the plugins' windows
    static long focusCount;

    /// <summary>When the window last had the focus, as a count across the plugins' windows (0: never): the one last
    /// focused is on top of the others.</summary>
    public long LastFocused { get; private set; }

    public PluginWindow(PluginInstance instance)
    {
        this.instance = instance;

        instance.WindowRequested = () =>
        {
            if (Environment.CurrentManagedThreadId == uiThreadId) ApplyRequests();
        };
    }

    public bool IsOpen => window != null;

    /// <summary>Where the window is, or was when it closed, or is to open (null: where the system puts it).</summary>
    public WindowPosition? Position
    {
        get => (window != null) ? CurrentPosition() : position;

        set
        {
            position = value;

            if ((window != null) && (value != null))
                window.SetClientPosition(value.X, value.Y);
        }
    }

    /// <summary>Whether the window is maximized, or was when it closed. Set, it opens maximized (at the next
    /// <see cref="Open"/>).</summary>
    public bool Maximized
    {
        get => (window != null) ? (window.State == WindowState.Maximized) : maximized;
        set => maximized = value;
    }

    /// <summary>While the window is maximized (or was when it closed), the editor's size it's restored to; otherwise
    /// null. Set with <see cref="Maximized"/>.</summary>
    public EditorSize? RestoredSize
    {
        get => Maximized ? normalSize : null;
        set => normalSize = value;
    }

    WindowPosition CurrentPosition()
    {
        var (x, y) = window!.ClientPosition;

        return new WindowPosition(x, y);
    }

    /// <summary>Opens the editor's window, or brings it up if it's open. Does nothing for a plugin without an editor.</summary>
    public void Open()
    {
        if (window != null)
        {
            editorWindow!.Activate(); // restored if it's minimized

            return;
        }

        editor ??= instance.CreateEditor(GeneratedEditorMinWidth);

        if (editor == null) return;

        // Maximized: the plugin's state has the maximized size, and the window opens at the one it's restored to
        if (maximized && (normalSize != null))
            editor.SetEditorSize(normalSize.Width, normalSize.Height);

        window = NativeWindow.CreateTopLevel(instance.Plugin.PluginName, (int)editor.EditorWidth, (int)editor.EditorHeight,
            editor.CanResizeEditor);

        try
        {
            // Placed first, for the scale of the monitor it opens on
            PlaceWindow();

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

        editorWindow.KeepControl(); // a MonoGame editor (an older AudioPlugSharpUILayout) wraps the window with SDL

        editorWindow.InputTarget = this;
        editorWindow.Resized += EditorWindowResized;

        window.Resized += WindowResized;
        window.ScaleChanged += ScaleChanged;

        window.CloseHandler = () =>
        {
            CloseEditor(); // while its window still exists

            return true;
        };

        window.Closed += () => window = editorWindow = null;

        // Again at its size: onto the screen
        PlaceWindow();

        normalSize = new EditorSize(editor.EditorWidth, editor.EditorHeight);

        if (maximized)
            window.SetState(WindowState.Maximized);

        window.Show();
        editorWindow.Focus();

        LastFocused = ++focusCount; // on top, even if the focus is elsewhere (another application's)
    }

    void PlaceWindow()
    {
        if (position != null)
            window!.SetClientPosition(position.X, position.Y);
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

        // To open there again, and so
        position = CurrentPosition();
        maximized = window!.State == WindowState.Maximized;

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

    bool IInputTarget.HandleInput(in WindowInputEvent e)
    {
        if (editorWindow == null) return false;

        if (e.Type == WindowInputEventType.FocusGained)
            LastFocused = ++focusCount;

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

        if (window?.State == WindowState.Normal)
            normalSize = new EditorSize(editor.EditorWidth, editor.EditorHeight);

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
