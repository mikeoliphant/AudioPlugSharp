using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Xml.Serialization;

namespace AudioPlugSharp
{
    public class AudioPluginBase : IAudioPlugin, IAudioPluginProcessor, IAudioPluginEditor
    {
        //
        // IAudioPlugin Properties
        //

        public string Company { get; protected set; }
        public string Website { get; protected set; }
        public string Contact { get; protected set; }
        public string PluginName { get; protected set; }
        public string PluginCategory { get; protected set; }
        public string PluginVersion { get; protected set; }

        /// <summary>
        /// The plugin's unique ID, for example "com.mycompany.myplugin" (up to 127 bytes of UTF-8). Projects find the
        /// plugin by it: pick it once and never change it, even if the plugin's name changes.
        /// </summary>
        public string PluginID { get; protected set; }

        /// <summary>
        /// For a plugin released with AudioPlugSharp before 0.8.0: the number that was its PluginID, so that projects
        /// still find it. Without a PluginID, its CLAP ID comes from the number too, as in the 0.8.0 previews; setting
        /// PluginID as well changes the CLAP ID (not the VST3 one).
        /// </summary>
        public ulong LegacyPluginID { get; protected set; }

        public bool CacheLoadContext { get; protected set; } = false;

        public IAudioHost Host { get; set; }

        public IAudioPluginProcessor Processor { get { return this; } }
        public IAudioPluginEditor Editor { get { return this; } }


        //
        // IAudioPluginProcessor Properties
        //

        public AudioIOPort[] InputPorts { get; protected set; }
        public AudioIOPort[] OutputPorts { get; protected set; }
        public EAudioBitsPerSample SampleFormatsSupported { get; protected set; }
        public IReadOnlyList<AudioPluginParameter> Parameters { get; private set; }

        /// <summary>
        /// Whether the plugin takes MIDI input (notes, poly pressure, mapped controllers). False by default: set it in
        /// the constructor to get HandleNoteOn and the others called.
        /// </summary>
        public bool HasMidiInput { get; protected set; }

        /// <summary>
        /// The plugin's latency in samples, which DAWs compensate for (0 by default). Set it in InitializeProcessing (the
        /// sample rate is known there), or later when it changes: the DAW then restarts the plugin's processing, so don't
        /// set it from Process. Set outside the UI thread, the DAW hears of it from the next editor frame or restart.
        /// </summary>
        public uint LatencySamples
        {
            get { return latencySamples; }

            protected set
            {
                if (value == latencySamples)
                    return;

                latencySamples = value;

                Host?.LatencyChanged();
            }
        }

        volatile uint latencySamples;

        List<AudioPluginParameter> parameterList = new List<AudioPluginParameter>();
        Dictionary<string, AudioPluginParameter> parameterDict = new Dictionary<string, AudioPluginParameter>();
        Dictionary<uint, AudioPluginParameter> parameterCCDict = new Dictionary<uint, AudioPluginParameter>();

        public AudioPluginSaveState SaveStateData { get; protected set; }

        //
        // IAudioPluginEditor Properties
        //

        public bool HasUserInterface { get; protected set; }
        public virtual uint EditorWidth { get; protected set; }
        public virtual uint EditorHeight { get; protected set; }
        /// <summary>Whether the host may resize the editor: true by default (AudioPlugSharp's editors follow the size
        /// they're given). Override it to return false for an editor that only works at its own size.</summary>
        public virtual bool CanResizeEditor => true;

        public AudioPluginBase()
        {
            SaveStateData = new AudioPluginSaveState();

            InputPorts = new AudioIOPort<double>[0];
            OutputPorts = new AudioIOPort<double>[0];

            SampleFormatsSupported = EAudioBitsPerSample.Bits32 | EAudioBitsPerSample.Bits64;

            HasUserInterface = false;
            EditorWidth = 400;
            EditorHeight = 200;
        }

        //
        // IAudioPluginProcessor Methods
        //

