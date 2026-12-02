using System;
using AudioPlugSharp;
using UILayout;

namespace AudioPlugSharpUILayout;

/// <summary>
/// A parameter's control as a plugin editor shows it: the parameter's name above a value control (<see cref="Knob"/>,
/// <see cref="ValueSlider"/>, <see cref="LampSwitch"/>, <see cref="ChoiceDropDown"/>, or any
/// <see cref="IValueControl"/>; a stepped parameter's control snaps to its steps), with its formatted value
/// popping in up and to the left of the control (over the middle of a slider) while the user changes it (<see cref="ValuePopup"/>). Binds the
/// control to the parameter: each user edit is one edit gesture (BeginEdit/EndEdit) setting the normalized edit
/// value, and <see cref="Update"/> (call it each frame, for example in EditorUpdate) makes the control follow the
/// parameter's edit value (host automation; the popup shows only for the user's edits). Depends only on the
/// parameter, so any plugin's parameters can be shown this way (for example an editor generated from them).
/// </summary>
public class ParameterControl : VerticalStack
{
    AudioPluginParameter parameter;
    IValueControl control;
    FittedTextBlock nameText;
    ValuePopup popup;
    ControlArea area;
    ParameterValueText valueText;
    ParameterValueText ownValueText;
    bool? showValuePopup;

    /// <summary>A knob for the parameter.</summary>
    public static ParameterControl Knob(AudioPluginParameter parameter)
    {
        return new ParameterControl(parameter, new Knob());
    }

    /// <summary>A slider for the parameter, horizontal (stretched across its row) or vertical.</summary>
    public static ParameterControl Slider(AudioPluginParameter parameter, bool vertical = false)
    {
        ParameterControl control = new ParameterControl(parameter, new ValueSlider(vertical));

        if (vertical)
        {
            control.VerticalAlignment = EVerticalAlignment.Stretch;
        }
        else
        {
            control.HorizontalAlignment = EHorizontalAlignment.Stretch;
        }

        return control;
    }

    /// <summary>
    /// An on/off switch for the parameter (on at a normalized value of at least 0.5; sets 1 or 0), in a knob-sized
    /// space so it lines up with knobs in a row.
    /// </summary>
    public static ParameterControl Switch(AudioPluginParameter parameter)
    {
        return new ParameterControl(parameter, new LampSwitch())
        {
            ShowValuePopup = false,
            MinControlHeightImage = Layout.Current.GetImage(AudioTextures.KnobBody)
        };
    }

    /// <summary>
    /// A drop-down of the parameter's value names (<see cref="AudioPluginParameter.ValueNames"/>, as a
    /// ChoiceParameter has), in a knob-sized space so it lines up with knobs in a row.
    /// </summary>
    public static ParameterControl Choice(AudioPluginParameter parameter)
    {
        if (parameter.ValueNames == null)
            throw new ArgumentException("The parameter has no value names", nameof(parameter));

        return new ParameterControl(parameter, new ChoiceDropDown(parameter.ValueNames))
        {
            ShowValuePopup = false,
            MinControlHeightImage = Layout.Current.GetImage(AudioTextures.KnobBody)
        };
    }

    /// <summary>
    /// The control that suits the parameter: a switch for on/off (a BoolParameter, or one step without names), a
    /// drop-down for a list of choices (value names), otherwise a knob (snapping to the steps of a stepped parameter).
    /// </summary>
    public static ParameterControl For(AudioPluginParameter parameter)
    {
        if ((parameter is BoolParameter) || ((parameter.StepCount == 1) && (parameter.ValueNames == null)))
            return Switch(parameter);

        if (parameter.IsStepped && (parameter.ValueNames != null))
            return Choice(parameter);

        return Knob(parameter);
    }

    public ParameterControl(AudioPluginParameter parameter, IValueControl control)
    {
        if (!(control is UIElement controlElement))
            throw new ArgumentException("The control must be a UIElement", nameof(control));

        this.parameter = parameter;
        this.control = control;

        UITheme theme = Layout.Current.Theme;

        // Top-aligned, so the names of controls in a row line up
        HorizontalAlignment = EHorizontalAlignment.Center;
        VerticalAlignment = EVerticalAlignment.Top;
        ChildSpacing = 4;

        // Cut short with "..." when the control is given less width than the name needs (a ParameterPanel cell)
        nameText = new FittedTextBlock
        {
            Text = parameter.Name,
            TextColor = theme.MutedText,
            TextFont = Layout.Current.Theme.SmallFont ?? Layout.Current.Theme.Font,
            HorizontalAlignment = EHorizontalAlignment.Stretch,
            TextAlignment = EHorizontalAlignment.Center
        };
        Children.Add(nameText);

        // The popup up and to the left of the control, or over a slider (ControlArea); the area takes the control's size, so the
        // popup showing doesn't change the layout
        popup = new ValuePopup();

        area = new ControlArea(controlElement, popup)
        {
            HorizontalAlignment = EHorizontalAlignment.Stretch,
            VerticalAlignment = EVerticalAlignment.Stretch
        };
        area.Children.Add(controlElement);
        area.Children.Add(popup);
        Children.Add(area);

        control.StepCount = parameter.StepCount;
        control.DefaultValue = parameter.NormalizedDefaultValue;
        control.Value = parameter.NormalizedEditValue;

        // Formatted once now: the first formatting's one-time costs come while the editor opens, not on the first edit
        parameter.FormatValue(parameter.EditValue, popup.Text);

        control.EditStarted = delegate
        {
            parameter.BeginEdit();

            ShowPopup();
        };

        control.ValueChanged = delegate
        {
            parameter.NormalizedEditValue = control.Value;

            ShowPopup();
        };

        control.EditEnded = delegate
        {
            parameter.EndEdit();

            ShowPopup();
        };
    }

