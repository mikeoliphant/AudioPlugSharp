using System.Runtime.InteropServices;
using AudioPlugSharp;
using AudioPlugSharpBridge.Interop;
using AudioPlugSharpUILayout;
using Abi = AudioPlugSharpBridge;

namespace AudioPlugSharpHosting;

/// <summary>
/// A native plugin as an AudioPlugSharp plugin: implements it on the ABI's plugin table.
///
/// Threads: the native plugin's main thread is the one that creates this, the host's UI thread. The standalone starts and
/// stops plugins on another one, so <see cref="Start"/> and <see cref="Stop"/> only note what's wanted, and the next
/// <see cref="EditorIdle"/> does it. Until then the plugin is silent.
/// </summary>
public unsafe class NativePlugin : AudioPluginBase, IDisposable
{
    const int MaxEvents = 4096;
    const int MaxOutputEvents = 1024;
    const uint GeneratedEditorMinWidth = 400;

    readonly string hostName;
    readonly GCHandle self;
    readonly nint nativeHost;
    readonly PluginApiVTable api;
    bool disposed;

    // For a plugin without an editor
    GeneratedEditor? generatedEditor;

    /// <summary>Loads a plugin from a .clap or .vst3 file: the one with <paramref name="id"/>, or the file's first.
    /// <paramref name="hostName"/> is what the plugin is told it runs in.</summary>
    public NativePlugin(string file, string? id = null, string hostName = "AudioPlugSharp")
    {
        this.hostName = hostName;

        nativeHost = HostingLibrary.CreateHost();
        self = GCHandle.Alloc(this);

        HostApiVTable hostApi = CreateHostApi();
        PluginApiVTable plugin = default;
        byte* error = stackalloc byte[512];

        new Span<byte>(error, 512).Clear();

        int result = HostingLibrary.CreatePlugin(nativeHost, Path.GetFullPath(file), id, &hostApi, &plugin, error, 512);

        if (result != AbiResult.Ok)
        {
            self.Free();
            HostingLibrary.DestroyHost(nativeHost);

            throw new InvalidOperationException(AbiUtf8.ReadFixed(error, 512));
        }

        api = plugin;

        PluginInfoNative infoNative;
        Check(api.GetInfo(api.Self, &infoNative), "GetInfo");
        Abi.PluginInfo info = AbiMarshal.FromNative(&infoNative);

        Company = info.Company;
        Website = info.Website;
        Contact = info.Contact;
        PluginName = info.Name;
        PluginCategory = info.Category;
        PluginVersion = info.Version;
        PluginID = info.ClapId;
        SampleFormatsSupported = EAudioBitsPerSample.Bits32;

        // The ABI doesn't say whether a plugin takes MIDI
        HasMidiInput = info.Category.Split('|').Contains("Instrument");

        InputPorts = CreatePorts(info.NumInputPorts, input: true);
        OutputPorts = CreatePorts(info.NumOutputPorts, input: false);

        inputBuffers = AllocateBuffers(InputPorts);
        outputBuffers = AllocateBuffers(OutputPorts);
        events = (Abi.AudioEvent*)NativeMemory.AllocZeroed(MaxEvents, (nuint)sizeof(Abi.AudioEvent));
        outputEvents = (Abi.AudioEvent*)NativeMemory.AllocZeroed(MaxOutputEvents, (nuint)sizeof(Abi.AudioEvent));
    }

    public void Dispose()
    {
        if (disposed) return;

        disposed = true;

        StopNative();
        api.Destroy(api.Self);
        HostingLibrary.DestroyHost(nativeHost);
        self.Free();

        NativeMemory.Free(inputBuffers);
        NativeMemory.Free(outputBuffers);
        NativeMemory.Free(events);
        NativeMemory.Free(outputEvents);
    }

    static void Check(int result, string member) => AbiResult.ThrowIfFailed(result, member);

    // AudioPlugSharp's ports are mono or stereo. The native side fills in for the channels a wider one has.
    AudioIOPort[] CreatePorts(uint count, bool input)
    {
        var ports = new AudioIOPort[count];

        for (uint i = 0; i < count; i++)
        {
            PortInfoNative native;
            Check(input ? api.GetInputPort(api.Self, i, &native) : api.GetOutputPort(api.Self, i, &native), "GetPort");
            Abi.PortInfo port = AbiMarshal.FromNative(&native);

            ports[i] = new FloatAudioIOPort(port.Name,
                port.NumChannels == 1 ? EAudioChannelConfiguration.Mono : EAudioChannelConfiguration.Stereo);
        }

        return ports;
    }

