namespace AudioPlugSharpStandalone;

/// <summary>When the standalone's status strip (the audio device, how it's running, and the Audio button) shows below
/// the editor.</summary>
public enum StatusStripMode
{
    /// <summary>Always: for trying out plugins, and the generic host.</summary>
    Always,

    /// <summary>
    /// Hidden, for an app that opens the audio settings from its own UI (<c>IStandaloneHost.ShowAudioSettings</c>).
    /// The strip still shows when the audio device is unavailable or stops, so the app never goes silent without a word,
    /// and where the settings can't open in a window of their own (they open below it). A plugin without an editor
    /// always has the strip: it's the whole window.
    /// </summary>
    WhenNeeded,
}
