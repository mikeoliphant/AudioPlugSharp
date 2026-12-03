using AudioIOSharp;
using AudioPlugSharp;
using AudioPlugSharpUILayout;
using UILayout;

namespace AudioPlugSharpStandalone;

/// <summary>
/// The audio settings, shown above the status strip when it's opened (the strip stays below as the panel's status
/// bar), laid out as SpiceForge's audio dialog, in outlined sections: the driver, the device and its control panel, and
/// the input and output channels; the MIDI inputs (for a plugin that takes MIDI); rate and buffer size; a test (a tone or
/// the inputs looped back) with a level meter per chosen channel beside it; a message row; then Load global, Save global,
/// Cancel and OK. OK and Test apply the settings (and save them). Load global shows the global settings (shared by every standalone
/// host) for OK to apply; Save global saves the choices shown as them.
///
/// Device work (looking for devices, reading one, applying, the test, the control panel) runs off the UI thread, one
/// step at a time, with a message saying what it waits for; each step's result is used on the UI thread, in
/// <see cref="Tick"/>. Meanwhile OK, Test, Control panel and the global buttons do nothing; Cancel still closes.
/// </summary>
public class AudioSettingsPanel : VerticalStack
{
    /// <summary>The narrowest the panel lays out well, in logical units: the window widens to it while it's open.</summary>
    public const int MinWidth = 520;

    const int RowHeight = 34, HeaderHeight = 28, ButtonsHeight = 36, MessageHeight = 24;
    // The most rows the channel and MIDI lists ask for: beyond that, they scroll.
    const int MaxListRows = 4;

    const int Spacing = 8, LabelWidth = 90, LabelIndent = 6, MeterHeight = 10;

    readonly AudioEngine engine;
    readonly IAudioClient mainClient;
    readonly Action<AudioConfig> applied;
    readonly Action close;
    readonly bool hasMidiInput;
    readonly Func<AudioConfig?> loadGlobal;
    readonly Func<AudioConfig, bool> saveGlobal;

    readonly DropDown<string> driver = new(), device = new();
    readonly DropDown<int?> rate = new(), buffer = new();
    readonly DropDown<AudioTestSignal> signal = new();
    readonly TextButton controlPanel, test;
    readonly CheckList<string> inputs = new(StringComparer.OrdinalIgnoreCase), outputs = new(StringComparer.OrdinalIgnoreCase);
    readonly CheckList<string> midiInputs = new(StringComparer.OrdinalIgnoreCase);
    readonly MeterRow inputMeters = new(), outputMeters = new();
    readonly FittedTextBlock message;

    AudioDeviceInfo? info;
    AudioTestClient? testClient;
    readonly List<float> peaks = new();

    // The device work to do, in order, and the step running: what it waits for, and what to do with its task once done.
    readonly Queue<(Func<Task> Start, string Waiting, Action<Task> Then)> work = new();
    Task? running;
    string waiting = "";
    Action<Task>? then;

    // The last error, shown when nothing is running; else a note (what Load global or Save global did).
    string error = "", note = "";

