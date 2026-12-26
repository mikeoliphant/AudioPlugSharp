using AudioPlugSharpHosting;

namespace NativeHost;

/// <summary>The plugin file given on the command line. The standalone creates it without arguments, in a load context of its
/// own with statics of its own, so the choice is kept with the application.</summary>
public class ChosenPlugin : NativePlugin
{
    const string FileKey = "NativeHost.File";
    const string IdKey = "NativeHost.Id";

    public static void Choose(string file, string? id)
    {
        AppContext.SetData(FileKey, file);
        AppContext.SetData(IdKey, id);
    }

    public ChosenPlugin()
        : base((string)AppContext.GetData(FileKey)!, AppContext.GetData(IdKey) as string, "NativeHost")
    {
    }
}
