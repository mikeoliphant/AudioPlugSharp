using AudioPlugSharp;
using AudioPlugSharpBridge;
using Xunit;

namespace AudioPlugSharpBridgeTests;

/// <summary>
/// Values a plugin sets by itself (AudioPluginBase.SetParameterValues): the host is told once and gets no edits, and
/// processing gets them with the next block.
/// </summary>
public class SetParameterValuesTests
{
    static (RecordingPlugin plugin, RecordingHost host, AudioPluginParameter a, AudioPluginParameter b) Setup()
    {
        var plugin = new RecordingPlugin();
        var host = new RecordingHost();

        plugin.Host = host;
        plugin.Initialize();

        return (plugin, host, plugin.GetParameter("a"), plugin.GetParameter("b"));
    }

    [Fact]
    public void The_host_is_told_once_and_gets_no_edits()
    {
        var (plugin, host, a, b) = Setup();

        plugin.SetParameterValues(() =>
        {
            a.EditValue = 0.25;
            plugin.SetParameterValues(() => b.NormalizedEditValue = 0.75);
        });

        Assert.Equal(new[] { "changed Values" }, host.Calls);
        Assert.Equal(0.25, a.EditValue);
        Assert.Equal(0.75, b.EditValue);

        a.EditValue = 0.5;

        Assert.Equal(new[] { "changed Values", "begin 0", "perform 0 0.5", "end 0" }, host.Calls);
    }

    [Fact]
    public void Unchanged_values_are_not_reported()
    {
        var (plugin, host, a, _) = Setup();

        plugin.SetParameterValues(() => a.EditValue = a.EditValue);
        plugin.PreProcess();

        Assert.Empty(host.Calls);
        Assert.Empty(plugin.Calls);
    }

    [Fact]
    public void Processing_gets_the_changed_values_with_the_next_block()
    {
        var (plugin, _, a, _) = Setup();

        plugin.SetParameterValues(() => a.EditValue = 0.25);

        Assert.Empty(plugin.Calls);

        plugin.PreProcess();
        plugin.PreProcess();

        Assert.Equal(new[] { "a=0.25@255" }, plugin.Calls);
        Assert.Equal(0.25, a.ProcessValue);
    }

    [Fact]
    public void A_newer_value_from_the_host_wins()
    {
        var (plugin, _, a, _) = Setup();

        plugin.SetParameterValues(() => a.EditValue = 0.25);
        a.SetNormalizedValueFromHost(0.75);
        plugin.PreProcess();

        Assert.Equal(0.75, a.ProcessValue);
    }

    [Fact]
    public void State_saved_before_the_next_block_has_the_values()
    {
        var (plugin, _, a, _) = Setup();

        plugin.SetParameterValues(() => a.EditValue = 0.25);
        byte[] state = plugin.SaveState();

        var (loaded, _, loadedA, _) = Setup();
        loaded.RestoreState(state);

        Assert.Equal(0.25, loadedA.ProcessValue);
    }

    [Fact]
    public void An_exception_does_not_lose_what_was_set()
    {
        var (plugin, host, a, b) = Setup();

        Assert.Throws<InvalidOperationException>(() => plugin.SetParameterValues(() =>
        {
            a.EditValue = 0.25;

            throw new InvalidOperationException();
        }));

        Assert.Equal(new[] { "changed Values" }, host.Calls);

        b.EditValue = 0.75;

        Assert.Equal(4, host.Calls.Count); // an edit again
    }

    [Fact]
    public void The_public_flags_match_the_ABI()
    {
        Assert.Equal((uint)ParamChanges.Values, (uint)ParameterChanges.Values);
        Assert.Equal((uint)ParamChanges.Text, (uint)ParameterChanges.Text);
    }
}
