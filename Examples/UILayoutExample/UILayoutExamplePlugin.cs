using System;
using System.Threading;
using AudioPlugSharp;
using AudioPlugSharpUILayout;
using UILayout;

namespace UILayoutExample
{
    /// <summary>
    /// Gain and mute, mono in and stereo out, with an embedded UILayout editor showing AudioPlugSharpUILayout's
    /// parameter controls: the gain as a knob, a vertical slider and a horizontal slider, the mute as a switch (each
    /// sends edit gestures to the host, pops its value in while it changes, and follows the parameter's edit value, so
    /// the gain controls follow each other and host automation), and an output level meter fed from the audio thread.
    /// Its header's icon is an image of its own (Images/Wave.svg), in one set of sheets with UILayout's and
    /// AudioPlugSharpUILayout's images (see the project file and CreateEditorLayout).
    /// </summary>
    public class UILayoutExamplePlugin : AudioPluginUILayout
    {
        FloatAudioIOPort input;
        FloatAudioIOPort output;
        AudioPluginParameter gain;
        BoolParameter mute;

        // Output peak, written by the audio thread (as float bits) and read by the editor
        int peakBits;

        ParameterControl[] controls;
        LevelMeter meter;

        public UILayoutExamplePlugin()
        {
            Company = "AudioPlugSharp";
            Website = "github.com/mikeoliphant/AudioPlugSharp";
            Contact = "";
            PluginName = "UILayout Gain";
            PluginCategory = "Fx";
            PluginVersion = "1.0.0";

            // Unique 64bit ID for the plugin
            PluginID = 0x4A1D3C2B9E8F7061;

            // For the MIDI volume mapping (Initialize)
            HasMidiInput = true;

            SampleFormatsSupported = EAudioBitsPerSample.Bits32;

            EditorWidth = 320;
            EditorHeight = 214;
        }

        public override void Initialize()
        {
            base.Initialize();

            InputPorts = new AudioIOPort[] { input = new FloatAudioIOPort("Mono Input", EAudioChannelConfiguration.Mono) };
            OutputPorts = new AudioIOPort[] { output = new FloatAudioIOPort("Stereo Output", EAudioChannelConfiguration.Stereo) };

            AddParameter(gain = new DecibelParameter
            {
                ID = "gain",
                Name = "Gain",
                MaxValue = 12,
                ValueFormat = "{0:0.0}dB",
            });

            // On or off (hosts show it as Off and On)
            AddParameter(mute = new BoolParameter
            {
                ID = "mute",
                Name = "Mute",
            });

            // MIDI volume (CC 7) controls the gain
            AddMidiControllerMapping(gain, 7);
        }

        // ---- audio thread ----

        public override void Process()
        {
            base.Process();

            // Sample-accurate gain: ramp between the host's change points (one value per block would step at every
            // block boundary while the control moves - audible as crackle)
            ReadOnlySpan<float> inSamples = input.GetAudioBuffer(0);
            Span<float> outLeft = output.GetAudioBuffer(0);
            Span<float> outRight = output.GetAudioBuffer(1);

            float linearGain = (float)AudioPluginParameter.DBToLinear(gain.ProcessValue);
            float muteGain = mute.IsOn ? 0 : 1;
            float peak = 0;

            int currentSample = 0;
            int nextSample;

            do
            {
                nextSample = Host.ProcessEvents();

                bool ramp = gain.NeedInterpolationUpdate;

                for (int i = currentSample; i < nextSample; i++)
                {
                    if (ramp)
                        linearGain = (float)AudioPluginParameter.DBToLinear(gain.GetInterpolatedProcessValue(i));

                    float sample = inSamples[i] * linearGain * muteGain;

                    // The same on both sides
                    outLeft[i] = sample;
                    outRight[i] = sample;

                    peak = Math.Max(peak, Math.Abs(sample));
                }

                currentSample = nextSample;
            }
            while (nextSample < inSamples.Length);

            // Keep the highest peak until the editor takes it
            int bits = BitConverter.SingleToInt32Bits(peak);
            int seen;

            while ((peak > BitConverter.Int32BitsToSingle(seen = Volatile.Read(ref peakBits))) &&
                (Interlocked.CompareExchange(ref peakBits, bits, seen) != seen))
            {
            }
        }

        // ---- editor (UI thread) ----

        // The combined sheets embedded in this assembly (ImageSheetIncludeReferences in the project file): UILayout's
        // and AudioPlugSharpUILayout's images, and this plugin's own
        protected override MonoGameLayout CreateEditorLayout()
        {
            return new MonoGameLayout { ImageAssembly = typeof(UILayoutExamplePlugin).Assembly };
        }

        protected override UIElement CreateEditorUI()
        {
            // Colors from the layout's theme, as the AudioPlugSharpUILayout controls take theirs
            UITheme theme = Layout.Current.Theme;

            VerticalStack root = new VerticalStack
            {
                HorizontalAlignment = EHorizontalAlignment.Stretch,
                VerticalAlignment = EVerticalAlignment.Stretch,
                BackgroundColor = theme.Background,
                Padding = new LayoutPadding(16),
                ChildSpacing = 12,
            };

            // A header: the plugin's own icon (tinted in the accent color) and its name
            HorizontalStack header = new HorizontalStack
            {
                HorizontalAlignment = EHorizontalAlignment.Stretch,
                ChildSpacing = 8,
            };
            root.Children.Add(header);

            header.Children.Add(new ImageElement(Layout.Current.GetImage("UILayoutExample.Wave"))
            {
                VerticalAlignment = EVerticalAlignment.Center,
                Color = theme.Accent,
            });

            header.Children.Add(new TextBlock(PluginName)
            {
                VerticalAlignment = EVerticalAlignment.Center,
                TextColor = theme.Text,
            });

            // The gain as a named knob and an unnamed vertical slider, the mute as a named switch
            HorizontalStack top = new HorizontalStack
            {
                HorizontalAlignment = EHorizontalAlignment.Stretch,
                ChildSpacing = 24,
            };
            root.Children.Add(top);

            ParameterControl gainKnob = ParameterControl.Knob(gain);
            ParameterControl gainFader = ParameterControl.Slider(gain, vertical: true);
            ParameterControl muteSwitch = ParameterControl.Switch(mute);
            gainFader.ShowName = false;

            top.Children.Add(gainKnob);
            top.Children.Add(gainFader);
            top.Children.Add(muteSwitch);

            // The gain again as a horizontal slider across the editor
            ParameterControl gainSlider = ParameterControl.Slider(gain);
            gainSlider.ShowName = false;
            root.Children.Add(gainSlider);

            controls = new ParameterControl[] { gainKnob, gainFader, muteSwitch, gainSlider };

            root.Children.Add(meter = new LevelMeter
            {
                HorizontalAlignment = EHorizontalAlignment.Stretch,
                DesiredHeight = 16,
            });

            SyncControls();

            return root;
        }

        protected override void EditorUpdate(float secondsElapsed)
        {
            SyncControls();

            float peak = BitConverter.Int32BitsToSingle(Interlocked.Exchange(ref peakBits, 0));

            // Rise immediately, fall with a quarter-second time constant
            if (meter != null)
                meter.Level = Math.Max(meter.Level * MathF.Exp(-secondsElapsed / 0.25f), peak);
        }

        protected override void EditorClosing()
        {
            controls = null;
            meter = null;
        }

        /// <summary>
        /// Host -> editor: the controls follow their parameters' edit values (the host may automate them), and show
        /// hover
        /// </summary>
        void SyncControls()
        {
            if (controls == null)
                return;

            foreach (ParameterControl control in controls)
                control.Update();
        }
    }
}
