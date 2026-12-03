using System.Globalization;
using AudioPlugSharp;
using Xunit;

namespace AudioPlugSharpBridgeTests;

/// <summary>
/// TryParseValue, the reverse of FormatValue: text as a user types it in a DAW's own controls (CLAP's text_to_value,
/// VST3's getParamValueByString) becomes a value, with or without the format's text, snapped and kept in the range.
/// </summary>
public class ParameterParseTests
{
    static DecibelParameter Gain()
    {
        return new DecibelParameter { ID = "gain", Name = "Gain", MaxValue = 12 };
    }

    [Theory]
    [InlineData("-3", -3)]
    [InlineData("-3dB", -3)]
    [InlineData(" -3 dB ", -3)]
    [InlineData("-3 DB", -3)]
    [InlineData("+6", 6)]
    [InlineData("-3.5", -3.5)]
    [InlineData("20", 12)]
    public void Decibels_with_or_without_the_unit(string text, double expected)
    {
        Assert.True(Gain().TryParseValue(text, out double value));
        Assert.Equal(expected, value, 9);
    }

    [Theory]
    [InlineData("-inf")]
    [InlineData("-inf dB")]
    [InlineData("-INF")]
    [InlineData("-∞")]
    public void Minus_infinity_is_silence(string text)
    {
        Assert.True(Gain().TryParseValue(text, out double value));
        Assert.True(double.IsNegativeInfinity(value));
    }

    [Fact]
    public void Minus_infinity_is_the_lowest_value_of_a_bounded_range()
    {
        var p = new DecibelParameter { MinValue = -60, MaxValue = 0 };

        Assert.True(p.TryParseValue("-inf", out double value));
        Assert.Equal(-60, value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("loud")]
    [InlineData("dB")]
    [InlineData("NaN")]
    public void Other_text_is_refused(string text)
    {
        Assert.False(Gain().TryParseValue(text, out _));
    }

    [Theory]
    [InlineData("1000 Hz", 1000)]
    [InlineData("1000hz", 1000)]
    [InlineData("1000", 1000)]
    [InlineData("100", 500)]
    [InlineData("50000", 20000)]
    public void A_format_with_a_unit_and_the_range(string text, double expected)
    {
        var p = new AudioPluginParameter { MinValue = 500, MaxValue = 20000, ValueFormat = "{0:0}Hz" };

        Assert.True(p.TryParseValue(text, out double value));
        Assert.Equal(expected, value, 9);
    }

    [Fact]
    public void A_format_with_a_prefix()
    {
        var p = new AudioPluginParameter { MinValue = -100, MaxValue = 100, ValueFormat = "Pan {0:0}" };

        Assert.True(p.TryParseValue("pan 25", out double value));
        Assert.Equal(25, value);
    }

    [Theory]
    [InlineData("{0:0%}", "50%", 0.5)]
    [InlineData("{0:0%}", "50", 0.5)]
    [InlineData("{0:P0}", "25 %", 0.25)]
    [InlineData("{0:0}%", "50", 1)]
    [InlineData("{0:0}%", "0.5%", 0.5)]
    public void A_percent_number_format_reads_as_shown(string format, string text, double expected)
    {
        var p = new AudioPluginParameter { MinValue = 0, MaxValue = 1, ValueFormat = format };

        Assert.True(p.TryParseValue(text, out double value));
        Assert.Equal(expected, value, 9);
    }

    [Theory]
    [InlineData("on", 1)]
    [InlineData("Off", 0)]
    [InlineData("1", 1)]
    [InlineData("0.7", 1)]
    [InlineData("0.2", 0)]
    public void A_switch_reads_its_names_and_snaps_numbers(string text, double expected)
    {
        Assert.True(new BoolParameter().TryParseValue(text, out double value));
        Assert.Equal(expected, value);
    }

    [Theory]
    [InlineData("crunch", 1)]
    [InlineData("LEAD", 2)]
    [InlineData("2", 2)]
    [InlineData("1.4", 1)]
    public void A_choice_reads_its_names_and_snaps_numbers(string text, double expected)
    {
        var p = new ChoiceParameter { Choices = new[] { "Clean", "Crunch", "Lead" } };

        Assert.True(p.TryParseValue(text, out double value));
        Assert.Equal(expected, value);
    }

    [Fact]
    public void A_parsed_value_formats_back_to_the_same_text()
    {
        var p = Gain();

        Assert.True(p.TryParseValue(p.FormatValue(-6.5), out double value));
        Assert.Equal("-6.5dB", p.FormatValue(value));
    }

    [Fact]
    public void The_current_cultures_decimal_comma_and_a_point_both_read()
    {
        CultureInfo culture = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");

            Assert.True(Gain().TryParseValue("-3,5 dB", out double comma));
            Assert.True(Gain().TryParseValue("-3.5 dB", out double point));
            Assert.Equal(-3.5, comma, 9);
            Assert.Equal(-3.5, point, 9);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }
}