        public virtual void Initialize()
        {
            Logger.Log("Initializing processor");            

            Parameters = parameterList.AsReadOnly();
        }

        public void AddParameter(AudioPluginParameter parameter)
        {
            if (IsBypass(parameter) && parameterList.Exists(IsBypass))
                throw new InvalidOperationException($"{parameter.ID} can't be a bypass parameter: the plugin already has one");

            parameter.Editor = this;
            parameter.ParameterIndex = parameterList.Count;

            parameterList.Add(parameter);
            parameterDict[parameter.ID] = parameter;

            parameter.ProcessValue = parameter.DefaultValue;
            parameter.SetEditValue(parameter.DefaultValue, reportToHost: false); // not an edit
        }

        /// <summary>
        /// Sets parameter values that aren't the user's edits, such as a preset's: <paramref name="setValues"/> sets the
        /// EditValue of any parameters, as usual. The host gets no edits, which it could record as automation, but is told
        /// once that values changed. Processing gets the new values with the next block, through HandleParameterChange.
        /// Call it on the UI thread.
        /// </summary>
        public void SetParameterValues(Action setValues)
        {
            // Inside another call, which tells the host
            if (settingValues)
            {
                setValues();

                return;
            }

            settingValues = true;
            valuesChanged = false;

            try
            {
                setValues();
            }
            finally
            {
                settingValues = false;

                // Also after an exception: some values may have changed
                if (valuesChanged)
                {
                    Volatile.Write(ref valuesToProcess, 1);

                    Host?.ParametersChanged(ParameterChanges.Values);
                }
            }
        }

        bool settingValues;     // UI thread
        bool valuesChanged;
        int valuesToProcess;    // Whether any parameter has a value that processing doesn't have yet

        // Whether a parameter's new value is part of SetParameterValues, and not an edit
        internal bool TakeSetValue(AudioPluginParameter parameter)
        {
            if (!settingValues)
                return false;

            parameter.EditValueToProcess = true;
            valuesChanged = true;

            return true;
        }

        // [audio thread] At the block's end, so that the values ramp there across the block
        void ProcessSetValues()
        {
            if ((Volatile.Read(ref valuesToProcess) == 0) || (Interlocked.Exchange(ref valuesToProcess, 0) == 0))
                return;

            int lastSample = Math.Max((int)Host.CurrentAudioBufferSize - 1, 0);

            for (int i = 0; i < Parameters.Count; i++)
            {
                AudioPluginParameter parameter = Parameters[i];

                if (!parameter.EditValueToProcess)
                    continue;

                parameter.EditValueToProcess = false;

                HandleParameterChange(parameter, parameter.NormalizedEditValue, lastSample);
            }
        }

        static bool IsBypass(AudioPluginParameter parameter)
        {
            return (parameter is BoolParameter { IsBypass: true });
        }

        public AudioPluginParameter GetParameter(string paramID)
        {
            return parameterDict[paramID];
        }

        /// <summary>
        /// Maps a MIDI controller to a parameter. The plugin must take MIDI input (HasMidiInput, set in the constructor):
        /// otherwise the mapping would never be used, and this throws.
        /// </summary>
        public void AddMidiControllerMapping(AudioPluginParameter parameter, uint ccNumber)
        {
            if (!HasMidiInput)
                throw new InvalidOperationException($"MIDI controller {ccNumber} can't be mapped to {parameter?.ID}: the plugin doesn't take MIDI input (set HasMidiInput = true in its constructor)");

            parameterCCDict[ccNumber] = parameter;
        }

        public AudioPluginParameter GetParameterByMidiController(uint ccNumber)
        {
            if (!parameterCCDict.ContainsKey(ccNumber))
                return null;

            return parameterCCDict[ccNumber];
        }