    /// <param name="mainClient">What runs on the device when the test doesn't: the plugin.</param>
    /// <param name="applied">A configuration is now in use (to save).</param>
    /// <param name="close">Closes the panel (Cancel, and OK once applied).</param>
    /// <param name="hasMidiInput">Whether the plugin takes MIDI: without it, no MIDI inputs are shown or chosen.</param>
    /// <param name="loadGlobal">The global settings' configuration, or null if none are saved.</param>
    /// <param name="saveGlobal">Saves a configuration as the global settings; false if it couldn't be.</param>
    public AudioSettingsPanel(AudioEngine engine, IAudioClient mainClient, Action<AudioConfig> applied, Action close, bool hasMidiInput,
        Func<AudioConfig?> loadGlobal, Func<AudioConfig, bool> saveGlobal)
    {
        this.engine = engine;
        this.mainClient = mainClient;
        this.applied = applied;
        this.close = close;
        this.hasMidiInput = hasMidiInput;
        this.loadGlobal = loadGlobal;
        this.saveGlobal = saveGlobal;

        // Given more room than it needs (a window made bigger), the channel and MIDI lists grow.
        HorizontalAlignment = EHorizontalAlignment.Stretch;
        VerticalAlignment = EVerticalAlignment.Stretch;
        BackgroundColor = Layout.Current.Theme.Background; // darker than the status strip above it
        Padding = new LayoutPadding(Spacing, Spacing, Spacing, Spacing);
        ChildSpacing = Spacing;

        controlPanel = Button("Control panel", ShowControlPanel);
        // A toggle: pressed while the test runs.
        test = Button("Test", ToggleTest);
        test.IsToggleButton = true;

        driver.SelectAction = DriverChanged;
        device.SelectAction = DeviceChanged;

        inputs.CheckAction = () => inputMeters.SetChannels(inputs.Checked);
        outputs.CheckAction = () => outputMeters.SetChannels(outputs.Checked);

        signal.SetItems([("Tone", AudioTestSignal.Tone), ("Inputs", AudioTestSignal.Inputs)]);
        signal.HorizontalAlignment = EHorizontalAlignment.Left;
        // As wide as the item shown
        signal.SelectAction = () => Layout.Current.UpdateLayout();

        // The device and its channels: the headers and the lists ask for no width, so stretched, each takes half.
        var headers = new HorizontalStack { HorizontalAlignment = EHorizontalAlignment.Stretch, DesiredHeight = HeaderHeight, ChildSpacing = Spacing };

        foreach (string header in new[] { "Inputs", "Outputs" })
        {
            headers.Children.Add(new FittedTextBlock
            {
                Text = header,
                TextColor = Layout.Current.Theme.MutedText,
                RequestTextWidth = false,
                HorizontalAlignment = EHorizontalAlignment.Stretch,
                VerticalAlignment = EVerticalAlignment.Center,
                Margin = new LayoutPadding(LabelIndent, 0, 0, 0)
            });
        }

        foreach (CheckList<string> list in new[] { inputs, outputs, midiInputs })
        {
            list.HorizontalAlignment = EHorizontalAlignment.Stretch;
            list.VerticalAlignment = EVerticalAlignment.Stretch;
            list.TextColor = Layout.Current.Theme.Text;
        }

        var channels = new HorizontalStack
        {
            HorizontalAlignment = EHorizontalAlignment.Stretch,
            VerticalAlignment = EVerticalAlignment.Stretch,
            ChildSpacing = Spacing,
        };

        // Both as high as the longer list
        channels.Children.Add(new Frame(inputs) { HorizontalAlignment = EHorizontalAlignment.Stretch, VerticalAlignment = EVerticalAlignment.Stretch });
        channels.Children.Add(new Frame(outputs) { HorizontalAlignment = EHorizontalAlignment.Stretch, VerticalAlignment = EVerticalAlignment.Stretch });

        Children.Add(GrowingSection(Row("Driver", driver), Row("Device", device, controlPanel), headers, channels));

        // The MIDI inputs: JACK's MIDI ports, or the system's for the other drivers.
        if (hasMidiInput)
        {
            TextBlock midiHeader = Text("MIDI inputs", Layout.Current.Theme.MutedText);
            midiHeader.DesiredHeight = HeaderHeight;
            midiHeader.Margin = new LayoutPadding(LabelIndent, 0, 0, 0);

            midiInputs.EmptyText = "No MIDI inputs";

            var midiList = new Frame(midiInputs)
            {
                HorizontalAlignment = EHorizontalAlignment.Stretch,
                VerticalAlignment = EVerticalAlignment.Stretch,
            };

            Children.Add(GrowingSection(midiHeader, midiList));
        }

        // The format: the rate and buffer size, half the row each. Their widths depend on what they show, so they need
        // equal sizes, and margins for the gap: ChildSpacing doesn't work with ChildrenEqualSize yet (UILayout).
        HorizontalStack rateRow = Row("Rate", rate);
        rateRow.Margin = new LayoutPadding(0, 0, Spacing / 2, 0);

        HorizontalStack bufferRow = Row("Buffer", buffer, alignLabel: false);
        bufferRow.Margin = new LayoutPadding(Spacing / 2, 0, 0, 0);

        var format = new HorizontalStack { HorizontalAlignment = EHorizontalAlignment.Stretch, ChildrenEqualSize = true };
        format.Children.Add(rateRow);
        format.Children.Add(bufferRow);

        Children.Add(Section(format));

        // The test, then the chosen channels' levels in the rest of the row.
        var testRow = new HorizontalStack { HorizontalAlignment = EHorizontalAlignment.Stretch, DesiredHeight = RowHeight, ChildSpacing = Spacing };
        testRow.Children.Add(test);
        testRow.Children.Add(signal);
        testRow.Children.Add(Text("In", Layout.Current.Theme.Text));
        testRow.Children.Add(inputMeters);
        testRow.Children.Add(Text("Out", Layout.Current.Theme.Text));
        testRow.Children.Add(outputMeters);

        Children.Add(Section(testRow));

        // The message, on a row of its own above the buttons (always there, so the panel doesn't change height), cut short
        // if it's too long (all of it is in its tooltip).
        message = new FittedTextBlock
        {
            HorizontalAlignment = EHorizontalAlignment.Stretch,
            DesiredHeight = MessageHeight,
            VerticalAlignment = EVerticalAlignment.Center,
            RequestTextWidth = false,
            Margin = new LayoutPadding(LabelIndent, 0, 0, 0)
        };

        Children.Add(message);

        // The global settings on the left, Cancel and OK on the right.
        var buttons = new HorizontalStack { HorizontalAlignment = EHorizontalAlignment.Stretch, DesiredHeight = ButtonsHeight, ChildSpacing = Spacing };
        buttons.Children.Add(Button("Load global", LoadGlobal));
        buttons.Children.Add(Button("Save global", SaveGlobal));
        buttons.Children.Add(new UIElement { HorizontalAlignment = EHorizontalAlignment.Stretch });
        buttons.Children.Add(Button("Cancel", Cancel));
        buttons.Children.Add(new TextButton("OK", Ok) { Primary = true });
        Children.Add(buttons);

        SizeLists(MaxListRows);
    }

