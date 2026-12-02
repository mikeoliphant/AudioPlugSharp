using AudioIOSharp;
using AudioPlugSharp;
using AudioPlugSharpUILayout;
using UILayout.Windowing;
using Microsoft.Xna.Framework;
using UILayout;

namespace AudioPlugSharpStandalone;

/// <summary>One thing the status strip shows. A warning is drawn in amber. With a short text, it's cut toward that before
/// other items lose any room.</summary>
public readonly record struct StatusItem(string Text, bool Warning = false, string? ShortText = null, string? ToolTip = null);

/// <summary>
/// The strip along the bottom of the standalone's window: the audio device and how it's running, and an Audio button at
/// the right that opens the audio settings below the strip (the window grows downward). A child window below the
/// editor's, with a UILayout layout of the host's own: the plugin's UILayout, if it has one, is another copy (the
/// plugin's load context), so neither changes the other's fonts, colors or settings. Items are shown in priority
/// order, as many as fit beside the button, the first that doesn't fit cut short (see <see cref="StatusRow"/>). Runs
/// on the UI thread.
/// </summary>
public class StatusStrip : IDisposable
{
    /// <summary>The strip's height in logical units (the default font is 26 high).</summary>
    public const int Height = 36;

    static readonly UIColor Background = new(36, 38, 44), TextColor = new(196, 200, 208), WarningColor = new(255, 180, 60);
    const float Spacing = 18, Margin = 8;

    // The device's name is cut toward this many characters when the strip's items don't all fit.
    const int MaxDeviceLength = 10;

    // The Audio button's room above and below it in the strip.
    const int ButtonInset = 3;
    const int DividerHeight = 1;

    readonly NativeWindow window;
    readonly MonoGameHost host;
    readonly MonoGameLayout layout;
    readonly StatusRow row;
    readonly AudioSettingsPanel? panel;
    readonly TextButton? audioButton;
    readonly UIElement? divider;
    IReadOnlyList<StatusItem> items = [];
    int panelHeight;
    readonly int minPanelHeight;
    readonly float rowMarginForButton;
    bool disposed, open, shown = true;
    bool? pendingOpen;

    // Opening: the panel reads the device first, for so long at most, so it opens at the height its lists need.
    const double MaxOpeningSeconds = 0.3;

    bool opening;
    double openingSeconds;