    static Abi.AudioPortBuffers* AllocateBuffers(AudioIOPort[] ports) =>
        (Abi.AudioPortBuffers*)NativeMemory.AllocZeroed((nuint)Math.Max(ports.Length, 1), (nuint)sizeof(Abi.AudioPortBuffers));

    // ---- parameters and state (UI thread) -----------------------------------------------------------------------

    public override void Initialize()
    {
        uint count;
        Check(api.GetParamCount(api.Self, &count), "GetParamCount");

        for (uint i = 0; i < count; i++)
        {
            ParamInfoNative native;
            Check(api.GetParamInfo(api.Self, i, &native), "GetParamInfo");

            AddParameter(new NativeParameter(this, AbiMarshal.FromNative(&native)));
        }

        base.Initialize();

        ReadParameterValues();

        HasUserInterface = ReadEditorInfo();

        if (!HasUserInterface && Parameters.Count > 0)
        {
            generatedEditor = new GeneratedEditor(Parameters, GeneratedEditorMinWidth, PluginName);
            HasUserInterface = true;
        }
    }

    void ReadParameterValues()
    {
        for (int i = 0; i < Parameters.Count; i++)
        {
            double value;

            if (api.GetParamNormalized(api.Self, (uint)i, &value) == AbiResult.Ok)
                Parameters[i].SetNormalizedValueFromHost(value);
        }
    }

    void ReadParameterNames()
    {
        for (int i = 0; i < Parameters.Count; i++)
        {
            ParamInfoNative native;

            if (api.GetParamInfo(api.Self, (uint)i, &native) != AbiResult.Ok) continue;

            Parameters[i].Name = AbiMarshal.FromNative(&native).Name;
            Parameters[i].OnPropertyChanged(nameof(AudioPluginParameter.Name));
            Parameters[i].OnPropertyChanged(nameof(AudioPluginParameter.DisplayValue));
        }
    }

    internal string FormatParameter(uint index, double normalized)
    {
        ParamTextNative text;

        return api.FormatParam(api.Self, index, normalized, &text) == AbiResult.Ok ? AbiMarshal.FromNative(&text).Text : "";
    }

    internal bool ParseParameter(uint index, string text, out double normalized)
    {
        double value = 0;
        byte parsed = 0;

        fixed (byte* utf8 = AbiUtf8.ToNullTerminated(text))
        {
            if (api.ParseParam == null || api.ParseParam(api.Self, index, utf8, &value, &parsed) != AbiResult.Ok)
                parsed = 0;
        }

        normalized = value;

        return parsed != 0;
    }

    /// <summary>The native plugin's state as it is.</summary>
    public override byte[] SaveState()
    {
        UpdateProcessing();

        uint size;

        if (api.SaveState(api.Self, null, 0, &size) != AbiResult.Ok) return [];

        var state = new byte[size];

        fixed (byte* data = state)
        {
            // An empty state has no buffer to give
            if (size > 0) Check(api.SaveState(api.Self, data, size, &size), "SaveState");
        }

        return state;
    }

    public override void RestoreState(byte[] stateData)
    {
        if (stateData == null || stateData.Length == 0) return;

        fixed (byte* data = stateData)
            Check(api.LoadState(api.Self, data, (uint)stateData.Length), "LoadState");

        ReadParameterValues();
    }

    // ---- starting and stopping ----------------------------------------------------------------------------------

    readonly object processingLock = new();
    int wantedVersion;       // changes with every Start, Stop and restart; under the lock
    bool wanted;
    double wantedSampleRate;
    uint wantedMaxFrames;

    int appliedVersion;      // UI thread
    bool nativeActive;

    // The audio thread enters a block, then looks at `ready`; the UI thread clears `ready`, then waits for the block's end
    int ready;
    int inBlock;

    public override void SetMaxAudioBufferSize(uint maxSamples, EAudioBitsPerSample bitsPerSample)
    {
        base.SetMaxAudioBufferSize(maxSamples, bitsPerSample);

        lock (processingLock)
        {
            wantedSampleRate = Host.SampleRate;
            wantedMaxFrames = maxSamples;
        }
    }

    public override void Start() => Want(true);

    public override void Stop() => Want(false);

