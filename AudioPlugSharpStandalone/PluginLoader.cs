using System.Reflection;
using System.Runtime.Loader;
using AudioPlugSharp;
using AudioPlugSharpBridge.Interop;

namespace AudioPlugSharpStandalone;

/// <summary>
/// Loads a plugin, as the DAW bridge does: the plugin assembly and its dependencies (UILayout, MonoGame, SDL, ...) load
/// into a context of their own, resolved through the plugin's .deps.json (a plugin project gets one from the
/// AudioPlugSharpBridge package, or with EnableDynamicLoading), or the application's for a plugin built into it.
/// AudioPlugSharp is shared with the host, so the plugin's types are the host's. The plugin's audio code is compiled as
/// it loads (Precompiler): compiled on the audio thread instead, it would hold up the first block, and allocate there as
/// the code's assembly references are resolved.
/// </summary>
public static class PluginLoader
{
    static readonly Assembly ApiAssembly = typeof(IAudioPlugin).Assembly;

    /// <summary>
    /// Creates the plugin in <paramref name="pluginPath"/>: its public IAudioPlugin implementation with a
    /// parameterless constructor, in a context of its own.
    /// </summary>
    public static IAudioPlugin Load(string pluginPath)
    {
        string fullPath = Path.GetFullPath(pluginPath);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("Plugin not found", fullPath);

        // Not collectible for now: ChartPlayer's window goes black when a song is picked in a collectible context (cause
        // not known yet), and removed plugins weren't released anyway. Unload does nothing until this is true again.
        var context = new PluginLoadContext(fullPath, collectible: false);
        Assembly assembly = context.LoadFromAssemblyPath(fullPath);
        Type type = assembly.GetExportedTypes().FirstOrDefault(t =>
                        typeof(IAudioPlugin).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface &&
                        t.GetConstructor(Type.EmptyTypes) != null)
                    ?? throw new InvalidOperationException($"No public IAudioPlugin implementation with a parameterless constructor in {fullPath}");

        return Create(type, context);
    }

    /// <summary>
    /// Creates a plugin built into the application, in a context of its own as for a plugin loaded by path: its
    /// assembly and dependencies resolve through the application's .deps.json, so it gets its own copies of them (the
    /// host's status bar has its own UILayout, and UILayout supports one layout per copy).
    /// </summary>
    public static IAudioPlugin Load(Type pluginType)
    {
        if (!typeof(IAudioPlugin).IsAssignableFrom(pluginType) || (pluginType.GetConstructor(Type.EmptyTypes) == null))
            throw new ArgumentException($"{pluginType} isn't an IAudioPlugin with a parameterless constructor", nameof(pluginType));

        AssemblyName assemblyName = pluginType.Assembly.GetName();

        var context = new PluginLoadContext(ApplicationPath(), assemblyName.Name!);
        Assembly assembly = context.LoadFromAssemblyName(assemblyName);
        Type type = assembly.GetType(pluginType.FullName!, throwOnError: true)!;

        return Create(type, context);
    }

    // The plugin, with its audio code compiled, and AudioPlugSharp's (small: all of it), which it calls.
    static IAudioPlugin Create(Type type, AssemblyLoadContext context)
    {
        Precompiler.PrecompileAll(ApiAssembly);
        Precompiler.PrecompileRealtime(type, context);

        return (IAudioPlugin)Activator.CreateInstance(type)!;
    }

    /// <summary>
    /// Creates an editor generated from <paramref name="parameters"/> (AudioPlugSharpUILayout's GeneratedEditor), for a
    /// plugin without an editor of its own. It loads in a context of its own, as a plugin does, resolved through the
    /// application's .deps.json: its UILayout is another copy than the status strip's.
    /// </summary>
    internal static IAudioPluginEditor LoadGeneratedEditor(IReadOnlyList<AudioPluginParameter> parameters, uint minWidth, string name)
    {
        return LoadEditor(typeof(AudioPlugSharpUILayout.GeneratedEditor), "Generated editor", parameters, minWidth, name);
    }

    /// <summary>Creates the list of plugins (<see cref="RackEditor"/>, its constructor's arguments), in a context of its
    /// own as a generated editor is.</summary>
    internal static IAudioPluginEditor LoadRackEditor(Func<int> getVersion, Func<string> getMessage, Func<string[]> getPlugins,
        Func<int, bool> isLoaded, Func<string[]> findAvailable, Action<int> load, Action<int> open, Action<int> toggleFullscreen,
        Action<int> remove, Func<string?> getSession, Func<string[]> findSessions, Func<string, bool> sessionExists,
        Action<string> loadSession, Action<string> saveSession, Action newSession, Func<(int Serial, string? Text)> getPrompt,
        Action<int, string?> answerPrompt)
    {
        return LoadEditor(typeof(RackEditor), "Plugin list", getVersion, getMessage, getPlugins, isLoaded, findAvailable, load,
            open, toggleFullscreen, remove, getSession, findSessions, sessionExists, loadSession, saveSession, newSession,
            getPrompt, answerPrompt);
    }

    static IAudioPluginEditor LoadEditor(Type editorType, string contextName, params object[] arguments)
    {
        AssemblyName assemblyName = editorType.Assembly.GetName();

        var context = new PluginLoadContext(ApplicationPath(), contextName);
        Assembly assembly = context.LoadFromAssemblyName(assemblyName);
        Type type = assembly.GetType(editorType.FullName!, throwOnError: true)!;

        return (IAudioPluginEditor)Activator.CreateInstance(type, arguments)!;
    }

    // The application's assembly, whose .deps.json resolves what it's built with.
    static string ApplicationPath()
    {
        string application = Assembly.GetEntryAssembly()?.Location ?? "";

        if (application == "")
            throw new InvalidOperationException("The application's assembly has no file (single-file publishing isn't supported)");

        return application;
    }

    /// <summary>
    /// Starts unloading a plugin loaded by path (<see cref="Load(string)"/>), once it's stopped, disposed and no longer
    /// referenced: its assemblies go at a later GC, and their files with them. Native libraries stay (the OS loads them
    /// once per process). Nothing for a plugin built into the application.
    /// </summary>
    public static void Unload(IAudioPlugin plugin)
    {
        if (AssemblyLoadContext.GetLoadContext(plugin.GetType().Assembly) is { IsCollectible: true } context)
            context.Unload();
    }

    class PluginLoadContext : AssemblyLoadContext
    {
        readonly AssemblyDependencyResolver resolver;

        // Resolves through the .deps.json of the assembly at resolverPath: the plugin's own, or the application's.
        public PluginLoadContext(string resolverPath, string? name = null, bool collectible = false)
            : base(name ?? Path.GetFileNameWithoutExtension(resolverPath), collectible)
        {
            resolver = new AssemblyDependencyResolver(resolverPath);
        }

        protected override Assembly? Load(AssemblyName name)
        {
            if (string.Equals(name.Name, ApiAssembly.GetName().Name, StringComparison.OrdinalIgnoreCase)) return ApiAssembly;
            string? path = resolver.ResolveAssemblyToPath(name);
            return path != null ? LoadFromAssemblyPath(path) : null; // null: the default context (the framework)
        }

        protected override nint LoadUnmanagedDll(string unmanagedDllName)
        {
            string? path = resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path != null ? LoadUnmanagedDllFromPath(path) : 0;
        }
    }
}