    /// <summary>Called when the lists' items changed, and so maybe the height the panel needs.</summary>
    public Action? HeightChanged { get; set; }

    /// <summary>The height the panel needs for its lists' items now, in logical units.</summary>
    public int MeasureHeight()
    {
        SizeLists(MaxListRows);

        GetSize(out _, out float height);

        return (int)Math.Ceiling(height);
    }

    // As high as their items, up to a number of rows: a list scrolls, so it has no height of its own.
    void SizeLists(int maxRows)
    {
        foreach (CheckList<string> list in new[] { inputs, outputs, midiInputs })
            list.DesiredHeight = MathF.Ceiling(Math.Clamp(list.ItemCount, 1, maxRows) * list.ItemHeight);
    }

    // With less room than the panel needs, the lists show fewer rows, so the buttons stay in view. (A unit's leeway: the
    // window's height is in whole pixels.)
    public override void UpdateContentLayout()
    {
        for (int rows = MaxListRows; rows > 0; rows--)
        {
            SizeLists(rows);

            GetSize(out _, out float needed);

            if (needed <= LayoutBounds.Height + 1)
                break;
        }

        base.UpdateContentLayout();
    }

    // An outlined group of rows.
    static Section Section(params UIElement[] rows)
    {
        var stack = new VerticalStack { HorizontalAlignment = EHorizontalAlignment.Stretch, ChildSpacing = 4 };

        foreach (UIElement row in rows)
            stack.Children.Add(row);

        return new Section(stack);
    }

    // A section that takes a share of the panel's spare height, for its rows that stretch.
    static Section GrowingSection(params UIElement[] rows)
    {
        var stack = new VerticalStack { HorizontalAlignment = EHorizontalAlignment.Stretch, VerticalAlignment = EVerticalAlignment.Stretch, ChildSpacing = 4 };

        foreach (UIElement row in rows)
            stack.Children.Add(row);

        return new Section(stack) { VerticalAlignment = EVerticalAlignment.Stretch };
    }

