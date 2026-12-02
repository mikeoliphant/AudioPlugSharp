using AudioPlugSharpBridge.Interop;
using Xunit;

namespace AudioPlugSharpBridgeTests;

/// <summary>The format ids, which projects find plugins by: the values here may never change.</summary>
public class PluginIdTests
{
    class IdPlugin : AudioPluginBase
    {
        public IdPlugin(string? id, ulong legacy = 0)
        {
            PluginID = id;
            LegacyPluginID = legacy;
        }
    }

    [Theory]
    [InlineData("", 0xcbf29ce484222325)]
    [InlineData("a", 0xaf63dc4c8601ec8c)]
    [InlineData("foobar", 0x85944171f73967e8)]
    public void The_hash_is_FNV_1a(string text, ulong expected)
    {
        Assert.Equal(expected, PluginIds.Hash(text));
    }

    [Fact]
    public void An_id_is_the_CLAP_id_and_hashed_for_VST3()
    {
        var plugin = new IdPlugin("foobar");

        PluginIds.Check(plugin);

        Assert.Equal("foobar", PluginIds.Clap(plugin));
        Assert.Equal(0x85944171f73967e8, PluginIds.Vst3(plugin));
    }

    [Fact]
    public void A_legacy_number_alone_gives_both_ids_as_before()
    {
        var plugin = new IdPlugin(null, 0x03D53D93648B49CA);

        PluginIds.Check(plugin);

        Assert.Equal("audioplugsharp.03d53d93648b49ca", PluginIds.Clap(plugin));
        Assert.Equal(0x03D53D93648B49CAUL, PluginIds.Vst3(plugin));
    }

    [Fact]
    public void With_both_CLAP_has_the_id_and_VST3_the_number()
    {
        var plugin = new IdPlugin("foobar", 0x03D53D93648B49CA);

        PluginIds.Check(plugin);

        Assert.Equal("foobar", PluginIds.Clap(plugin));
        Assert.Equal(0x03D53D93648B49CAUL, PluginIds.Vst3(plugin));
    }

    [Fact]
    public void No_id_and_too_long_an_id_are_errors()
    {
        Assert.Throws<InvalidOperationException>(() => PluginIds.Check(new IdPlugin(null)));
        Assert.Throws<InvalidOperationException>(() => PluginIds.Check(new IdPlugin(" ")));
        Assert.Throws<InvalidOperationException>(() => PluginIds.Check(new IdPlugin(new string('a', 128))));

        PluginIds.Check(new IdPlugin(new string('a', 127)));
    }
}
