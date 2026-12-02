using System;
using System.Threading;
using AudioPlugSharp;
using AudioPlugSharpUILayout;
using UILayout;

namespace UILayoutExample
{
    /// <summary>
    /// Gain, pan and mute, mono in and stereo out, with an embedded UILayout editor showing AudioPlugSharpUILayout's
    /// parameter controls: the gain and pan as knobs, the mute as a switch (each sends edit gestures to the host, pops
    /// its value in while it changes (not the switch), and follows the parameter's edit value, so host automation), and
    /// left and right output level meters fed from the audio thread.
    /// Its header's icon is an image of its own (Images/Wave.svg), in one set of sheets with UILayout's and
    /// AudioPlugSharpUILayout's images (see the project file and CreateEditorLayout).
    /// </summary>
    public class UILayoutExamplePlugin : AudioPluginUILayout
    {
        FloatAudioIOPort input;
        FloatAudioIOPort output;
        AudioPluginParameter gain;
        AudioPluginParameter pan;
        BoolParameter mute;

        // Output peaks, written by the audio thread (as float bits) and read by the editor
        int leftPeakBits;
        int rightPeakBits;

        ParameterControl[] controls;
        LevelMeter leftMeter;
        LevelMeter rightMeter;

        public UILayoutExamplePlugin()
        {
            Company = "AudioPlugSharp";
            Website = "github.com/mikeoliphant/AudioPlugSharp";
            Contact = "";
            PluginName = "UILayout Example";
            PluginCategory = "Fx";
            PluginVersion = "1.0.0";

            // Unique ID for the plugin: never change it once the plugin is released
            PluginID = "audioplugsharp.uilayoutexample";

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

            // -1 (left) to 1 (right)
            AddParameter(pan = new AudioPluginParameter
            {
                ID = "pan",
                Name = "Pan",
                MinValue = -1,
                MaxValue = 1,
                DefaultValue = 0,
                ValueFormat = "{0:0.00}",
            });

            // On or off (hosts show it as Off and On), fading so it doesn't click
            AddParameter(mute = new BoolParameter
            {
                ID = "mute",
                Name = "Mute",
                RampTime = 0.02,
            });

            // MIDI volume (CC 7) controls the gain
            AddMidiControllerMapping(gain, 7);
        }

        // ---- audio thread ----

        public override void Process()
        {
            base.Process();

            // Sample-accurate gain, pan and mute: ramp between the host's change points (one value per block would step at every
            // block boundary while the control moves - audible as crackle)
            ReadOnlySpan<float> inSamples = input.GetAudioBuffer(0);
            Span<float> outLeft = output.GetAudioBuffer(0);
            Span<float> outRight = output.GetAudioBuffer(1);

            float linearGain = (float)AudioPluginParameter.DBToLinear(gain.ProcessValue);
            float panValue = (float)pan.ProcessValue;
            float muteGain = mute.IsOn ? 0 : 1;
            float leftPeak = 0;
            float rightPeak = 0;

            int currentSample = 0;
            int nextSample;

            do
            {
                nextSample = Host.ProcessEvents();

                bool rampGain = gain.NeedInterpolationUpdate;
                bool rampPan = pan.NeedInterpolationUpdate;
                bool rampMute = mute.NeedInterpolationUpdate;

                for (int i = currentSample; i < nextSample; i++)
                {
                    if (rampGain)
                        linearGain = (float)AudioPluginParameter.DBToLinear(gain.GetInterpolatedProcessValue(i));

                    if (rampPan)
                        panValue = (float)pan.GetInterpolatedProcessValue(i);

                    if (rampMute)
                        muteGain = 1 - (float)mute.GetInterpolatedProcessValue(i);

                    float sample = inSamples[i] * linearGain * muteGain;

                    // Full level on both sides in the center; panning turns the other side down
                    outLeft[i] = sample * Math.Min(1, 1 - panValue);
                    outRight[i] = sample * Math.Min(1, 1 + panValue);

                    leftPeak = Math.Max(leftPeak, Math.Abs(outLeft[i]));
                    rightPeak = Math.Max(rightPeak, Math.Abs(outRight[i]));
                }

                currentSample = nextSample;
            }
            while (nextSample < inSamples.Length);

            KeepPeak(ref leftPeakBits, leftPeak);
            KeepPeak(ref rightPeakBits, rightPeak);
        }

