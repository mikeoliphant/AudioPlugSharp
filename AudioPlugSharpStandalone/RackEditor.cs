using AudioPlugSharpUILayout;
using UILayout;

namespace AudioPlugSharpStandalone;

/// <summary>
/// The main window's content for a host that runs several plugins (<see cref="PluginRack"/>): the loaded plugins, and a
/// button to load one. It's an editor, as a plugin's is, in a load context of its own (<see cref="PluginLoader"/>): the
/// status strip has another copy of UILayout. Its types aren't the host's there, so the two talk through delegates.
/// </summary>
internal class RackEditor : AudioPluginUILayout
{
    const float Spacing = 8;

    readonly Func<int> getVersion;
    readonly Func<string> getMessage;
    readonly Func<string[]> getPlugins;
    readonly Func<string[]> findAvailable;
    readonly Action<int> load;
    readonly Action<int> open;
    readonly Action<int> toggleFullscreen;
    readonly Action<int> remove;

    VerticalStack? rows;
    FittedTextBlock? message;
    TextButton? loadButton;
    int shownVersion;

    public RackEditor(Func<int> getVersion, Func<string> getMessage, Func<string[]> getPlugins, Func<string[]> findAvailable,
        Action<int> load, Action<int> open, Action<int> toggleFullscreen, Action<int> remove)
    {
        this.getVersion = getVersion;
        this.getMessage = getMessage;
        this.getPlugins = getPlugins;
        this.findAvailable = findAvailable;
        this.load = load;
        this.open = open;
        this.toggleFullscreen = toggleFullscreen;
        this.remove = remove;

        PluginName = "Plugin list";

        EditorWidth = 520;
        EditorHeight = 320;
    }

    protected override UIElement CreateEditorUI()
    {
        loadButton = new TextButton("Load plugin", ShowAvailable);

        message = new FittedTextBlock
        {
            HorizontalAlignment = EHorizontalAlignment.Stretch,
            VerticalAlignment = EVerticalAlignment.Center,
            RequestTextWidth = false,
            TextColor = Layout.Current.Theme.MutedText,
        };

        var top = new HorizontalStack { HorizontalAlignment = EHorizontalAlignment.Stretch, ChildSpacing = Spacing };

        top.Children.Add(loadButton);
        top.Children.Add(message);

        rows = new VerticalStack { HorizontalAlignment = EHorizontalAlignment.Stretch, ChildSpacing = Spacing };

        var root = new VerticalStack
        {
            HorizontalAlignment = EHorizontalAlignment.Stretch,
            VerticalAlignment = EVerticalAlignment.Stretch,
            BackgroundColor = Layout.Current.Theme.Background,
            Padding = new LayoutPadding(Spacing, Spacing, Spacing, Spacing),
            ChildSpacing = Spacing,
        };

        root.Children.Add(top);
        root.Children.Add(rows);

        ShowPlugins();

        return root;
    }

    protected override void EditorUpdate(float secondsElapsed)
    {
        if (getVersion() == shownVersion) return;

        ShowPlugins();

        Layout.Current.UpdateLayout();
    }

    void ShowPlugins()
    {
        shownVersion = getVersion();

        message!.Text = getMessage();

        rows!.Children.Clear();

        string[] plugins = getPlugins();

        for (int i = 0; i < plugins.Length; i++)
            rows.Children.Add(Row(plugins[i], i));
    }

    UIElement Row(string name, int index)
    {
        var row = new HorizontalStack { HorizontalAlignment = EHorizontalAlignment.Stretch, ChildSpacing = Spacing };

        row.Children.Add(new FittedTextBlock
        {
            Text = name,
            RequestTextWidth = false,
            HorizontalAlignment = EHorizontalAlignment.Stretch,
            VerticalAlignment = EVerticalAlignment.Center,
        });

        row.Children.Add(new TextButton("Open", () => open(index)));
        row.Children.Add(new TextButton("Fullscreen", () => toggleFullscreen(index)));
        row.Children.Add(new TextButton("Remove", () => remove(index)));

        return row;
    }

    void ShowAvailable()
    {
        string[] names = findAvailable();

        if (names.Length == 0)
        {
            message!.Text = "No plugins found";

            Layout.Current.UpdateLayout();

            return;
        }

        var items = new List<MenuItem>();

        for (int i = 0; i < names.Length; i++)
        {
            int index = i;

            items.Add(new ContextMenuItem { Text = names[i], SelectAction = () => load(index) });
        }

        Layout.Current.ShowPopup(new Menu(items), loadButton!.LayoutBounds);
    }
}