    // A label, then the content taking the rest of the row (but what's beside it). The label is as wide as the other
    // rows', so their contents line up, unless alignLabel is false.
    static HorizontalStack Row(string label, UIElement content, UIElement? side = null, bool alignLabel = true)
    {
        var row = new HorizontalStack { HorizontalAlignment = EHorizontalAlignment.Stretch, DesiredHeight = RowHeight, ChildSpacing = Spacing };

        TextBlock text = Text(label, Layout.Current.Theme.Text);
        text.Margin = new LayoutPadding(LabelIndent, 0, 0, 0);

        if (alignLabel)
            text.DesiredWidth = LabelWidth - Spacing - LabelIndent;

        row.Children.Add(text);

        if (content.HorizontalAlignment != EHorizontalAlignment.Left) content.HorizontalAlignment = EHorizontalAlignment.Stretch;
        row.Children.Add(content);

        if (side != null) row.Children.Add(side);

        return row;
    }

    static TextBlock Text(string text, UIColor color) =>
        new(text) { TextColor = color, VerticalAlignment = EVerticalAlignment.Center };

    static TextButton Button(string text, Action click) => new(text, click);

    // ---- device work, off the UI thread ----------------------------------------------------------------------------

    /// <summary>Whether device work is queued or running.</summary>
    public bool Busy => running != null || work.Count > 0;

    // Queues a step: start (on a pool thread: some drivers' calls block) shows the waiting message until it's done, then
    // next gets its task on the UI thread.
    void Run(Func<Task> start, string waitingFor, Action<Task> next)
    {
        work.Enqueue((() => Task.Run(start), waitingFor, next));

        StartNext();
    }

    void Run<T>(Func<Task<T>> start, string waitingFor, Action<Task<T>> next)
    {
        work.Enqueue((() => Task.Run(start), waitingFor, task => next((Task<T>)task)));

        StartNext();
    }

    void StartNext()
    {
        if (running == null && work.Count > 0)
        {
            (Func<Task> start, string waitingFor, Action<Task> next) = work.Dequeue();

            running = start();
            waiting = waitingFor;
            then = next;
        }

        ShowMessage();
    }

    // The step's error, if it failed (shown, after the prefix).
    bool Failed(Task task, string prefix = "")
    {
        if (!task.IsFaulted)
            return false;

        Exception e = task.Exception!.InnerException ?? task.Exception;

        error = prefix + e.Message;

        return true;
    }

    // What's running, or else the last error, or else the note.
    void ShowMessage()
    {
        bool busy = running != null;
        bool isError = !busy && (error != "");
        string text = busy ? waiting + "..." : isError ? error : note;

        if (text == message.Text)
            return;

        message.Text = text;
        message.TextColor = isError ? Layout.Current.Theme.Warning : Layout.Current.Theme.MutedText;
    }

    // A new start for the message: no error, no note.
    void ClearMessage()
    {
        error = "";
        note = "";
    }

    /// <summary>[UI thread] Carries on with device work that finished, and updates the meters. Call every frame, open
    /// or not (work started before the panel closed still finishes).</summary>
    public void Tick(double secondsElapsed)
    {
        if (running is { IsCompleted: true } done)
        {
            Action<Task> next = then!;

            running = null;
            then = null;

            next(done);

            StartNext();
        }

        if (testClient == null) return;

        float decay = (float)Math.Exp(-secondsElapsed / 0.25);

        testClient.TakeInputPeaks(peaks);
        inputMeters.Update(testClient.InputNames, peaks, decay);

        testClient.TakeOutputPeaks(peaks);
        outputMeters.Update(testClient.OutputNames, peaks, decay);
    }

    /// <summary>[UI thread] Runs the device work left to its end, waiting for it. Called when the window closes, before
    /// the engine stops.</summary>
    public void FinishWork()
    {
        while (running != null)
        {
            try
            {
                running.Wait();
            }
            catch (AggregateException)
            {
                // The step's own continuation sees it.
            }

            Tick(0);
        }
    }

    // ---- showing the settings ---------------------------------------------------------------------------------------

