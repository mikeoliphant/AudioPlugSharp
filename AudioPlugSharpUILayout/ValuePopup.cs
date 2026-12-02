using System;
using System.Text;
using UILayout;

namespace AudioPlugSharpUILayout;

/// <summary>
/// A value that pops in by a control while it changes (from SpiceForge's and Stompbox's ParameterValueDisplay): the
/// text of <see cref="Text"/> in a tight <see cref="Frame"/>, black on translucent white (<see cref="Opacity"/>), up and to the left
/// of the control so the control stays in view (<see cref="PlaceBy"/>). Shown by <see cref="Show"/>, held for
/// <see cref="HoldSeconds"/> after the last call and then faded out over <see cref="FadeSeconds"/>. Call
/// <see cref="Update"/> each frame. Its width allows for the widest digits, and shrinks only when the number of
/// characters changes, so it holds still as the value changes. Its size follows the text, so the element holding it
/// places it again after <see cref="Show"/> (as <see cref="ParameterControl"/> does). Doesn't allocate.
/// </summary>
public class ValuePopup : Frame
{
    PopupText text;
    UIColor fillColor;
    UIColor borderColor;
    UIColor textColor;
    float shownSeconds;
    bool held;

    public ValuePopup()
        : base(new PopupText())
    {
        UITheme theme = Layout.Current.Theme;

        text = (PopupText)Content;

        // Placed by PlaceBy
        HorizontalAlignment = EHorizontalAlignment.Absolute;
        VerticalAlignment = EVerticalAlignment.Absolute;

        // Black on white, to stand out over the controls and the background
        fillColor = UIColor.White;
        borderColor = theme.Border;
        textColor = UIColor.Black;

        SetPadding(0);

        Visible = false;
    }

    /// <summary>The text shown. Fill it (for example with a parameter's FormatValue), then call Show.</summary>
    public StringBuilder Text => text.Text;

    /// <summary>How opaque the frame is when fully shown (0.8 by default: the control shows through); the text is
    /// opaque.</summary>
    public float Opacity { get; set; } = 0.8f;

    /// <summary>How long it stays after the last Show, and how long it then takes to fade out.</summary>
    public float HoldSeconds { get; set; } = 0.25f;
    public float FadeSeconds { get; set; } = 0.25f;

    /// <summary>Shows the popup at full strength with the current <see cref="Text"/>, and starts its hold time again.
    /// While <paramref name="hold"/> is true (for example during a drag) it stays until a Show with false.</summary>
    public void Show(bool hold = false)
    {
        held = hold;
        shownSeconds = 0;

        if (!Visible)
            Visible = true;

        text.UpdateWidth();

        SetStrength(1);
    }

    /// <summary>
    /// Places the popup up and to the left of a control (its bounds): the text ends at the control's top-left corner,
    /// so only the frame's edge overlaps the control. Kept inside the layout. Call it after laying out the control, from
    /// the element holding the popup (<paramref name="parent"/>), and again after <see cref="Show"/>.
    /// </summary>
    public void PlaceBy(in RectF controlBounds, UIElement parent)
    {
        Measure(out float width, out float height);

        LayoutPadding padding = ContentPadding;

        // By the text's right end, and by its bottom less the padding there
        Place(controlBounds.Left - (width - padding.Left - padding.Right), controlBounds.Top - (height - (2 * padding.Bottom)),
            width, height, parent);
    }

    /// <summary>
    /// Places the popup over the middle of a control (its bounds), otherwise as <see cref="PlaceBy"/>.
    /// </summary>
    public void PlaceOver(in RectF controlBounds, UIElement parent)
    {
        Measure(out float width, out float height);

        Place(controlBounds.Left + ((controlBounds.Width - width) / 2), controlBounds.Top + ((controlBounds.Height - height) / 2),
            width, height, parent);
    }

    // Its size (an Absolute element's GetSize gives none), with the padding for the scale now
    void Measure(out float width, out float height)
    {
        // A pixel more above the text: the small font's digits sit that much high in their line at 100% scale
        SetPadding(1 / Layout.Current.TotalScale);

        LayoutPadding padding = ContentPadding;

        text.GetSize(out width, out height);

        width += padding.Left + padding.Right;
        height += padding.Top + padding.Bottom;
    }

