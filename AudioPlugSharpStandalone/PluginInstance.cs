using AudioIOSharp;
using AudioPlugSharp;
using UILayout.Windowing;

namespace AudioPlugSharpStandalone;

/// <summary>
/// A plugin running in the standalone host, and the host it sees (<see cref="IAudioPlugin.Host"/>): its state, its
/// processing on the device's audio, its MIDI, and its parameter edits. The audio engine, the windows and the audio
/// settings are the <see cref="StandaloneHost"/>'s.
///
/// The plugin must come from <see cref="PluginLoader"/> (a load context of its own).
/// </summary>
internal class PluginInstance : IStandaloneHost, IDisposable
{
    readonly IAudioPlugin plugin;
    readonly IAudioPluginProcessor processor;

    PortBinding? inputBinding, outputBinding;
    bool processing;
    Exception? processFailure;
    long allocatedBytes, allocatingBlocks, firstAllocationFrame, framesSinceReset;

    public PluginInstance(IAudioPlugin plugin)
    {
        this.plugin = plugin ?? throw new ArgumentNullException(nameof(plugin));
        processor = plugin.Processor;
    }

    public IAudioPlugin Plugin => plugin;

    public IAudioPluginProcessor Processor => processor;

    /// <summary>Whether the plugin takes MIDI input (IAudioPluginProcessor.HasMidiInput), read once it's initialized.</summary>
    public bool HasMidiInput { get; private set; }

    /// <summary>Whether the plugin takes audio in: it has an input channel. Read once it's initialized.</summary>
    public bool HasAudioInput => (processor.InputPorts ?? []).Any(port => port.NumChannels > 0);

    public bool IsProcessing => processing;

    /// <summary>What the plugin allocated on the audio thread since <see cref="ResetAllocatedBytes"/>.</summary>
    public long AllocatedBytes => allocatedBytes;

    /// <summary>How many blocks allocated since <see cref="ResetAllocatedBytes"/>.</summary>
    public long AllocatingBlocks => allocatingBlocks;

    /// <summary>Where the first of them started, in frames processed since <see cref="ResetAllocatedBytes"/>.</summary>
    public long FirstAllocationFrame => firstAllocationFrame;

    /// <summary>The first exception the plugin's processing threw, if any.</summary>
    public Exception? ProcessFailure => processFailure;

    /// <summary>The plugin asked for the audio settings (any thread).</summary>
    public Action? AudioSettingsRequested { get; set; }

    /// <summary>The plugin asked for a cursor or fullscreen change (any thread): see <see cref="TakeCursorRequest"/> and
    /// <see cref="FullscreenRequest"/>.</summary>
    public Action? WindowRequested { get; set; }

    /// <summary>Initializes the plugin and restores its state, if given.</summary>
    public void Initialize(byte[]? state)
    {
        plugin.Host = this;
        processor.Initialize();
        PrepareParameters();
        editsEnabled = true;

        // The editor size before the state: a different one after it is a saved size (for a generated editor)
        defaultEditorSize = EditorSize();

        if (state != null) RestoreState(state);

        BitsPerSample = (processor.SampleFormatsSupported & EAudioBitsPerSample.Bits32) != 0 ? EAudioBitsPerSample.Bits32 : EAudioBitsPerSample.Bits64;

        HasMidiInput = processor.HasMidiInput;
    }

    (uint Width, uint Height)? defaultEditorSize;

    (uint Width, uint Height)? EditorSize() => plugin.Editor is IAudioPluginEditor editor ? (editor.EditorWidth, editor.EditorHeight) : null;

    /// <summary>The editor to show: the plugin's, or one generated from its parameters if it has none that this
    /// platform's windows can show. Null without either.
    /// <para>A generated editor starts as large as its controls need laid out at their default columns, and at least
    /// <paramref name="generatedMinWidth"/> wide. Resized, its size is the plugin's (<see cref="EditorSizeChanged"/>),
    /// saved with the plugin's state as for an editor of its own, and it comes back at that size, narrower than the least
    /// width too, but never smaller than its controls fit in (the generated editor keeps to that).</para></summary>
    public IAudioPluginEditor? CreateEditor(uint generatedMinWidth)
    {
        if (CanShow(plugin.Editor)) return plugin.Editor;

        if (!(processor.Parameters?.Count > 0) || (NativeWindow.PlatformWindowType == null)) return null;

        try
        {
            IAudioPluginEditor generated = PluginLoader.LoadGeneratedEditor(processor.Parameters, generatedMinWidth, plugin.PluginName);

            if (!CanShow(generated)) return null;

            // A saved size: the plugin's isn't what it was before its state was restored
            if (EditorSize() is (uint, uint) saved && (saved != defaultEditorSize))
                generated.SetEditorSize(saved.Width, saved.Height);

            return generated;
        }
        catch (Exception e)
        {
            Logger.Log("No generated editor: " + e.Message);
        }

        return null;
    }

