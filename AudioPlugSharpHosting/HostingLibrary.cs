using System.Runtime.InteropServices;
using AudioPlugSharpBridge.Interop;

namespace AudioPlugSharpHosting;

/// <summary>AudioPlugSharpHostingNative's functions (AudioPlugSharpBridge/Native/Hosting/CApi.cpp).</summary>
static unsafe class HostingLibrary
{
    const string Library = "AudioPlugSharpHostingNative";

    [DllImport(Library, EntryPoint = "ph_create_host")]
    public static extern nint CreateHost();

    [DllImport(Library, EntryPoint = "ph_destroy_host")]
    public static extern void DestroyHost(nint host);

    [DllImport(Library, EntryPoint = "ph_run_main_thread")]
    public static extern void RunMainThread(nint host);

    [DllImport(Library, EntryPoint = "ph_create_plugin")]
    public static extern int CreatePlugin(nint host, [MarshalAs(UnmanagedType.LPUTF8Str)] string file,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? id, HostApiVTable* hostApi, PluginApiVTable* plugin, byte* error,
        uint errorCapacity);
}