    void Place(float left, float top, float width, float height, UIElement parent)
    {
        RectF layoutBounds = Layout.Current.Bounds;

        left = Math.Max(Math.Min(left, layoutBounds.Right - width), layoutBounds.Left);
        top = Math.Max(Math.Min(top, layoutBounds.Bottom - height), layoutBounds.Top);

        // On whole units: the frame and the text round a fraction differently, which moved the text in the frame
        SetBounds(new RectF(MathF.Floor(left), MathF.Floor(top), 0, 0), parent);
    }

    // The text closer to the edge than a frame has it (inside the border's corners)
    void SetPadding(float extraTop)
    {
        ContentPadding = new LayoutPadding(4, 1 + extraTop, 4, 1);
    }

    /// <summary>Hides it at once.</summary>
    public void Hide()
    {
        held = false;

        if (!Visible)
            return;

        Visible = false;

        Layout.Current.AddDirtyRect(LayoutBounds);
    }

    /// <summary>Holds, fades and hides the popup. Call each frame.</summary>
    public void Update()
    {
        if (!Visible || held)
            return;

        shownSeconds += Layout.Current.SecondsElapsed;

        if (shownSeconds <= HoldSeconds)
            return;

        float fade = (shownSeconds - HoldSeconds) / Math.Max(FadeSeconds, 0.001f);

        if (fade >= 1)
        {
            Hide();

            return;
        }

        SetStrength(1 - fade);
    }

    // 1 fully shown, 0 gone: the frame at Opacity times that, the text at that
    void SetStrength(float strength)
    {
        strength = Math.Clamp(strength, 0, 1);

        byte frameAlpha = (byte)(255 * strength * Math.Clamp(Opacity, 0, 1));
        byte textAlpha = (byte)(255 * strength);

        FillColor = new UIColor(fillColor.R, fillColor.G, fillColor.B, frameAlpha);
        BorderColor = new UIColor(borderColor.R, borderColor.G, borderColor.B, frameAlpha);
        text.TextColor = new UIColor(textColor.R, textColor.G, textColor.B, textAlpha);

        Layout.Current.AddDirtyRect(LayoutBounds);
    }

    // The text, from a StringBuilder (drawing it doesn't allocate), right-aligned in its width
    class PopupText : UIElement
    {
        // The text with every digit the widest one: a font's digits can have different widths
        readonly StringBuilder widestText = new StringBuilder(64);

        char widestDigit = '0';
        float textWidth;
        int textLength;

        public StringBuilder Text { get; } = new StringBuilder(64);
        public UIColor TextColor { get; set; }
        public UIFont TextFont { get; set; } = Layout.Current.Theme.SmallFont ?? Layout.Current.Theme.Font;

        public PopupText()
        {
            HorizontalAlignment = EHorizontalAlignment.Center;
            VerticalAlignment = EVerticalAlignment.Center;

            FindWidestDigit();
        }

        // As wide as the text can be with as many digits; narrower than before only for another number of characters
        public void UpdateWidth()
        {
            widestText.Clear();

            for (int i = 0; i < Text.Length; i++)
                widestText.Append(char.IsAsciiDigit(Text[i]) ? widestDigit : Text[i]);

            TextFont.MeasureString(widestText, out float width, out _);

            textWidth = (Text.Length == textLength) ? Math.Max(textWidth, width) : width;
            textLength = Text.Length;
        }

        void FindWidestDigit()
        {
            float widest = 0;

            for (char digit = '0'; digit <= '9'; digit++)
            {
                widestText.Clear();
                widestText.Append(digit);

                TextFont.MeasureString(widestText, out float width, out _);

                if (width > widest)
                {
                    widest = width;
                    widestDigit = digit;
                }
            }
        }

        protected override void GetContentSize(out float width, out float height)
        {
            TextFont.MeasureString(Text, out width, out height);

            width = Math.Max(width, textWidth);
        }

        protected override void DrawContents()
        {
            base.DrawContents();

            TextFont.MeasureString(Text, out float width, out _);

            Layout.Current.GraphicsContext.DrawText(Text, TextFont, ContentBounds.Right - width, ContentBounds.Y, TextColor);
        }
    }
}