    /// <summary>The editor took a new size from the host: a generated one's goes to the plugin, whose state keeps it (an
    /// editor of its own keeps its size itself).</summary>
    public void EditorSizeChanged(IAudioPluginEditor editor)
    {
        if ((editor == plugin.Editor) || (plugin.Editor == null)) return;

        plugin.Editor.SetEditorSize(editor.EditorWidth, editor.EditorHeight);
    }

    // Whether the editor can be shown in this platform's windows.
    static bool CanShow(IAudioPluginEditor? editor) =>
        editor != null && editor.HasUserInterface && NativeWindow.PlatformWindowType is NativeWindowType type &&
        editor.IsEditorWindowTypeSupported((EditorWindowType)type);

    public void Dispose()
    {
        inputBinding?.Dispose();
        outputBinding?.Dispose();
    }

    // ---- state --------------------------------------------------------------------------------------------------

    void RestoreState(byte[] state)
    {
        editsEnabled = false; // restoring sets every parameter's edit value; the processor gets the values directly

        try
        {
            processor.RestoreState(state);
        }
        catch (Exception e)
        {
            Logger.Log("Could not load the saved state: " + e);
        }
        finally
        {
            editsEnabled = true;
        }
    }

    /// <summary>The plugin's state, or null if it has none to give.</summary>
    public byte[]? GetState() => processor.SaveState();

    // ---- IAudioHost: transport ----------------------------------------------------------------------------------

    public double SampleRate { get; private set; } = ClockDriver.DefaultSampleRate;
    public uint MaxAudioBufferSize { get; private set; }
    public uint CurrentAudioBufferSize { get; private set; }
    public EAudioBitsPerSample BitsPerSample { get; private set; }
    public double BPM => 120;
    public long CurrentProjectSample { get; private set; }
    public bool IsPlaying => false;

    // ---- the plugin on the device -------------------------------------------------------------------------------

    /// <summary>Sets the plugin up for the device's rate and buffer size, and its ports for the device's channels, and
    /// starts it. Nothing processes meanwhile, and it must be stopped (<see cref="StopProcessing"/>).</summary>
    public void StartProcessing(AudioFormat format)
    {
        SampleRate = format.SampleRate;
        MaxAudioBufferSize = (uint)Math.Max(format.MaxFrames, 1);
        processor.InitializeProcessing();
        processor.SetMaxAudioBufferSize(MaxAudioBufferSize, BitsPerSample);
        inputBinding?.Dispose();
        outputBinding?.Dispose();
        inputBinding = new PortBinding(processor.InputPorts, input: true, MaxAudioBufferSize, BitsPerSample);
        outputBinding = new PortBinding(processor.OutputPorts, input: false, MaxAudioBufferSize, BitsPerSample);
        processor.Start();
        processing = true;
    }

    /// <summary>Stops the plugin, if it runs. Returns whether it did. Nothing processes meanwhile.</summary>
    public bool StopProcessing()
    {
        if (!processing) return false;

        processor.Stop();
        processing = false;

        return true;
    }

    public void ResetAllocatedBytes()
    {
        allocatedBytes = allocatingBlocks = firstAllocationFrame = framesSinceReset = 0;
    }

    // ---- audio thread -------------------------------------------------------------------------------------------

    bool blockEventsDispatched;

    // The block's MIDI, copied from the device's (its span lasts only for the callback, and can't be kept in a field)
    // and the other plugins', in order, for ProcessEvents to dispatch at its offsets; and where in the block
    // ProcessEvents has got to.
    const int MaxMidiEvents = 1024;
    readonly MidiEvent[] midi = new MidiEvent[MaxMidiEvents];
    int midiCount, midiNext, eventCursor;

