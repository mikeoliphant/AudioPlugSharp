using AudioPlugSharp;

namespace AudioPlugSharpHosting;

/// <summary>A native plugin's parameter. Its plain values are the ABI's normalized ones, 0 to 1; the text is the plugin's.</summary>
class NativeParameter : AudioPluginParameter
{
    readonly NativePlugin plugin;
    readonly uint index;

    public NativeParameter(NativePlugin plugin, in AudioPlugSharpBridge.ParamInfo info)
    {
        this.plugin = plugin;
        index = info.Index;

        ID = info.Key;
        Name = info.Name;
        MinValue = 0;
        MaxValue = 1;
        DefaultValue = info.DefaultNormalized;
        StepCount = (int)Math.Min(info.StepCount, int.MaxValue);
    }

    public override string FormatValue(double value) => plugin.FormatParameter(index, value);

    public override bool TryParseValue(string text, out double value) => plugin.ParseParameter(index, text, out value);
}