    /// <summary>Shows the configuration in use. Called when the panel opens.</summary>
    public void Refresh()
    {
        ClearMessage();

        AudioConfig config = engine.Config;

        driver.SetItems(engine.Drivers.Select(d => (d.DriverName, d.DriverName)));
        driver.SelectValue(d => string.Equals(d, config.Driver, StringComparison.OrdinalIgnoreCase));

        ShowConfig(config);
    }

    // Another driver starts from what was last used with it, as at startup; a remembered device that's gone gives way to
    // the first.
    void DriverChanged()
    {
        ClearMessage();

        AudioConfig config = engine.ConfigFor(driver.Value!);

        // MIDI inputs never chosen with this driver: the ones chosen now, where it has them too (the system's MIDI
        // inputs are the same for every driver but JACK).
        ShowConfig(config, config.MidiInputs == null ? new MidiChoice(midiInputs.Checked, ShowMissing: false) : null);
    }

    // The MIDI inputs to show checked, and whether the ones the device doesn't have are shown too (as not connected),
    // so a configuration's choice isn't dropped when a keyboard is unplugged.
    record MidiChoice(IReadOnlyList<string>? Chosen, bool ShowMissing);

    // The MIDI inputs checked now, kept as they are.
    MidiChoice CurrentMidi() => new(midiInputs.Checked, ShowMissing: true);

    void DeviceChanged()
    {
        ClearMessage();

        LoadDeviceInfo(null, null, null, null, CurrentMidi());
    }

    // The driver's devices, then the chosen one's channels and formats. A result for a driver no longer chosen is
    // dropped (a newer one is on its way).
    void ShowConfig(AudioConfig config, MidiChoice? midi = null)
    {
        midi ??= new MidiChoice(config.MidiInputs, ShowMissing: true);

        string queried = driver.Value!;

        Run(() => engine.Driver(queried).Devices(), "Looking for devices", task =>
        {
            if (driver.Value != queried)
                return;

            IReadOnlyList<string> names = Failed(task) ? [] : task.Result;

            device.SetItems(names.Select(n => (n, n)));
            device.SelectValue(n => string.Equals(n, config.Device, StringComparison.OrdinalIgnoreCase));

            // Channels are kept only for the device they were chosen on.
            bool sameDevice = config.Device != null && string.Equals(device.Value, config.Device, StringComparison.OrdinalIgnoreCase);

            LoadDeviceInfo(sameDevice ? config.Inputs : null, sameDevice ? config.Outputs : null, config.SampleRate, config.BufferSize, midi);
        });
    }

    // The device's channels, rates and buffer sizes, with the given ones chosen (null: the device's defaults). A result
    // for a device no longer chosen is dropped.
    void LoadDeviceInfo(IReadOnlyList<string>? chosenInputs, IReadOnlyList<string>? chosenOutputs, int? wantedRate, int? wantedBuffer, MidiChoice midi)
    {
        string? queriedDriver = driver.Value, queriedDevice = device.Value;

        if (queriedDevice == null)
        {
            ShowDeviceInfo(null, chosenInputs, chosenOutputs, wantedRate, wantedBuffer, midi);

            return;
        }

        Run(() => engine.Driver(queriedDriver!).Info(queriedDevice), "Reading the device", task =>
        {
            if ((driver.Value != queriedDriver) || (device.Value != queriedDevice))
                return;

            // ASIO: another driver is running (OK still applies).
            AudioDeviceInfo? read = Failed(task) ? null : task.Result;

            ShowDeviceInfo(read, chosenInputs, chosenOutputs, wantedRate, wantedBuffer, midi);
        });
    }