    /// <summary>[audio thread] Runs the plugin on a block, with the device's MIDI and what the other plugins in
    /// <paramref name="plugins"/> sent in the block before (<see cref="SentMidi"/>), if it takes MIDI. Returns whether it
    /// ran: if not (it isn't processing), the outputs are silent.</summary>
    public bool ProcessBlock(in AudioBuffers buffers, PluginInstance[] plugins)
    {
        int frames = buffers.Frames;

        if (!processing || frames > MaxAudioBufferSize || inputBinding == null || outputBinding == null)
        {
            buffers.ClearOutputs();

            return false;
        }

        CurrentAudioBufferSize = (uint)frames;
        blockEventsDispatched = false;

        midiCount = 0;

        if (HasMidiInput)
        {
            AddMidi(buffers.Midi, frames);

            int fromDevice = midiCount;

            foreach (PluginInstance from in plugins)
            {
                if (from != this)
                    AddMidi(from.SentMidi, frames);
            }

            // The device's are in order, and each plugin's
            if (midiCount > fromDevice)
                SortByOffset(midi.AsSpan(0, midiCount));
        }

        midiNext = 0;
        eventCursor = 0;

        inputBinding.Bind(buffers, frames);
        outputBinding.Bind(buffers, frames);

        try
        {
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            inBlock = true;
            processor.PreProcess();
            processor.Process();
            processor.PostProcess();
            inBlock = false;
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

            if (allocated > 0)
            {
                if (allocatingBlocks == 0) firstAllocationFrame = framesSinceReset;

                allocatingBlocks++;
                allocatedBytes += allocated;
            }

            outputBinding.Finish(buffers, frames);
        }
        catch (Exception e)
        {
            inBlock = false;
            processFailure ??= e; // logged when the host stops; logging here would allocate on every block
            buffers.ClearOutputs();
        }

        // As in a DAW: every parameter's clock moves on by the block, so an unfinished ramp carries on into the next.
        var parameters = processor.Parameters;
        if (parameters != null)
            for (int i = 0; i < parameters.Count; i++)
                parameters[i].ResetParameterChange(frames);

        CurrentProjectSample += frames;
        framesSinceReset += frames;

        return true;
    }

    // As in the bridge: the events due by the current position are dispatched (MIDI at its own offsets), and the
    // segment ends where the next MIDI event is due, or at the block's end. Parameter edits all come in the first call.
    public int ProcessEvents()
    {
        if (!blockEventsDispatched)
        {
            blockEventsDispatched = true;
            DispatchParameterChanges();
        }

        int frames = (int)CurrentAudioBufferSize;

        while ((midiNext < midiCount) && (midi[midiNext].Offset <= eventCursor))
            DispatchMidi(midi[midiNext++]);

        eventCursor = (midiNext < midiCount) ? Math.Min(midi[midiNext].Offset, frames) : frames;

        return eventCursor;
    }

    public void ProcessAllEvents()
    {
        int frames = (int)CurrentAudioBufferSize;
        int next;

        do
        {
            next = ProcessEvents();
        }
        while (next < frames);
    }

    // A MIDI message as the plugin's events, as a DAW adapter passes them on: notes (a note on at velocity 0 is a note
    // off), poly pressure, and controllers mapped to parameters (AudioPluginBase.AddMidiControllerMapping).
    void DispatchMidi(in MidiEvent e)
    {
        int offset = e.Offset;

        switch (e.Command)
        {
            case 0x90 when e.Data2 > 0:
                processor.HandleNoteOn(e.Channel, e.Data1, e.Data2 / 127f, offset);
                break;
            case 0x90:
                processor.HandleNoteOff(e.Channel, e.Data1, 0, offset);
                break;
            case 0x80:
                processor.HandleNoteOff(e.Channel, e.Data1, e.Data2 / 127f, offset);
                break;
            case 0xA0:
                processor.HandlePolyPressure(e.Channel, e.Data1, e.Data2 / 127f, offset);
                break;
            case 0xB0:
                if (processor.GetParameterByMidiController(e.Data1) is { } mapped)
                {
                    double value = e.Data2 / 127.0;

                    processor.HandleParameterChange(mapped, value, offset);

                    ControllerChangedValue(mapped.ParameterIndex, value);
                }
                break;
        }
    }