    /// <summary>Creates the strip's window in <paramref name="parent"/>'s client area (pixels). With a panel (made
    /// once the strip's layout exists), the strip has an Audio button that opens the panel below it, set off from the
    /// strip by a divider line.</summary>
    public StatusStrip(NativeWindow parent, int y, int width, int height, double scale, Func<StatusStrip, AudioSettingsPanel>? createPanel = null)
    {
        window = parent.CreateChild(0, y, width, height);

        try
        {
            host = new MonoGameHost(window.Handle, window.ClientWidth, window.ClientHeight) { ClearColor = new Color(Background.R, Background.G, Background.B) };
        }
        catch
        {
            window.Dispose();
            throw;
        }

        try
        {
            layout = new MonoGameLayout { DisplayScale = (float)scale };
            host.SetLayout(layout);

            AudioTextures.Load();

            row = new StatusRow
            {
                HorizontalAlignment = EHorizontalAlignment.Stretch,
                VerticalAlignment = EVerticalAlignment.Center,
                ChildSpacing = Spacing,
            };

            // Its height whatever the window's (a bigger detached window gives the panel the room)
            var stripRow = new Dock
            {
                HorizontalAlignment = EHorizontalAlignment.Stretch,
                VerticalAlignment = EVerticalAlignment.Top,
                DesiredHeight = Height,
                Padding = new LayoutPadding(Margin, 0),
            };
            stripRow.Children.Add(row);

            var root = new VerticalStack
            {
                HorizontalAlignment = EHorizontalAlignment.Stretch,
                VerticalAlignment = EVerticalAlignment.Stretch,
                BackgroundColor = Background,
            };

            root.Children.Add(stripRow);

            if (createPanel != null)
            {
                // A toggle: pressed while the panel is open.
                audioButton = new TextButton("Audio", () => SetOpen(audioButton!.IsPressed))
                {
                    IsToggleButton = true,
                    HorizontalAlignment = EHorizontalAlignment.Right,
                    DesiredHeight = Height - 2 * ButtonInset,
                };
                stripRow.Children.Add(audioButton);

                // The row ends where the button begins, so the items fit in the room beside it.
                audioButton.GetSize(out float buttonWidth, out _);
                rowMarginForButton = buttonWidth + Spacing;
                row.Margin = new LayoutPadding(0, 0, rowMarginForButton, 0);

                divider = new UIElement
                {
                    HorizontalAlignment = EHorizontalAlignment.Stretch,
                    DesiredHeight = DividerHeight,
                    BackgroundColor = Layout.Current.Theme.Border,
                    Visible = false,
                };
                root.Children.Add(divider);

                panel = createPanel(this);

                // Without any channels or MIDI inputs yet: the least it needs
                minPanelHeight = panelHeight = DividerHeight + panel.MeasureHeight();
                panel.HeightChanged = UpdatePanelHeight;

                panel.Visible = false;
                root.Children.Add(panel);
            }

            layout.RootUIElement = root;
        }
        catch
        {
            host.Dispose();
            window.Dispose();
            throw;
        }

        window.KeepControl(); // after SDL wrapped the window
        window.Resized += host.Resize;
        window.Input += OnInput;

        // Detached, its window's close button closes the panel (which puts it back), and it can move to another
        // monitor on its own.
        window.CloseRequested += () =>
        {
            SetOpen(false);

            return false;
        };

        window.ScaleChanged += newScale =>
        {
            if (window.IsDetached) SetScale(newScale);
        };

        // Detached, a frame as soon as the window needs one (it's shown once its content has drawn)
        window.Exposed += () =>
        {
            if (window.IsDetached && !disposed) host.Tick(0);
        };
    }

    /// <summary>The strip was clicked.</summary>
    public event Action? Clicked;

    /// <summary>The panel opened or closed: the strip's window needs <see cref="TotalHeight"/> now.</summary>
    public event Action? OpenChanged;

    /// <summary>The height the open panel needs changed, and <see cref="TotalHeight"/> with it (it was the height given),
    /// while the strip is in the main window (detached, it resizes its own).</summary>
    public event Action<int>? TotalHeightChanged;

    /// <summary>Whether the settings panel is open.</summary>
    public bool IsOpen => open;

    /// <summary>Whether the settings panel is about to open (it's reading the device).</summary>
    public bool IsOpening => opening;

    /// <summary>The settings panel, if the strip has one.</summary>
    public AudioSettingsPanel? Panel => panel;

    /// <summary>The height the strip's window needs, in logical units: the strip, and the panel when it's open.</summary>
    public int TotalHeight => Height + (open ? panelHeight : 0);

    // The panel's lists have other items: its height follows.
    void UpdatePanelHeight()
    {
        int needed = DividerHeight + panel!.MeasureHeight();

        if (needed == panelHeight) return;

        int oldHeight = TotalHeight, oldPixels = Pixels(oldHeight);

        panelHeight = needed;

        if (open && window.IsDetached)
        {
            int height = window.ClientHeight, newPixels = Pixels(TotalHeight);

            // A window the user made higher keeps its height, if that's enough.
            window.SetClientSize(window.ClientWidth, height > oldPixels ? Math.Max(height, newPixels) : newPixels);
        }
        else if (open)
        {
            TotalHeightChanged?.Invoke(oldHeight);
        }

        layout.UpdateLayout();
    }

    int Pixels(int units) => (int)Math.Round(units * window.Scale);