    void ShowDeviceInfo(AudioDeviceInfo? read, IReadOnlyList<string>? chosenInputs, IReadOnlyList<string>? chosenOutputs, int? wantedRate, int? wantedBuffer,
        MidiChoice midi)
    {
        info = read;

        // A device's defaults: its first input, its first two outputs (as the engine takes a null list).
        inputs.SetItems(Channels(info?.Inputs), chosenInputs ?? info?.Inputs.Take(1) ?? []);
        outputs.SetItems(Channels(info?.Outputs), chosenOutputs ?? info?.Outputs.Take(2) ?? []);

        inputMeters.SetChannels(inputs.Checked);
        outputMeters.SetChannels(outputs.Checked);

        ShowMidiInputs(info?.MidiInputs ?? [], midi);

        controlPanel.Visible = info?.ControlPanel ?? false;

        // Auto: the device's own rate
        rate.SetItems([("Auto", (int?)null), .. (info?.SampleRates ?? []).Select(r => (FormatRate(r), (int?)r))]);

        rate.SelectValue(r => r == wantedRate);

        ShowBufferSizes(wantedBuffer);

        HeightChanged?.Invoke();
    }

    // The device's MIDI inputs, the chosen ones checked; chosen ones it doesn't have are shown as not connected, if asked
    // for, or else dropped.
    void ShowMidiInputs(IReadOnlyList<string> available, MidiChoice midi)
    {
        IReadOnlyList<string> chosen = midi.Chosen ?? [];

        var missing = chosen.Where(c => !available.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();

        IEnumerable<(string, string)> items = Channels(available);

        if (midi.ShowMissing)
            items = items.Concat(missing.Select(m => ($"{m} (not connected)", m)));

        midiInputs.SetItems(items, midi.ShowMissing ? chosen : chosen.Except(missing, StringComparer.OrdinalIgnoreCase));
    }

    // A device's channels as check list items (the name is the value).
    static IEnumerable<(string, string)> Channels(IReadOnlyList<string>? names) => (names ?? []).Select(n => (n, n));

    // The buffer sizes, in samples. Auto: the device's own size.
    void ShowBufferSizes(int? wanted)
    {
        buffer.SetItems([("Auto", (int?)null), .. (info?.BufferSizes ?? []).Select(b => ($"{b}", (int?)b))]);

        buffer.SelectValue(b => b == wanted);

        Layout.Current.UpdateLayout();
    }

    static string FormatRate(double hz) => hz % 1000 == 0 ? $"{hz / 1000} kHz" : $"{hz / 1000:0.0} kHz";

    // ---- applying ---------------------------------------------------------------------------------------------------

    AudioConfig Selected() => new()
    {
        Driver = driver.Value ?? ClockDriver.Name,
        Device = device.Value,
        // A device without channels (the clock) keeps the defaults rather than saving empty lists.
        Inputs = info != null && info.Inputs.Count > 0 ? inputs.Checked : null,
        Outputs = info != null && info.Outputs.Count > 0 ? outputs.Checked : null,
        SampleRate = rate.Value,
        BufferSize = buffer.Value,
        MidiInputs = hasMidiInput && (midiInputs.Checked.Count > 0) ? midiInputs.Checked : null,
    };

    // Moves the engine to the settings shown, then (if it took) carries on with tookEffect, or else with failed.
    void Apply(Action tookEffect, Action? failed = null)
    {
        ClearMessage();

        AudioConfig selected = Selected();

        Run(() => engine.SetConfig(selected), "Opening the device", task =>
        {
            if (Failed(task, "Not applied: "))
            {
                Logger.Log("Audio settings " + error);

                failed?.Invoke();

                return;
            }

            applied(task.Result);

            tookEffect();
        });
    }

    void Ok()
    {
        if (Busy)
            return;

        StopTest();

        Apply(close);
    }

    void Cancel()
    {
        StopTest();

        close();
    }

    void ShowControlPanel()
    {
        if (Busy)
            return;

        ClearMessage();

        string? controlDriver = driver.Value, controlDevice = device.Value;

        Run(() => engine.ShowControlPanel(controlDriver, controlDevice), "Waiting for the control panel", task =>
        {
            if (Failed(task))
                return;

            // The driver may have changed its rate or buffer sizes.
            LoadDeviceInfo(inputs.Checked, outputs.Checked, rate.Value, buffer.Value, CurrentMidi());
        });
    }

    // ---- the global settings ----------------------------------------------------------------------------------------

    // Shows the global settings, to apply with OK (or Test) as any other choice. MIDI inputs they don't have (saved by a
    // host without MIDI) stay as they are.
    void LoadGlobal()
    {
        if (Busy)
            return;

        ClearMessage();

        AudioConfig? config = loadGlobal();

        if (config == null)
        {
            note = "No global settings saved yet";

            ShowMessage();

            return;
        }

        if (!engine.Drivers.Any(d => string.Equals(d.DriverName, config.Driver, StringComparison.OrdinalIgnoreCase)))
        {
            error = $"The global settings' driver ({config.Driver}) isn't available here";

            ShowMessage();

            return;
        }

        driver.SelectValue(d => string.Equals(d, config.Driver, StringComparison.OrdinalIgnoreCase));

        note = "Global settings shown: OK applies them";

        ShowConfig(config, config.MidiInputs == null ? CurrentMidi() : null);
    }

    // Saves the choices shown as the global settings (they needn't be applied here).
    void SaveGlobal()
    {
        if (Busy)
            return;

        ClearMessage();

        if (saveGlobal(Selected()))
            note = "Saved as the global settings";
        else
            error = "The global settings couldn't be saved";

        ShowMessage();
    }

    // ---- the test ---------------------------------------------------------------------------------------------------

    void ToggleTest()
    {
        if (testClient != null)
        {
            StopTest();

            return;
        }

        // The button stays up until the test runs.
        test.SetPressed(false);

        if (Busy)
            return;

        // With the settings above, applied first.
        Apply(StartTest);
    }

    void StartTest()
    {
        var client = new AudioTestClient(signal.Value);

        Run(() => engine.Attach(client), "Starting the test", task =>
        {
            if (Failed(task))
                return;

            testClient = client;
            test.Text = "Stop test";
            test.SetPressed(true);

            Layout.Current.UpdateLayout();

            // Closed while it started: the plugin goes back on the device.
            if (!Visible)
                StopTest();
        });
    }

    /// <summary>Stops the test, if it runs, and puts the plugin back on the device. Called when the panel closes.</summary>
    public void StopTest()
    {
        if (testClient == null) return;

        testClient.FadeOut(TimeSpan.FromMilliseconds(250));
        testClient = null;

        Run(() => engine.Attach(mainClient), "Stopping the test", task => Failed(task));

        test.Text = "Test";
        test.SetPressed(false);

        inputMeters.Clear();
        outputMeters.Clear();

        Layout.Current.UpdateLayout();
    }

    /// <summary>A level meter per chosen channel, sharing the row's width. Shown always; levels while the test runs, on the channels it opened.</summary>
    class MeterRow : HorizontalStack
    {
        List<string> names = [];

        public MeterRow()
        {
            ChildSpacing = 3;
            VerticalAlignment = EVerticalAlignment.Center;
            HorizontalAlignment = EHorizontalAlignment.Stretch;
        }

        public void SetChannels(List<string> channels)
        {
            names = channels;

            Children.Clear();

            foreach (string name in names)
                Children.Add(new LevelMeter { HorizontalAlignment = EHorizontalAlignment.Stretch, DesiredHeight = MeterHeight });

            Layout.Current.UpdateLayout();
        }

        public void Clear()
        {
            foreach (LevelMeter meter in Children.Cast<LevelMeter>())
                meter.Level = 0;
        }

        // Each meter shows its channel's peak since the last frame, or its last level decayed, whichever is higher.
        // Channels the device didn't open (chosen since the test started) stay at 0.
        public void Update(IReadOnlyList<string> open, List<float> peaks, float decay)
        {
            for (int i = 0; i < names.Count; i++)
            {
                var meter = (LevelMeter)Children[i];

                int index = IndexOf(open, names[i]);
                float peak = index >= 0 && index < peaks.Count ? peaks[index] : 0;

                meter.Level = Math.Max(meter.Level * decay, peak);
            }
        }

        static int IndexOf(IReadOnlyList<string> list, string name)
        {
            for (int i = 0; i < list.Count; i++)
                if (string.Equals(list[i], name, StringComparison.OrdinalIgnoreCase)) return i;

            return -1;
        }
    }
}
