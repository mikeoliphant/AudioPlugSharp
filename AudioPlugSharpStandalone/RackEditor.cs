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
    readonly Func<int, bool> isLoaded;
    readonly Func<string[]> findAvailable;
    readonly Action<int> load;
    readonly Action<int> open;
    readonly Action<int> toggleFullscreen;
    readonly Action<int> remove;
    readonly Func<string?> getSession;
    readonly Func<string[]> findSessions;
    readonly Func<string, bool> sessionExists;
    readonly Action<string> loadSession;
    readonly Action<string> saveSession;
    readonly Action newSession;
    readonly Func<(int Serial, string? Text)> getPrompt;
    readonly Action<int, string?> answerPrompt;

    VerticalStack? rows;
    FittedTextBlock? message;
    TextButton? loadButton;
    TextButton? loadSessionButton;
    int shownVersion;
    int shownPrompt;

    public RackEditor(Func<int> getVersion, Func<string> getMessage, Func<string[]> getPlugins, Func<int, bool> isLoaded,
        Func<string[]> findAvailable, Action<int> load, Action<int> open, Action<int> toggleFullscreen, Action<int> remove,
        Func<string?> getSession, Func<string[]> findSessions, Func<string, bool> sessionExists, Action<string> loadSession,
        Action<string> saveSession, Action newSession, Func<(int Serial, string? Text)> getPrompt, Action<int, string?> answerPrompt)
    {
        this.newSession = newSession;
        this.getPrompt = getPrompt;
        this.answerPrompt = answerPrompt;
        this.getVersion = getVersion;
        this.getMessage = getMessage;
        this.getPlugins = getPlugins;
        this.isLoaded = isLoaded;
        this.findAvailable = findAvailable;
        this.load = load;
        this.open = open;
        this.toggleFullscreen = toggleFullscreen;
        this.remove = remove;
        this.getSession = getSession;
        this.findSessions = findSessions;
        this.sessionExists = sessionExists;
        this.loadSession = loadSession;
        this.saveSession = saveSession;

        PluginName = "Plugin list";

        EditorWidth = 520;
        EditorHeight = 320;
    }

    protected override UIElement CreateEditorUI()
    {
        loadButton = new TextButton("Load plugin", ShowAvailable) { HorizontalAlignment = EHorizontalAlignment.Left };
        loadSessionButton = new TextButton("Load session", ShowSessions);

        message = new FittedTextBlock
        {
            HorizontalAlignment = EHorizontalAlignment.Stretch,
            VerticalAlignment = EVerticalAlignment.Center,
            RequestTextWidth = false,
            TextColor = Layout.Current.Theme.MutedText,
        };

        var top = new HorizontalStack { HorizontalAlignment = EHorizontalAlignment.Stretch, ChildSpacing = Spacing };

        top.Children.Add(new TextButton("New", newSession));
        top.Children.Add(loadSessionButton);
        top.Children.Add(new TextButton("Save", Save));
        top.Children.Add(new TextButton("Save as", SaveAs));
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
        root.Children.Add(loadButton);

        ShowPlugins();

        return root;
    }

    protected override void EditorUpdate(float secondsElapsed)
    {
        if (getVersion() == shownVersion) return;

        ShowPlugins();

        Layout.Current.UpdateLayout();

        (int serial, string? text) = getPrompt();

        if ((text != null) && (serial != shownPrompt))
        {
            shownPrompt = serial;

            AskToSave(text);
        }
    }

    // Save / Don't save / Cancel, for the rack's question about unsaved changes.
    void AskToSave(string text)
    {
        Layout.Current.ShowPopup(new InputDialog(new TextBlock(text),
            new DialogInput { Text = "Save", Action = SaveAnswer, CloseOnInput = true, IsPrimary = true },
            new DialogInput { Text = "Don't save", Action = () => answerPrompt(PluginRack.AnswerDontSave, null), CloseOnInput = true },
            new DialogInput { Text = "Cancel", Action = () => answerPrompt(PluginRack.AnswerCancel, null), CloseOnInput = true, IsCancel = true }),
            closeOnOutsideClick: false, dimBehind: true);
    }

    // A session without a name asks for one first (cancelling that leaves things as they are).
    void SaveAnswer()
    {
        if (getSession() != null)
        {
            answerPrompt(PluginRack.AnswerSave, null);

            return;
        }

        AskName(name => answerPrompt(PluginRack.AnswerSave, name));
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

        if (isLoaded(index))
        {
            row.Children.Add(new TextButton("Open", () => open(index)));
            row.Children.Add(new TextButton("Fullscreen", () => toggleFullscreen(index)));
        }

        row.Children.Add(new TextButton("Remove", () => remove(index)));

        return row;
    }

    void ShowAvailable()
    {
        ShowMenu(findAvailable(), "No plugins found", loadButton!, (name, index) => load(index));
    }

    void ShowSessions()
    {
        ShowMenu(findSessions(), "No sessions saved", loadSessionButton!, (name, index) => loadSession(name));
    }

    void Save()
    {
        if (getSession() is string name) saveSession(name);
        else SaveAs();
    }

    void SaveAs()
    {
        AskName(saveSession);
    }

    // A session's name, then (if it's another session's) whether to replace that one.
    void AskName(Action<string> save)
    {
        Layout.Current.ShowTextInputPopup("Session name:", getSession() ?? "", text =>
        {
            string name = text.Trim();

            if (sessionExists(name) && !string.Equals(name, getSession(), StringComparison.OrdinalIgnoreCase))
                Layout.Current.ShowConfirmationPopup($"Replace the session {name}?", () => save(name), defaultToNo: true);
            else
                save(name);
        });
    }

    void ShowMenu(string[] names, string emptyText, UIElement button, Action<string, int> select)
    {
        if (names.Length == 0)
        {
            message!.Text = emptyText;

            Layout.Current.UpdateLayout();

            return;
        }

        var items = new List<MenuItem>();

        for (int i = 0; i < names.Length; i++)
        {
            int index = i;

            items.Add(new ContextMenuItem { Text = names[i], SelectAction = () => select(names[index], index) });
        }

        Layout.Current.ShowPopup(new Menu(items), button.LayoutBounds);
    }
}