    /// <summary>Opens or closes the panel, at the start of the next tick (not while the layout handles input). It opens
    /// once it has read the device, or soon after if that takes long.</summary>
    public void SetOpen(bool value)
    {
        if (panel != null) pendingOpen = value;
    }

    /// <summary>Whether the strip shows in the main window. Hidden, it isn't drawn. A detached strip always shows (in its
    /// own window), and takes this back as it's attached.</summary>
    public bool IsShown => shown;

    /// <summary>Shows or hides the strip in the main window (see <see cref="IsShown"/>).</summary>
    public void SetShown(bool value)
    {
        if (value == shown) return;

        shown = value;

        if (window.IsDetached) return;

        if (shown) window.Show();
        else window.Hide();
    }

    /// <summary>Moves and resizes the strip in its parent (pixels). Ignored while detached.</summary>
    public void SetBounds(int y, int width, int height)
    {
        if (window.IsDetached) return;

        window.SetPosition(0, y);
        window.SetClientSize(Math.Max(width, 1), Math.Max(height, 1));
    }

    /// <summary>Whether the strip's window is out of the main window, in one of its own (<see cref="Detach"/>).</summary>
    public bool IsDetached => window.IsDetached;

    /// <summary>Moves the strip's window out of the main window into one of its own, titled <paramref name="title"/>,
    /// its client area <paramref name="width"/> x <paramref name="height"/> pixels with its top left at (x, y) pixels
    /// from the main window's client area's (moved onto the screen if it doesn't fit there), owned by the main window.
    /// The user can make it bigger (the panel's lists grow), or less high (they show fewer rows, down to one). Its height
    /// follows the panel's. Returns false where windows can't detach.</summary>
    public bool Detach(string title, int x, int y, int width, int height)
    {
        width = Math.Max(width, 1);
        height = Math.Max(height, 1);

        // Sized first, so the window is placed on the screen at its full size
        window.SetClientSize(width, height);

        // The window's close button, Cancel and OK close the panel: the items take the button's room. Before it detaches,
        // so its first frame is already laid out so.
        ShowAudioButton(false);

        if (!window.Detach(title, x, y, width, Math.Min(height, Pixels(Height + minPanelHeight))))
        {
            ShowAudioButton(true);

            return false;
        }

        return true;
    }

    /// <summary>Where the detached window is (pixels from the main window, as for <see cref="Detach"/>), if the user
    /// moved it.</summary>
    public bool TryGetDetachedPosition(out int x, out int y) => window.TryGetDetachedPosition(out x, out y);

    /// <summary>Puts the strip's window back into the main window, as <see cref="SetBounds"/> places it.</summary>
    public void Attach(int y, int width, int height)
    {
        window.Attach(0, y);

        // Attaching shows the window (X11)
        if (!shown) window.Hide();

        ShowAudioButton(true);

        SetBounds(y, width, height);
    }

    // The Audio button, and the items' room beside it.
    void ShowAudioButton(bool show)
    {
        if (audioButton == null) return;

        audioButton.Visible = show;
        row.Margin = new LayoutPadding(0, 0, show ? rowMarginForButton : 0, 0);

        layout.UpdateLayout();
    }

    /// <summary>The window moved to a monitor with another display scale.</summary>
    public void SetScale(double scale)
    {
        layout.DisplayScale = (float)scale;
        host.Resize(window.ClientWidth, window.ClientHeight); // lays out again at the new scale
    }

