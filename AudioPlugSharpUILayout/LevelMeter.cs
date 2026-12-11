using System;
using UILayout;

namespace AudioPlugSharpUILayout;

/// <summary>
/// A level meter, horizontal or vertical: UILayout's <see cref="LevelBar"/> filled to the level on a decibel scale
/// (<see cref="FloorDb"/> to 0 dB) in the meter colors: low, then hot from <see cref="HotLevel"/>, then clipping from
/// <see cref="ClipLevel"/>. The hot color comes from the layout's theme. The owner sets <see cref="Level"/> each frame
/// (for a falling meter, the higher of the new peak and the last level decayed).
/// </summary>
public class LevelMeter : LevelBar
{
    float level;

    /// <param name="vertical">Rising from the bottom, rather than from the left end.</param>
    public LevelMeter(bool vertical = false)
        : base(vertical)
    {
        HotColor = Layout.Current.Theme.Warning;

        BarColor = LowColor;
    }

    /// <summary>The bar's colors when low, hot (the theme's warning color by default) and clipping.</summary>
    public UIColor LowColor { get; set; } = new UIColor(80, 190, 90);
    public UIColor HotColor { get; set; }
    public UIColor ClipColor { get; set; } = new UIColor(230, 60, 50);

    /// <summary>The level at the meter's left end (the bottom, when vertical), in dB.</summary>
    public float FloorDb { get; set; } = -60;

    /// <summary>The level (amplitude) from which the bar is in the hot color: -6 dB.</summary>
    public float HotLevel { get; set; } = 0.5f;

    /// <summary>The level (amplitude) from which the bar is in the clipping color: about -0.5 dB.</summary>
    public float ClipLevel { get; set; } = 0.95f;

    /// <summary>The peak level, as an amplitude (1 is full scale).</summary>
    public float Level
    {
        get { return level; }

        set
        {
            if (value == level)
                return;

            level = value;

            float db = (level > 0) ? (20 * MathF.Log10(level)) : FloorDb;

            BarColor = (level >= ClipLevel) ? ClipColor : ((level >= HotLevel) ? HotColor : LowColor);

            Value = (db - FloorDb) / -FloorDb;
        }
    }
}
