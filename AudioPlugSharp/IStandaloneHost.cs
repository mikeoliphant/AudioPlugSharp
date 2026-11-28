namespace AudioPlugSharp
{
    /// <summary>
    /// The host when the plugin runs as an application (AudioPlugSharpStandalone), not in a DAW: an app checks
    /// <c>Host is IStandaloneHost</c> to offer what only an application has, such as its audio settings.
    /// </summary>
    public interface IStandaloneHost : IAudioHost
    {
        /// <summary>
        /// Opens the audio settings (driver, device, sample rate, buffer size, MIDI inputs), for an app that opens them
        /// from its own UI (see the standalone's StatusStripMode). Opens them in their own window where the platform
        /// can, and does nothing if they're already open. Can be called from any thread (for example an editor's render
        /// thread); the host opens them on its UI thread, so they can appear a frame later.
        /// </summary>
        void ShowAudioSettings();
    }
}
