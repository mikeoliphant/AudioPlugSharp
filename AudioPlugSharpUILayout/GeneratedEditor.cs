using System.Collections.Generic;
using AudioPlugSharp;
using UILayout;

namespace AudioPlugSharpUILayout;

/// <summary>
/// An editor generated from another plugin's parameters (a <see cref="ParameterPanel"/>), for a host to show a plugin
/// that has no editor of its own: the standalone host does. Only its editor is used: it's an
/// <see cref="AudioPluginUILayout"/> for the editor hosting, never initialized or run as a plugin.
/// <para>The host loads it in a load context of its own, as it does a plugin, so its UILayout is a copy of its own.</para>
/// </summary>
public class GeneratedEditor : AudioPluginUILayout
{
    readonly IReadOnlyList<AudioPluginParameter> parameters;
    ParameterPanel panel;

    /// <summary>An editor for <paramref name="parameters"/>, at least <paramref name="minWidth"/> wide to start with
    /// (logical units). <paramref name="name"/> is for the log.</summary>
    public GeneratedEditor(IReadOnlyList<AudioPluginParameter> parameters, uint minWidth, string name)
    {
        this.parameters = parameters;

        PluginName = name;

        ParameterPanel.GetSize(parameters.Count, 0, out uint width, out uint height);

        EditorWidth = System.Math.Max(width, minWidth);
        EditorHeight = height;
    }

    /// <summary>Takes the size, or the least the controls fit in: one column wide, and as high as the rows of the columns
    /// that fit the width (the panel flows its controls into those). Returns whether it took the size asked for.</summary>
    public override bool SetEditorSize(uint width, uint height)
    {
        ParameterPanel.GetSize(parameters.Count, 1, out uint oneColumnWidth, out _);

        uint fitWidth = System.Math.Max(width, oneColumnWidth);

        ParameterPanel.GetSize(parameters.Count, ParameterPanel.ColumnsFitting(fitWidth, parameters.Count), out _, out uint rowsHeight);

        uint fitHeight = System.Math.Max(height, rowsHeight);

        base.SetEditorSize(fitWidth, fitHeight);

        return (fitWidth == width) && (fitHeight == height);
    }

    protected override UIElement CreateEditorUI()
    {
        panel = new ParameterPanel(parameters);

        return panel;
    }

    // The controls follow the parameters' values (restored state, the plugin changing them)
    protected override void EditorUpdate(float secondsElapsed)
    {
        panel?.Update();
    }

    protected override void EditorClosing()
    {
        panel = null;
    }
}