    // Adds MIDI to the block's, up to the limit; offsets from another block are kept inside this one
    void AddMidi(ReadOnlySpan<MidiEvent> events, int frames)
    {
        int last = Math.Max(frames - 1, 0);

        foreach (MidiEvent e in events)
        {
            if (midiCount == MaxMidiEvents)
                return;

            midi[midiCount++] = (e.Offset <= last) ? e : new MidiEvent(last, e.Port, e.Status, e.Data1, e.Data2);
        }
    }

    // Stable (equal offsets keep their order), and the lists are short and mostly in order already
    static void SortByOffset(Span<MidiEvent> events)
    {
        for (int i = 1; i < events.Length; i++)
        {
            MidiEvent e = events[i];
            int j = i - 1;

            while ((j >= 0) && (events[j].Offset > e.Offset))
            {
                events[j + 1] = events[j];
                j--;
            }

            events[j + 1] = e;
        }
    }

    // ---- MIDI output (IAudioHost.Send*) -------------------------------------------------------------------------
    //
    // What the plugin sends during a block goes to the other plugins that take MIDI, in the next block (PluginMixer).
    // Sent outside a block, or past the limit, it's dropped. There's no MIDI output to devices yet.

    MidiEvent[] midiOut = new MidiEvent[MaxMidiEvents];
    MidiEvent[] midiSent = new MidiEvent[MaxMidiEvents];
    int midiOutCount, midiSentCount;
    volatile bool inBlock;
    long droppedMidiEvents;

    /// <summary>MIDI events the plugin sent that were dropped: past the limit of a block, or sent outside one.</summary>
    public long DroppedMidiEvents => Interlocked.Read(ref droppedMidiEvents);

    /// <summary>[audio thread] What the plugin sent in its last block, in order, for the other plugins.</summary>
    public ReadOnlySpan<MidiEvent> SentMidi => midiSent.AsSpan(0, midiSentCount);

    /// <summary>[audio thread] Makes what the plugin sent in its last block its <see cref="SentMidi"/>. Called for every
    /// plugin before any of them processes the next block.</summary>
    public void TakeSentMidi()
    {
        (midiOut, midiSent) = (midiSent, midiOut);

        midiSentCount = midiOutCount;
        midiOutCount = 0;

        SortByOffset(midiSent.AsSpan(0, midiSentCount));
    }

    // A note on at velocity 0 would be a note off
    public void SendNoteOn(int channel, int noteNumber, float velocity, int sampleOffset) =>
        SendMidi(0x90, channel, noteNumber, Math.Max(ToMidiValue(velocity), 1), sampleOffset);

    public void SendNoteOff(int channel, int noteNumber, float velocity, int sampleOffset) =>
        SendMidi(0x80, channel, noteNumber, ToMidiValue(velocity), sampleOffset);

    public void SendCC(int channel, int ccNumber, int ccValue, int sampleOffset) =>
        SendMidi(0xB0, channel, ccNumber, ccValue, sampleOffset);

    public void SendPolyPressure(int channel, int noteNumber, float pressure, int sampleOffset) =>
        SendMidi(0xA0, channel, noteNumber, ToMidiValue(pressure), sampleOffset);

    static int ToMidiValue(float value) => (int)MathF.Round(value * 127);

    // Channels are 0 to 15, as in the DAW adapters
    void SendMidi(int command, int channel, int data1, int data2, int sampleOffset)
    {
        if (!inBlock || (midiOutCount == MaxMidiEvents))
        {
            Interlocked.Increment(ref droppedMidiEvents);

            return;
        }

        int offset = Math.Clamp(sampleOffset, 0, Math.Max((int)CurrentAudioBufferSize - 1, 0));
        byte status = (byte)(command | (channel & 0x0F));

        midiOut[midiOutCount++] = new MidiEvent(offset, 0, status, (byte)Math.Clamp(data1, 0, 127), (byte)Math.Clamp(data2, 0, 127));
    }

    // ---- parameter edits (editor, any thread) -> processor (audio thread) ---------------------------------------
    //
    // Without a DAW there is no automation to record: an edit goes straight to the processor, as a change at the end
    // of the next block (the plugin ramps to it across the block, as with a DAW's echo of the edit). The latest value
    // per parameter wins. Lock-free and allocation-free: a value and a flag per parameter.

    volatile bool editsEnabled;
    double[] pendingValue = [];
    int[] pending = [];
    int anyPending;

    void PrepareParameters()
    {
        int count = processor.Parameters?.Count ?? 0;
        pendingValue = new double[count];
        pending = new int[count];
        controllerValue = new double[count];
        controllerChanged = new int[count];
    }