    /// <summary>What to show, most important first.</summary>
    public void Show(IReadOnlyList<StatusItem> newItems)
    {
        if (newItems.SequenceEqual(items)) return;

        items = newItems;

        // All of them: the row decides, as it's laid out, which fit (and so follows resizes on its own).
        // The texts are kept and changed, not made again: that would restart the tooltip of the one under the mouse.
        while (row.Children.Count > items.Count)
            row.Children.RemoveAt(row.Children.Count - 1);

        while (row.Children.Count < items.Count)
            row.Children.Add(new StatusText());

        for (int i = 0; i < items.Count; i++)
        {
            StatusItem item = items[i];
            var itemText = (StatusText)row.Children[i];

            itemText.Text = item.Text;
            itemText.ShortText = item.ShortText;
            itemText.ToolTip = item.ToolTip;
            itemText.TextColor = item.Warning ? WarningColor : TextColor;
        }

        layout.UpdateLayout();
    }

    /// <summary>Draws the strip. Call regularly.</summary>
    public void Tick(double secondsElapsed)
    {
        if (disposed) return;

        if (pendingOpen is bool next)
        {
            pendingOpen = null;

            if (next && !open)
            {
                if (!opening)
                {
                    opening = true;
                    openingSeconds = 0;

                    audioButton!.SetPressed(true);
                    panel!.Refresh();
                }
            }
            else if (!next && open)
            {
                panel!.StopTest();

                ShowPanel(false);
            }
            else if (opening)
            {
                opening = false;

                audioButton!.SetPressed(false);
            }
        }

        // Open or not: device work started while it was open finishes.
        panel?.Tick(secondsElapsed);

        if (opening)
        {
            openingSeconds += secondsElapsed;

            if (!panel!.Busy || (openingSeconds >= MaxOpeningSeconds))
            {
                opening = false;

                ShowPanel(true);
            }
        }

        if (shown || window.IsDetached) host.Tick((float)secondsElapsed);
    }

    void ShowPanel(bool show)
    {
        open = show;

        panel!.Visible = divider!.Visible = open;
        audioButton!.SetPressed(open);

        if (!open) host.ReleaseAllInput();

        layout.UpdateLayout();

        OpenChanged?.Invoke();
    }

    // The mouse is the layout's (the Audio button, the panel).
    bool OnInput(in WindowInputEvent e)
    {
        switch (e.Type)
        {
            case WindowInputEventType.MouseMove:
                host.MouseMove(e.X, e.Y);

                return true;

            case WindowInputEventType.MouseDown:
            case WindowInputEventType.MouseUp:
                host.MouseButton((int)e.Button, e.Type == WindowInputEventType.MouseDown, e.X, e.Y);

                // On the strip itself (not the panel): the host gives the keys back to the editor.
                if (e.Type == WindowInputEventType.MouseDown && e.Y < Height * layout.TotalScale) Clicked?.Invoke();

                return true;

            case WindowInputEventType.MouseWheel:
                host.MouseMove(e.X, e.Y);
                host.MouseWheel(e.WheelDelta);

                return true;

            case WindowInputEventType.MouseLeave:
                host.MouseLeave();

                return false;
        }

        return false;
    }

    public void Dispose()
    {
        if (disposed) return;

        disposed = true;

        // The plugin back on the device, and nothing left to run after the engine stops.
        panel?.StopTest();
        panel?.FinishWork();

        host.Dispose();
        window.Dispose();
    }

    /// <summary>Whether the configured device isn't the one running: it was unavailable, or it stopped, and the engine
    /// went to the internal clock (the warning <see cref="Describe"/> puts first).</summary>
    public static bool HasDeviceWarning(AudioState state) =>
        state.Fallback || ((state.Driver == ClockDriver.Name) && (state.Error != null));

