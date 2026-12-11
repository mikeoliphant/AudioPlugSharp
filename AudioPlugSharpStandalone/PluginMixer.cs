using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AudioIOSharp;

namespace AudioPlugSharpStandalone;

/// <summary>
/// Runs any number of plugins on the device's audio: each gets the device's inputs and MIDI, and their outputs are summed.
/// The MIDI a plugin sends goes to every other plugin that takes MIDI, one block later.
/// Plugins are added and removed while it runs. One plugin alone plays straight on the device's buffers; several
/// each play on buffers of their own first.
/// </summary>
internal unsafe class PluginMixer : IDisposable
{
    // Guards everything but the audio thread's reading: preparing (the engine's threads), adding and removing.
    readonly object gate = new();

    // Replaced as a whole, never changed, so the audio thread always has a complete list.
    PluginInstance[] plugins = [];

    // What the stream runs at, while it runs.
    AudioFormat? format;

    // Odd while a block is processed.
    int blockState;

    // The time spent processing (Stopwatch ticks, never reset).
    long busyTicks;

    // Several plugins: the device's input pointers for a block, and the buffers each plugin writes its outputs to.
    nint[] inputs = [];
    nint[] outputs = [];
    int maxFrames;

    public double SampleRate { get; private set; } = ClockDriver.DefaultSampleRate;

    /// <summary>Whether any plugin processes.</summary>
    public bool IsProcessing
    {
        get
        {
            foreach (PluginInstance plugin in Volatile.Read(ref plugins))
                if (plugin.IsProcessing) return true;

            return false;
        }
    }

    /// <summary>The time spent processing so far (Stopwatch ticks).</summary>
    public long BusyTicks => Volatile.Read(ref busyTicks);

    /// <summary>What the plugins allocated on the audio thread since <see cref="ResetAllocatedBytes"/>.</summary>
    public long AllocatedBytes => Volatile.Read(ref plugins).Sum(p => p.AllocatedBytes);

    /// <summary>The plugins now in the mix.</summary>
    public IReadOnlyList<PluginInstance> Plugins => Volatile.Read(ref plugins);

    public void ResetAllocatedBytes()
    {
        foreach (PluginInstance plugin in Volatile.Read(ref plugins))
            plugin.ResetAllocatedBytes();
    }

    /// <summary>Adds a plugin, starting it first if the stream runs. If that throws, it isn't added.</summary>
    public void Add(PluginInstance plugin)
    {
        lock (gate)
        {
            if (format != null) plugin.StartProcessing(format);

            Interlocked.Exchange(ref plugins, [.. plugins, plugin]);
        }
    }

    /// <summary>Removes a plugin, and stops it once the audio thread is done with it.</summary>
    public void Remove(PluginInstance plugin)
    {
        lock (gate)
        {
            Interlocked.Exchange(ref plugins, plugins.Where(p => p != plugin).ToArray());

            // A block that started before that may still use it
            int block = Volatile.Read(ref blockState);

            if ((block & 1) != 0)
                SpinWait.SpinUntil(() => Volatile.Read(ref blockState) != block);

            plugin.StopProcessing();
        }
    }

    /// <summary>Starts the plugins at the device's format. Nothing processes meanwhile, and they're stopped.</summary>
    public void Start(AudioFormat newFormat)
    {
        lock (gate)
        {
            SampleRate = newFormat.SampleRate;

            FreeOutputs();

            maxFrames = Math.Max(newFormat.MaxFrames, 1);
            inputs = new nint[newFormat.Inputs.Count];
            outputs = new nint[newFormat.Outputs.Count];

            for (int c = 0; c < outputs.Length; c++)
                outputs[c] = (nint)NativeMemory.AllocZeroed((nuint)maxFrames, sizeof(float));

            foreach (PluginInstance plugin in plugins)
                plugin.StartProcessing(newFormat);

            format = newFormat;
        }
    }

    /// <summary>Stops the plugins. Returns whether they were started. Nothing processes meanwhile.</summary>
    public bool Stop()
    {
        lock (gate)
        {
            bool started = format != null;

            format = null;

            foreach (PluginInstance plugin in plugins)
                plugin.StopProcessing();

            return started;
        }
    }

    /// <summary>[audio thread] Runs the plugins on a block. Returns whether they ran: if not, the outputs are silent.</summary>
    public bool ProcessBlock(in AudioBuffers buffers)
    {
        long start = Stopwatch.GetTimestamp();

        Interlocked.Increment(ref blockState);

        try
        {
            return Process(buffers);
        }
        finally
        {
            Interlocked.Increment(ref blockState);

            Volatile.Write(ref busyTicks, busyTicks + Stopwatch.GetTimestamp() - start);
        }
    }

    bool Process(in AudioBuffers buffers)
    {
        PluginInstance[] current = Volatile.Read(ref plugins);

        // What each plugin sent in the block before goes to the others in this one, whatever order they run in
        foreach (PluginInstance plugin in current)
            plugin.TakeSentMidi();

        if (current.Length == 1)
            return current[0].ProcessBlock(buffers, current);

        buffers.ClearOutputs();

        if (current.Length == 0)
            return true;

        if ((buffers.Frames > maxFrames) || (buffers.InputCount != inputs.Length) || (buffers.OutputCount != outputs.Length))
            return false;

        for (int c = 0; c < inputs.Length; c++)
            inputs[c] = (nint)Unsafe.AsPointer(ref MemoryMarshal.GetReference(buffers.Input(c)));

        var own = new AudioBuffers(inputs, outputs, buffers.Frames, buffers.Skipped, buffers.Xruns, buffers.Midi);

        foreach (PluginInstance plugin in current)
        {
            plugin.ProcessBlock(own, current);

            for (int c = 0; c < outputs.Length; c++)
            {
                ReadOnlySpan<float> from = own.Output(c);
                Span<float> to = buffers.Output(c);

                for (int n = 0; n < to.Length; n++)
                    to[n] += from[n];
            }
        }

        return true;
    }

    void FreeOutputs()
    {
        foreach (nint output in outputs)
            NativeMemory.Free((void*)output);

        outputs = [];
    }

    public void Dispose()
    {
        FreeOutputs();
    }
}