        // Keeps the highest peak until the editor takes it
        static void KeepPeak(ref int peakBits, float peak)
        {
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

            Dock root = new Dock
            {
                BackgroundColor = theme.Background,
            };

            // A box centered in the editor: the title and controls, and the meters beside them
            HorizontalStack main = new HorizontalStack
            {
                ChildSpacing = 24,
            };

            root.Children.Add(new Frame(main)
            {
                HorizontalAlignment = EHorizontalAlignment.Center,
                VerticalAlignment = EVerticalAlignment.Center,
                ContentPadding = new LayoutPadding(16),
            });

            VerticalStack left = new VerticalStack
            {
                ChildSpacing = 12,
            };
            main.Children.Add(left);

            // A header: the plugin's own icon (tinted in the accent color) and its name
            HorizontalStack header = new HorizontalStack
            {
                HorizontalAlignment = EHorizontalAlignment.Center,
                ChildSpacing = 8,
            };
            left.Children.Add(header);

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

            HorizontalStack controlRow = new HorizontalStack
            {
                HorizontalAlignment = EHorizontalAlignment.Center,
                ChildSpacing = 24,
            };
            left.Children.Add(controlRow);

            controls = new ParameterControl[] { ParameterControl.Knob(gain), ParameterControl.Knob(pan), ParameterControl.Switch(mute) };

            foreach (ParameterControl control in controls)
                controlRow.Children.Add(control);

            // The meters, as high as the title and controls
            HorizontalStack meters = new HorizontalStack
            {
                VerticalAlignment = EVerticalAlignment.Stretch,
                ChildSpacing = 4,
            };
            main.Children.Add(meters);

            leftMeter = AddMeter(meters, "L");
            rightMeter = AddMeter(meters, "R");

            SyncControls();

            return root;
        }

        // A meter with its label above it
        static LevelMeter AddMeter(HorizontalStack meters, string label)
        {
            UITheme theme = Layout.Current.Theme;

            VerticalStack column = new VerticalStack
            {
                VerticalAlignment = EVerticalAlignment.Stretch,
                ChildSpacing = 4,
            };
            meters.Children.Add(column);

            column.Children.Add(new TextBlock(label)
            {
                HorizontalAlignment = EHorizontalAlignment.Center,
                TextColor = theme.MutedText,
                TextFont = theme.SmallFont,
            });

            // It has no width of its own
            LevelMeter meter = new LevelMeter(vertical: true)
            {
                HorizontalAlignment = EHorizontalAlignment.Center,
                VerticalAlignment = EVerticalAlignment.Stretch,
                DesiredWidth = 12,
            };
            column.Children.Add(meter);

            return meter;
        }

        protected override void EditorUpdate(float secondsElapsed)
        {
            SyncControls();

            UpdateMeter(leftMeter, ref leftPeakBits, secondsElapsed);
            UpdateMeter(rightMeter, ref rightPeakBits, secondsElapsed);
        }

        // Takes the peak: the meter rises immediately, and falls with a quarter-second time constant
        static void UpdateMeter(LevelMeter meter, ref int peakBits, float secondsElapsed)
        {
            float peak = BitConverter.Int32BitsToSingle(Interlocked.Exchange(ref peakBits, 0));

            if (meter != null)
                meter.Level = Math.Max(meter.Level * MathF.Exp(-secondsElapsed / 0.25f), peak);
        }

        protected override void EditorClosing()
        {
            controls = null;
            leftMeter = null;
            rightMeter = null;
        }

        /// <summary>
        /// Host -> editor: the controls follow their parameters' edit values (the host may automate them)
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