    public AudioPluginParameter Parameter
    {
        get { return parameter; }
    }

    /// <summary>The value control (a <see cref="Knob"/>, <see cref="ValueSlider"/>, ...), for example to set its
    /// colors.</summary>
    public IValueControl Control
    {
        get { return control; }
    }

    /// <summary>Whether the parameter's name shows above the control (default true).</summary>
    public bool ShowName
    {
        get { return nameText.Visible; }

        set
        {
            if (nameText.Visible == value)
                return;

            nameText.Visible = value;

            UpdateContentLayout();
        }
    }

    /// <summary>Whether the value always shows below the control (default false), as its
    /// <see cref="ValueText"/>.</summary>
    public bool ShowValue
    {
        get { return ownValueText != null; }

        set
        {
            if (ShowValue == value)
                return;

            if (value)
            {
                ownValueText = new ParameterValueText(parameter)
                {
                    HorizontalAlignment = EHorizontalAlignment.Center,
                    TextAlignment = EHorizontalAlignment.Center,
                    TextFont = Layout.Current.Theme.SmallFont ?? Layout.Current.Theme.Font
                };

                Children.Add(ownValueText);
                ValueText = ownValueText;
            }
            else
            {
                if (valueText == ownValueText)
                    ValueText = null;

                Children.Remove(ownValueText);
                ownValueText = null;
            }

            UpdateContentLayout();
        }
    }

    /// <summary>
    /// A text showing the parameter's value, anywhere in the editor, kept up to date by <see cref="Update"/> (null, the
    /// default: none). With one, the value doesn't pop in, unless <see cref="ShowValuePopup"/> is set.
    /// </summary>
    public ParameterValueText ValueText
    {
        get { return valueText; }

        set
        {
            if ((value != null) && (value.Parameter != parameter))
                throw new ArgumentException("The text shows another parameter", nameof(value));

            valueText = value;
        }
    }

    /// <summary>Whether the value pops in by the control while the user changes it (by default, unless it has a
    /// <see cref="ValueText"/>; not for a switch, whose lamp shows its value).</summary>
    public bool ShowValuePopup
    {
        get { return showValuePopup ?? (valueText == null); }
        set { showValuePopup = value; }
    }

    /// <summary>The least height of the control's space (the control centered in it), so controls of different
    /// sizes line up in a row: a switch takes a knob's height. 0 (the default): the control's own height.</summary>
    public float MinControlHeight
    {
        get { return area.MinHeight; }

        set
        {
            area.MinHeight = value;

            UpdateContentLayout();
        }
    }

    /// <summary>
    /// The least height of the control's space as an image's (a knob's, for switches and drop-downs), read as it's
    /// laid out: it follows a change of scale. Null (the default): none.
    /// </summary>
    public UIImage MinControlHeightImage
    {
        get { return area.MinHeightImage; }

        set
        {
            area.MinHeightImage = value;

            UpdateContentLayout();
        }
    }

    /// <summary>
    /// Follows the parameter's edit value (host automation), updates the <see cref="ValueText"/> and fades the value
    /// popup. Call each frame. Doesn't allocate, unless the parameter formats its values only as strings.
    /// </summary>
    public void Update()
    {
        if (!control.IsEditing)
            control.Value = parameter.NormalizedEditValue;

        if (valueText != null)
            valueText.Update();

        popup.Update();
    }

    // The value in the popup: held while the user is editing (a drag), fading after
    void ShowPopup()
    {
        if (!ShowValuePopup)
            return;

        popup.Text.Clear();

        parameter.FormatValue(parameter.EditValue, popup.Text);

        popup.Show(hold: control.IsEditing);

        // Placed again: it was hidden, or its text is a different width
        area.UpdateContentLayout();
    }

    // A Dock sized by its control alone (the popup by it doesn't count), at least MinHeight and MinHeightImage high,
    // placing the popup by the control
    class ControlArea : Dock
    {
        UIElement control;
        ValuePopup popup;

        public ControlArea(UIElement control, ValuePopup popup)
        {
            this.control = control;
            this.popup = popup;
        }

        public override void UpdateContentLayout()
        {
            base.UpdateContentLayout();

            if (popup.Visible)
            {
                // A slider is long: its corner is far from the thumb
                if (control is Slider)
                    popup.PlaceOver(control.LayoutBounds, this);
                else
                    popup.PlaceBy(control.LayoutBounds, this);
            }
        }

        public float MinHeight { get; set; }
        public UIImage MinHeightImage { get; set; }

        protected override void GetContentSize(out float width, out float height)
        {
            control.GetSize(out width, out height);

            height = Math.Max(height, MinHeight);

            if (MinHeightImage != null)
                height = Math.Max(height, MinHeightImage.LogicalHeight);
        }
    }
}