    /// <summary>
    /// The audio engine's state as status items, most important first: a warning when the configured device isn't the
    /// one running (the reason is its tooltip), or the device, its rate and buffer size (with its latency); the plugin's
    /// load (percent of each block's time; NaN if not known yet) and dropouts.
    /// </summary>
    public static List<StatusItem> Describe(AudioState state, double loadPercent, long dropouts)
    {
        var result = new List<StatusItem>();
        bool onClock = state.Driver == ClockDriver.Name;

        if (state.Fallback)
            result.Add(new StatusItem("Device unavailable", Warning: true, ToolTip: state.Error));
        else if (onClock && state.Error != null)
            result.Add(new StatusItem("Device stopped", Warning: true, ToolTip: state.Error));

        if (onClock)
        {
            if (!state.Fallback && state.Error == null) result.Add(new StatusItem("No audio device"));
        }
        else
        {
            result.Add(DeviceItem(state.Driver, state.Device));
        }

        double rate = state.Format?.SampleRate ?? 0;

        // The internal clock's aren't a device's
        if (!onClock && rate > 0)
        {
            result.Add(new StatusItem($"{rate / 1000:0.#} kHz"));

            if (state.BufferSize > 0)
            {
                // The latency: input and output, if the device reports it
                int latency = state.InputLatency + state.OutputLatency;
                string ms = latency > 0 ? $" ({latency / rate * 1000:0.0} ms)" : "";

                result.Add(new StatusItem($"{state.BufferSize} samples{ms}"));
            }
        }

        if (state.Running && !double.IsNaN(loadPercent))
            result.Add(new StatusItem($"Load {loadPercent:0}%", Warning: loadPercent >= 80));
        if (dropouts > 0)
            result.Add(new StatusItem(dropouts == 1 ? "1 dropout" : $"{dropouts} dropouts", Warning: true));

        return result;
    }

    static StatusItem DeviceItem(string driver, string? device)
    {
        if (device == null)
            return new StatusItem(driver);

        string? shortText = device.Length > MaxDeviceLength ? $"{driver}: {device[..MaxDeviceLength].TrimEnd()}..." : null;

        return new StatusItem($"{driver}: {device}", ShortText: shortText);
    }
}

/// <summary>An item's text in the strip, and the shorter one it can be cut toward (see <see cref="StatusRow"/>).</summary>
class StatusText : FittedTextBlock
{
    public string? ShortText { get; set; }
}

/// <summary>
/// The strip's items in priority order. If they don't all fit, those with a short text are cut first, by no more than
/// they need and no further than it. Then: those that fit at that width, then the first that doesn't, cut short with "..."
/// in the room left (a <see cref="FittedTextBlock"/> does the cutting); the rest are hidden. Decided as the row is laid
/// out, so it follows resizes and new items without being asked.
/// </summary>
class StatusRow : HorizontalStack
{
    // The items with a short text at the width that makes all the items fit, if their short texts allow it.
    void CutToShortTexts()
    {
        float overflow = ChildSpacing * (children.Count - 1) - ContentBounds.Width;

        foreach (UIElement child in children)
        {
            child.DesiredWidth = 0;
            child.GetSize(out float width, out _);

            overflow += width;
        }

        foreach (UIElement child in children)
        {
            if ((overflow <= 0) || child is not StatusText { ShortText: string shortText } item)
                continue;

            item.GetSize(out float width, out _);
            item.TextFont.MeasureString(shortText, out float shortWidth, out _);

            // Whole units, so rounding never cuts another item
            float cutWidth = Math.Max(MathF.Ceiling(shortWidth), MathF.Floor(width - overflow));

            if (cutWidth >= width)
                continue;

            item.DesiredWidth = cutWidth;
            overflow -= width - cutWidth;
        }
    }

    public override void UpdateContentLayout()
    {
        CutToShortTexts();

        float used = 0;
        bool full = false;

        foreach (UIElement child in children)
        {
            child.GetSize(out float width, out _);

            float needed = (used > 0 ? ChildSpacing : 0) + width;
            bool overflows = !full && (used + needed > ContentBounds.Width);

            child.Visible = !full;

            // Stretched, the cut item takes the room left: the stack gives it its width less the overflow.
            child.HorizontalAlignment = overflows ? EHorizontalAlignment.Stretch : EHorizontalAlignment.Left;

            full |= overflows;
            used += needed;
        }

        base.UpdateContentLayout();
    }
}