    void Want(bool processing)
    {
        lock (processingLock)
        {
            wanted = processing;
            wantedVersion++;
            Interlocked.Exchange(ref ready, 0);
        }
    }

    // [UI thread] Sets the native plugin up as it's wanted now
    void UpdateProcessing()
    {
        int version;
        bool start;
        double sampleRate;
        uint maxFrames;

        lock (processingLock)
        {
            version = wantedVersion;
            start = wanted;
            sampleRate = wantedSampleRate;
            maxFrames = wantedMaxFrames;
        }

        if (version == appliedVersion) return;

        appliedVersion = version;

        StopNative();

        if (!start) return;

        int result = api.SetupProcessing(api.Self, sampleRate, maxFrames, Abi.SampleFormat.Float32);

        if (result == AbiResult.Ok) result = api.SetActive(api.Self, 1);

        if (result != AbiResult.Ok)
        {
            Logger.Log($"{PluginName} could not start processing ({result})");

            return;
        }

        nativeActive = true;

        uint latency = 0;

        if (api.GetLatency != null && api.GetLatency(api.Self, &latency) == AbiResult.Ok) LatencySamples = latency;

        Logger.Log($"{PluginName} started: {sampleRate} Hz, up to {maxFrames} frames, latency {latency}");

        lock (processingLock)
        {
            // Unless something else is wanted by now: the next idle sees to that
            if (version == wantedVersion) Interlocked.Exchange(ref ready, 1);
        }
    }

    void StopNative()
    {
        Interlocked.Exchange(ref ready, 0);

        var spin = new SpinWait();

        while (Volatile.Read(ref inBlock) != 0) spin.SpinOnce();

        if (!nativeActive) return;

        nativeActive = false;
        api.SetActive(api.Self, 0);
    }

    // ---- audio thread -------------------------------------------------------------------------------------------

    readonly Abi.AudioPortBuffers* inputBuffers;
    readonly Abi.AudioPortBuffers* outputBuffers;
    readonly Abi.AudioEvent* events;
    readonly Abi.AudioEvent* outputEvents;
    int numEvents;

    public override void HandleParameterChange(AudioPluginParameter parameter, double newNormalizedValue, int sampleOffset) =>
        AddEvent(Abi.AudioEventType.ParamChange, parameter.ParameterIndex, 0, newNormalizedValue, sampleOffset);

    public override void HandleNoteOn(int channel, int noteNumber, float velocity, int sampleOffset) =>
        AddEvent(Abi.AudioEventType.NoteOn, noteNumber, channel, velocity, sampleOffset);

    public override void HandleNoteOff(int channel, int noteNumber, float velocity, int sampleOffset) =>
        AddEvent(Abi.AudioEventType.NoteOff, noteNumber, channel, velocity, sampleOffset);

    public override void HandlePolyPressure(int channel, int noteNumber, float pressure, int sampleOffset) =>
        AddEvent(Abi.AudioEventType.PolyPressure, noteNumber, channel, pressure, sampleOffset);

    // In order of their offsets, as the ABI wants them: the host gives parameter changes, at the block's end, first
    void AddEvent(Abi.AudioEventType type, int index, int channel, double value, int sampleOffset)
    {
        if (numEvents == MaxEvents) return;

        int at = numEvents++;

        for (; at > 0 && events[at - 1].SampleOffset > (uint)sampleOffset; at--)
            events[at] = events[at - 1];

        events[at] = new Abi.AudioEvent
        {
            Type = type,
            SampleOffset = (uint)sampleOffset,
            Index = (uint)index,
            Channel = channel,
            Value = value,
        };
    }

    public override void Process()
    {
        Interlocked.Exchange(ref inBlock, 1);

        // Not ready: the host keeps its parameter changes for a later block
        if (Volatile.Read(ref ready) == 0 || !ProcessNative())
            ClearOutputs();

        Volatile.Write(ref inBlock, 0);
    }