    public void BeginEdit(int parameter) { }

    public void PerformEdit(int parameter, double normalizedValue)
    {
        if (!editsEnabled || (uint)parameter >= (uint)pending.Length) return;

        Volatile.Write(ref pendingValue[parameter], normalizedValue);
        Volatile.Write(ref pending[parameter], 1);
        Volatile.Write(ref anyPending, 1);
    }

    public void EndEdit(int parameter) { }

    void DispatchParameterChanges()
    {
        if (Interlocked.Exchange(ref anyPending, 0) == 0) return;

        var parameters = processor.Parameters;
        int last = (int)CurrentAudioBufferSize - 1;

        for (int i = 0; i < pending.Length; i++)
        {
            if (Interlocked.Exchange(ref pending[i], 0) == 0) continue;
            processor.HandleParameterChange(parameters[i], Volatile.Read(ref pendingValue[i]), Math.Max(last, 0));
        }
    }

    // ---- values set by mapped MIDI controllers (audio thread) -> edit values (UI thread) ---------------------------
    //
    // A controller mapped to a parameter (AudioPluginBase.AddMidiControllerMapping) changes it on the audio thread. The
    // edit value, which the editor shows, follows at the host's next idle, as a DAW's automation would: set from the
    // host, not reported back as an edit. The latest value per parameter wins; a value and a flag per parameter.

    double[] controllerValue = [];
    int[] controllerChanged = [];
    int anyControllerChanged;

    void ControllerChangedValue(int parameter, double normalizedValue)
    {
        if ((uint)parameter >= (uint)controllerChanged.Length)
            return;

        Volatile.Write(ref controllerValue[parameter], normalizedValue);
        Volatile.Write(ref controllerChanged[parameter], 1);
        Volatile.Write(ref anyControllerChanged, 1);
    }

    /// <summary>[UI thread] Gives the edit values the values mapped MIDI controllers set since the last call.</summary>
    public void ApplyControllerValues()
    {
        if (Interlocked.Exchange(ref anyControllerChanged, 0) == 0)
            return;

        var parameters = processor.Parameters;

        for (int i = 0; i < controllerChanged.Length; i++)
        {
            if (Interlocked.Exchange(ref controllerChanged[i], 0) != 0)
                parameters[i].SetNormalizedValueFromHost(Volatile.Read(ref controllerValue[i]));
        }
    }

    // ---- IStandaloneHost (any thread) ---------------------------------------------------------------------------

    public void ShowAudioSettings()
    {
        AudioSettingsRequested?.Invoke();
    }

    // ---- IAudioHost: editor window services (any thread) --------------------------------------------------------
    //
    // The latest requests are kept for the host, which applies them on its UI thread.

    const int NoRequest = -1;
    int pendingCursorVisible = NoRequest, pendingFullscreen = NoRequest;
    volatile bool isEditorFullscreen;

    public bool IsEditorFullscreen
    {
        get => isEditorFullscreen;
        set => isEditorFullscreen = value;
    }

    public void SetEditorCursorVisible(bool visible)
    {
        Volatile.Write(ref pendingCursorVisible, visible ? 1 : 0);

        WindowRequested?.Invoke();
    }

    public void SetEditorFullscreen(bool fullscreen)
    {
        Volatile.Write(ref pendingFullscreen, fullscreen ? 1 : 0);

        WindowRequested?.Invoke();
    }

    /// <summary>The latest cursor request, once (null: none).</summary>
    public bool? TakeCursorRequest() => ToRequest(Interlocked.Exchange(ref pendingCursorVisible, NoRequest));

    /// <summary>The latest fullscreen request, which stays (null: none).</summary>
    public bool? FullscreenRequest => ToRequest(Volatile.Read(ref pendingFullscreen));

    /// <summary>The latest fullscreen request, once (null: none).</summary>
    public bool? TakeFullscreenRequest() => ToRequest(Interlocked.Exchange(ref pendingFullscreen, NoRequest));

    /// <summary>The editor closed: what it asked for is dropped.</summary>
    public void ClearWindowRequests()
    {
        Volatile.Write(ref pendingCursorVisible, NoRequest);
        Volatile.Write(ref pendingFullscreen, NoRequest);
        IsEditorFullscreen = false;
    }

    static bool? ToRequest(int pending) => pending == NoRequest ? null : pending != 0;
}
