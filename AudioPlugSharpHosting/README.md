# AudioPlugSharpHosting

Loads third-party CLAP and VST3 plugins in C# applications. **NativePlugin** is an **IAudioPlugin** made from a plugin file, so whatever runs AudioPlugSharp plugins, such as the standalone host, can run those too. It isn't a package yet, and its API may change.

- **../AudioPlugSharpBridge/Native/Hosting** is the native library that loads the plugins. It gives each one the same plugin table the CLAP and VST3 adapters get from the bridge ([the ABI](../AudioPlugSharpBridge/README.md)).
- **NativeHost** runs a plugin as an application: audio and MIDI devices, settings, and the plugin's editor.
- **../AudioPlugSharpBridge/Tests/HostTool** tries plugins from the command line. Without arguments, it tests the example plugins' CLAP and VST3 bundles.

Build the native side first:

```sh
cmake -S AudioPlugSharpBridge/Native -B build
cmake --build build --config Release

dotnet build AudioPlugSharpHosting/NativeHost -c Release
AudioPlugSharpHosting/NativeHost/bin/Release/net10.0/NativeHost <file> [plugin id]
```

# Limits

- Plugin editors work on Windows only. On Linux, plugins get generated controls.
- Ports are mono or stereo.
- What the ABI can't pass on yet is in the log, as "Not in the ABI".
- MIDI controllers and pitch bend don't reach the plugin through the standalone host.