    bool ProcessNative()
    {
        Host.ProcessAllEvents();

        // SetParameterValues' changes come before Process, so they can be from an earlier, longer block
        for (int i = numEvents - 1; i >= 0 && events[i].SampleOffset >= Host.CurrentAudioBufferSize; i--)
            events[i].SampleOffset = Host.CurrentAudioBufferSize - 1;

        SetBuffers(InputPorts, inputBuffers);
        SetBuffers(OutputPorts, outputBuffers);

        var data = new Abi.ProcessData
        {
            Inputs = inputBuffers,
            Outputs = outputBuffers,
            Events = events,
            OutputEvents = outputEvents,
            NumInputPorts = (uint)InputPorts.Length,
            NumOutputPorts = (uint)OutputPorts.Length,
            NumFrames = Host.CurrentAudioBufferSize,
            SampleFormat = Abi.SampleFormat.Float32,
            NumEvents = (uint)numEvents,
            OutputEventCapacity = MaxOutputEvents,
            TransportFlags = Host.IsPlaying ? Abi.TransportFlags.Playing : Abi.TransportFlags.None,
            ProjectSample = Host.CurrentProjectSample,
            Tempo = Host.BPM,
        };

        bool processed = api.Process(api.Self, &data) == AbiResult.Ok;

        numEvents = 0;

        for (uint i = 0; i < data.NumOutputEvents; i++)
            SendEvent(outputEvents[i]);

        return processed;
    }

    static void SetBuffers(AudioIOPort[] ports, Abi.AudioPortBuffers* buffers)
    {
        for (int i = 0; i < ports.Length; i++)
        {
            buffers[i].Channels = (void**)ports[i].GetAudioBufferPtrs();
            buffers[i].NumChannels = ports[i].NumChannels;
        }
    }

    void SendEvent(in Abi.AudioEvent e)
    {
        int offset = (int)e.SampleOffset;

        switch (e.Type)
        {
            case Abi.AudioEventType.NoteOn:
                Host.SendNoteOn(e.Channel, (int)e.Index, (float)e.Value, offset);
                break;
            case Abi.AudioEventType.NoteOff:
                Host.SendNoteOff(e.Channel, (int)e.Index, (float)e.Value, offset);
                break;
            case Abi.AudioEventType.PolyPressure:
                Host.SendPolyPressure(e.Channel, (int)e.Index, (float)e.Value, offset);
                break;
            case Abi.AudioEventType.ControlChange:
                Host.SendCC(e.Channel, (int)e.Index, (int)e.Value, offset);
                break;
        }
    }

    void ClearOutputs()
    {
        foreach (AudioIOPort port in OutputPorts)
        {
            var channels = (float**)port.GetAudioBufferPtrs();

            for (int c = 0; c < port.NumChannels; c++)
                new Span<float>(channels[c], (int)Host.CurrentAudioBufferSize).Clear();
        }
    }

    // ---- the editor (UI thread) ---------------------------------------------------------------------------------
    //
    // The native plugin puts a window of its own in the one it's given, which takes the input directly.

    Abi.EditorInfo editorInfo;
    bool editorOpen;

    // Whether there is an editor
    bool ReadEditorInfo()
    {
        Abi.EditorInfo info;

        if (api.GetEditorInfo == null || api.GetEditorInfo(api.Self, &info) != AbiResult.Ok) return false;

        editorInfo = info;

        return (info.Flags & Abi.EditorFlags.HasEditor) != 0;
    }

    public override uint EditorWidth
    {
        get => generatedEditor?.EditorWidth ?? editorInfo.Width;
        protected set { } // the base class's default
    }

    public override uint EditorHeight
    {
        get => generatedEditor?.EditorHeight ?? editorInfo.Height;
        protected set { }
    }

    public override bool CanResizeEditor =>
        generatedEditor?.CanResizeEditor ?? (editorInfo.Flags & Abi.EditorFlags.Resizable) != 0;

    public override bool IsEditorWindowTypeSupported(EditorWindowType windowType) =>
        generatedEditor?.IsEditorWindowTypeSupported(windowType) ?? (editorInfo.WindowTypes & (1u << (int)windowType)) != 0;

    public override double GetEditorScale(double scale)
    {
        if (generatedEditor != null) return generatedEditor.GetEditorScale(scale);

        double result = scale;

        if (api.GetEditorScale != null) api.GetEditorScale(api.Self, scale, &result);

        ReadEditorInfo(); // the size can depend on it

        return result;
    }

    public override void SetEditorScale(double scale)
    {
        if (generatedEditor != null)
        {
            generatedEditor.SetEditorScale(scale);

            return;
        }

        if (api.SetEditorScale != null) api.SetEditorScale(api.Self, scale);

        ReadEditorInfo();
    }

    public override bool SetEditorSize(uint width, uint height)
    {
        if (generatedEditor != null) return generatedEditor.SetEditorSize(width, height);

        byte accepted = 0;

        if (api.SetEditorSize != null) api.SetEditorSize(api.Self, width, height, &accepted);

        ReadEditorInfo();

        return accepted != 0;
    }

