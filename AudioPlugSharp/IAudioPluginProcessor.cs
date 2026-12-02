using System;
using System.Collections.Generic;
using System.Text;

namespace AudioPlugSharp
{
    public interface IAudioPluginProcessor
    {
        AudioIOPort[] InputPorts { get; }
        AudioIOPort[] OutputPorts { get; }
        EAudioBitsPerSample SampleFormatsSupported { get; }
        IReadOnlyList<AudioPluginParameter> Parameters { get; }

        /// <summary>
        /// Whether the plugin takes MIDI input: notes, poly pressure and controllers mapped to parameters
        /// (AddMidiControllerMapping). Without it, hosts don't pass MIDI on, and the standalone host opens no MIDI
        /// inputs.
        /// </summary>
        bool HasMidiInput { get; }

        /// <summary>The plugin's latency in samples, which DAWs compensate for (0: none).</summary>
        uint LatencySamples { get; }

        void Initialize();
        void AddParameter(AudioPluginParameter parameter);
        AudioPluginParameter GetParameter(string paramID);
        AudioPluginParameter GetParameterByMidiController(uint ccNumber);
        byte[] SaveState();
        void RestoreState(byte[] stateData);

        void InitializeProcessing();

        void Start();
        void Stop();

        [Realtime]
        void HandleParameterChange(AudioPluginParameter parameter, double newNormalizedValue, int sampleOffset);
        [Realtime]
        void HandleNoteOn(int channel, int noteNumber, float velocity, int sampleOffset);
        [Realtime]
        void HandleNoteOff(int channel, int noteNumber, float velocity, int sampleOffset);
        [Realtime]
        void HandlePolyPressure(int channel, int noteNumber, float pressure, int sampleOffset);

        void SetMaxAudioBufferSize(uint maxSamples, EAudioBitsPerSample bitsPerSample);
        [Realtime]
        void PreProcess();
        [Realtime]
        void Process();
        [Realtime]
        void PostProcess();
    }
}