        public virtual byte[] SaveState()
        {
            SaveStateData.SaveParameterValues(Parameters);

            SaveStateData.EditorWidth = EditorWidth;
            SaveStateData.EditorHeight = EditorHeight;

            XmlSerializer serializer = new XmlSerializer(SaveStateData.GetType());

            try
            {
                using (MemoryStream memoryStream = new MemoryStream())
                {
                    serializer.Serialize(memoryStream, SaveStateData);

                    return memoryStream.ToArray();
                }
            }
            catch (Exception ex)
            {
                Logger.Log("Save state serialization failed with: " + ex.ToString());
            }

            return null;
        }

        public virtual void RestoreState(byte[] stateData)
        {
            if (stateData != null)
            {
                XmlSerializer serializer = new XmlSerializer(SaveStateData.GetType());

                try
                {
                    using (MemoryStream memoryStream = new MemoryStream(stateData))
                    {
                        SaveStateData = serializer.Deserialize(memoryStream) as AudioPluginSaveState;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log("Save state deserialization failed with: " + ex.ToString());
                }

                SaveStateData.RestoreParameterValues(Parameters);

                EditorWidth = SaveStateData.EditorWidth;
                EditorHeight = SaveStateData.EditorHeight;
            }
        }

        public virtual void InitializeProcessing()
        {
            Logger.Log("Initialize Processing");
        }

        public virtual void Start()
        {
            Logger.Log("Start Processor");
        }

        public virtual void Stop()
        {
            Logger.Log("Stop Processor");
        }

        public virtual void HandleParameterChange(AudioPluginParameter parameter, double newNormalizedValue, int sampleOffset)
        {
            parameter.AddParameterChangePoint(newNormalizedValue, sampleOffset);
        }

        public virtual void HandleNoteOn(int channel, int noteNumber, float velocity, int sampleOffset)
        {
        }

        public virtual void HandleNoteOff(int channel, int noteNumber, float velocity, int sampleOffset)
        {
        }

        public virtual void HandlePolyPressure(int channel, int noteNumber, float pressure, int sampleOffset)
        {
        }

        public virtual void SetMaxAudioBufferSize(uint maxSamples, EAudioBitsPerSample bitsPerSample)
        {
            foreach (AudioIOPort port in InputPorts)
            {
                port.SetMaxSize(maxSamples, bitsPerSample);
            }

            foreach (AudioIOPort port in OutputPorts)
            {
                port.SetMaxSize(maxSamples, bitsPerSample);
            }
        }

        public virtual void PreProcess()
        {
            ProcessSetValues();

            foreach (AudioIOPort input in InputPorts)
            {
                input.ReadData();
            }
        }

        public virtual void Process()
        {
        }

        public virtual void PostProcess()
        {
            foreach (AudioIOPort output in OutputPorts)
            {
                output.WriteData();
            }
        }


        //
        // IAudioPluginEditor Methods
        //

        // No editor by default: editors come from a base class such as AudioPluginUILayout, or from overriding
        // these.

        public virtual bool IsEditorWindowTypeSupported(EditorWindowType windowType)
        {
            return false;
        }

        public virtual void OpenEditor(IntPtr window, EditorWindowType windowType, double scale)
        {
            throw new NotSupportedException("This plugin has no editor");
        }

        public virtual void EditorIdle(double secondsElapsed)
        {
        }

        public virtual bool EditorInput(in EditorInputEvent inputEvent)
        {
            return false;
        }

        public virtual bool SetEditorSize(uint width, uint height)
        {
            if (!CanResizeEditor)
                return (width == EditorWidth) && (height == EditorHeight);

            EditorWidth = width;
            EditorHeight = height;

            return true;
        }

        public virtual void SetEditorScale(double scale)
        {
        }

        public virtual double GetEditorScale(double scale)
        {
            return scale;
        }

        public virtual void CloseEditor()
        {
        }

        /// <summary>
        /// Window pixels for a size in logical units at a UI scale (at least 1).
        /// </summary>
        public static int ToWindowPixels(uint units, double scale)
        {
            return Math.Max(1, (int)Math.Round(units * ((scale > 0) ? scale : 1.0)));
        }
    }
}