    public override void OpenEditor(IntPtr window, EditorWindowType windowType, double scale)
    {
        if (generatedEditor != null)
            generatedEditor.OpenEditor(window, windowType, scale);
        else
            Check(api.OpenEditor(api.Self, window, (Abi.EditorWindowType)windowType, scale), "OpenEditor");

        editorOpen = true;
        ReadEditorInfo();
    }

    /// <summary>Also the native plugin's main-thread work: the standalone always has an editor open.</summary>
    public override void EditorIdle(double secondsElapsed)
    {
        UpdateProcessing();

        HostingLibrary.RunMainThread(nativeHost);

        if (editorOpen) generatedEditor?.EditorIdle(secondsElapsed);
    }

    public override bool EditorInput(in EditorInputEvent inputEvent) => generatedEditor?.EditorInput(inputEvent) ?? false;

    public override void CloseEditor()
    {
        if (!editorOpen) return;

        editorOpen = false;

        if (generatedEditor != null)
            generatedEditor.CloseEditor();
        else
            api.CloseEditor(api.Self);
    }

    // ---- the host the native plugin sees ------------------------------------------------------------------------

    HostApiVTable CreateHostApi() => new()
    {
        StructSize = (uint)sizeof(HostApiVTable),
        AbiVersion = AbiInfo.Version,
        Ctx = (void*)GCHandle.ToIntPtr(self),
        GetInfo = &HostGetInfo,
        Log = &HostLog,
        BeginEdit = &HostBeginEdit,
        PerformEdit = &HostPerformEdit,
        EndEdit = &HostEndEdit,
        LatencyChanged = &HostLatencyChanged,
        ParametersChanged = &HostParametersChanged,
        StateChanged = &HostStateChanged,
        RequestRestart = &HostRequestRestart,
    };

    static NativePlugin From(void* context) => (NativePlugin)GCHandle.FromIntPtr((nint)context).Target!;

    // No exception may leave these
    static int Guard(void* context, Action<NativePlugin> action)
    {
        try
        {
            action(From(context));

            return AbiResult.Ok;
        }
        catch (Exception e)
        {
            Logger.Log("Host callback failed: " + e);

            return AbiResult.Exception;
        }
    }

    [UnmanagedCallersOnly]
    static int HostGetInfo(void* context, HostInfoNative* info) =>
        Guard(context, plugin => AbiMarshal.ToNative(new Abi.HostInfo { Name = plugin.hostName }, info));

    [UnmanagedCallersOnly]
    static int HostLog(void* context, Abi.LogLevel level, byte* message)
    {
        string text = AbiUtf8.FromNative(message);

        return Guard(context, plugin => Logger.Log($"{plugin.PluginName ?? "Plugin"}: {text}"));
    }

    [UnmanagedCallersOnly]
    static int HostBeginEdit(void* context, uint index) => AbiResult.Ok;

    // An edit in the plugin's own editor. The plugin has the value already: only the parameter here follows.
    [UnmanagedCallersOnly]
    static int HostPerformEdit(void* context, uint index, double normalized) =>
        Guard(context, plugin => plugin.Parameters[(int)index].SetNormalizedValueFromHost(normalized));

    [UnmanagedCallersOnly]
    static int HostEndEdit(void* context, uint index) => AbiResult.Ok;

    // The plugin's processing has the values already, as with its edits
    [UnmanagedCallersOnly]
    static int HostParametersChanged(void* context, Abi.ParamChanges changes) => Guard(context, plugin =>
    {
        if (plugin.Parameters == null) return; // not read yet

        if ((changes & Abi.ParamChanges.Text) != 0) plugin.ReadParameterNames();
        if ((changes & Abi.ParamChanges.Values) != 0) plugin.ReadParameterValues();

        plugin.Host?.ParametersChanged((ParameterChanges)(uint)changes);
    });

    [UnmanagedCallersOnly]
    static int HostStateChanged(void* context) => Guard(context, plugin => plugin.Host?.StateChanged());

    [UnmanagedCallersOnly]
    static int HostLatencyChanged(void* context) => Guard(context, plugin => plugin.Restart());

    [UnmanagedCallersOnly]
    static int HostRequestRestart(void* context) => Guard(context, plugin => plugin.Restart());

    // The next idle does it
    void Restart()
    {
        lock (processingLock)
            wantedVersion++;
    }
}
