using System.Text.Json.Nodes;
using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Tui;

namespace TauSharp.Cli.Interactive;

/// <summary>The application's own key bindings, and the user's <c>keybindings.json</c>.</summary>
static class AppKeys
{
    // Windows terminals keep some keys for themselves, also when the program runs in WSL.
    static readonly bool Wsl = Environment.GetEnvironmentVariable("WSL_DISTRO_NAME") is not null, Windows = OperatingSystem.IsWindows() || Wsl;

    static readonly (string Id, string[] Keys, string Description)[] Definitions =
    [
        ("app.interrupt", ["escape"], "Cancel or abort"),
        ("app.clear", ["ctrl+c"], "Clear the editor; twice exits"),
        ("app.exit", ["ctrl+d"], "Exit when the editor is empty"),
        ("app.suspend", OperatingSystem.IsWindows() ? [] : ["ctrl+z"], "Suspend to background"),
        ("app.editor.external", ["ctrl+g"], "Open external editor"),
        ("app.clipboard.pasteImage", Windows ? ["alt+v", "ctrl+v"] : ["ctrl+v"], "Paste image or text"),
        ("app.session.new", [], "Start a new session"),
        ("app.session.tree", [], "Open session tree"),
        ("app.session.fork", [], "Fork current session"),
        ("app.session.resume", [], "Resume a session"),
        ("app.session.togglePath", ["ctrl+p"], "Toggle session path display"),
        ("app.session.toggleSort", ["ctrl+s"], "Toggle session sort mode"),
        ("app.session.toggleNamedFilter", ["ctrl+n"], "Toggle named session filter"),
        ("app.session.rename", ["ctrl+r"], "Rename session"),
        ("app.session.delete", ["ctrl+d"], "Delete session"),
        ("app.session.deleteNoninvasive", ["ctrl+backspace"], "Delete session when the search is empty"),
        ("app.model.select", ["ctrl+l"], "Open model selector"),
        ("app.model.cycleForward", ["ctrl+p"], "Cycle to next model"),
        ("app.model.cycleBackward", Windows ? ["alt+p"] : ["shift+ctrl+p"], "Cycle to previous model"),
        ("app.models.save", ["ctrl+s"], "Save model selection"),
        ("app.thinking.cycle", ["shift+tab"], "Cycle thinking level"),
        ("app.thinking.save", ["ctrl+s"], "Save thinking level"),
        ("app.thinking.toggle", ["ctrl+t"], "Toggle thinking blocks"),
        ("app.tools.expand", ["ctrl+o"], "Toggle tool output"),
        ("app.message.copy", ["ctrl+x"], "Copy message"),
        ("app.message.followUp", Windows ? ["ctrl+q"] : ["alt+enter"], "Queue follow-up message"),
        ("app.message.dequeue", Windows ? ["alt+q"] : ["alt+up"], "Restore queued messages"),
        ("app.tree.foldOrUp", ["ctrl+left", "alt+left"], "Fold tree branch or move up"),
        ("app.tree.unfoldOrDown", ["ctrl+right", "alt+right"], "Unfold tree branch or move down"),
        ("app.tree.editLabel", ["shift+l"], "Edit tree label"),
        ("app.tree.toggleLabelTimestamp", ["shift+t"], "Toggle tree label timestamps"),
        ("app.tree.filter.default", ["ctrl+d"], "Tree filter: default"),
        ("app.tree.filter.noTools", ["ctrl+t"], "Tree filter: hide tool results"),
        ("app.tree.filter.userOnly", ["ctrl+u"], "Tree filter: user messages"),
        ("app.tree.filter.labeledOnly", ["ctrl+l"], "Tree filter: labeled entries"),
        ("app.tree.filter.all", ["ctrl+a"], "Tree filter: everything"),
        ("app.tree.filter.cycleForward", ["ctrl+o"], "Next tree filter"),
        ("app.tree.filter.cycleBackward", ["shift+ctrl+o"], "Previous tree filter"),
        ("app.models.enableAll", ["ctrl+a"], "Enable all models"),
        ("app.models.clearAll", ["ctrl+x"], "Clear all models"),
        ("app.models.toggleProvider", ["ctrl+p"], "Toggle the provider's models"),
        ("app.models.reorderUp", ["alt+up"], "Move model up"),
        ("app.models.reorderDown", ["alt+down"], "Move model down"),
    ];

    static readonly Dictionary<string, string[]> WindowsDefaults = new()
    {
        [TuiKeybindings.EditorUndo] = [Wsl ? "alt+z" : "ctrl+z"], [TuiKeybindings.AltScreenSearch] = ["ctrl+f"],
        [TuiKeybindings.AltScreenPreviousPrompt] = ["ctrl+up"], [TuiKeybindings.AltScreenNextPrompt] = ["ctrl+down"],
    };

    /// <summary>Sets up all bindings. Returns what is wrong with the user's file.</summary>
    public static List<string> Load(string agentDir)
    {
        var all = TuiKeybindings.Definitions.Select(d => Windows && WindowsDefaults.TryGetValue(d.Key, out var keys) ? KeyValuePair.Create(d.Key, new KeybindingDefinition(keys, d.Value.Description)) : d)
            .Concat(Definitions.Select(d => KeyValuePair.Create(d.Id, new KeybindingDefinition(d.Keys, d.Description))));
        var user = new Dictionary<string, IReadOnlyList<string>>(); var problems = new List<string>();
        var file = Path.Combine(agentDir, "keybindings.json");
        if (File.Exists(file))
            try
            {
                foreach (var (id, v) in Json.ParseObject(File.ReadAllText(file)) ?? throw new FormatException("expected an object"))
                    user[id] = v is JsonArray a ? [.. a.Select(x => x.Str()).OfType<string>()] : v.Str() is { } s ? [s] : [];
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or IOException or FormatException) { problems.Add($"{AppPaths.Display(file)}: {e.Message}"); }
        Keybindings.Current = new(all, user);
        problems.AddRange(Keybindings.Current.Conflicts.Select(c => $"{AppPaths.Display(file)}: {c.Key} is bound to {string.Join(" and ", c.Keybindings)}"));
        return problems;
    }

    public static bool Is(this KeyEvent key, string id) => Keybindings.Current.Matches(key, id);

    /// <summary>The keys of an action for display, such as <c>ctrl+o</c>.</summary>
    public static string Text(string id) => string.Join("/", Keybindings.Current.GetKeys(id).Select(Format));
    static string Format(string key) => OperatingSystem.IsMacOS() ? key.Replace("alt+", "option+") : key;
}
