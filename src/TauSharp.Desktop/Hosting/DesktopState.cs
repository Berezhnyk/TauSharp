using System.Text.Json;
using System.Text.Json.Serialization;
using TauSharp.Ai;

namespace TauSharp.Desktop.Hosting;

public enum AppTheme { System, Light, Dark }
public enum TextSize { Small, Normal, Large }

/// <summary>What only the desktop app remembers, in <c>desktop.json</c> next to the shared settings.</summary>
public sealed class DesktopState
{
    [JsonConverter(typeof(JsonStringEnumConverter<AppTheme>))] public AppTheme Theme { get; set; }
    [JsonConverter(typeof(JsonStringEnumConverter<TextSize>))] public TextSize TextSize { get; set; } = TextSize.Normal;
    /// <summary>Conversations show one row for all thoughts and tool calls of a turn.</summary>
    public bool HideSteps { get; set; } = true;
    /// <summary>Closing the window leaves the app running with an icon in the tray.</summary>
    public bool KeepInTray { get; set; }
    public double Width { get; set; } = 1280;
    public double Height { get; set; } = 820;
    public bool Maximized { get; set; }
    public bool PanelOpen { get; set; } = true;
    /// <summary>Widths the user chose. Without one, the app picks it.</summary>
    public double? SidebarWidth { get; set; }
    public double? PanelWidth { get; set; }
    /// <summary>Folders the user opened, latest first.</summary>
    public List<string> Folders { get; set; } = [];
    /// <summary>Session file of each project's coordinator, by project id.</summary>
    public Dictionary<string, string> Coordinators { get; set; } = [];

    /// <summary>Ids of the projects in the order the user gave them.</summary>
    public List<string> ProjectOrder { get; set; } = [];
    /// <summary>Session files in the order the user gave them, by folder. A folder that is missing here shows the latest first.</summary>
    public Dictionary<string, List<string>> SessionOrder { get; set; } = [];

    /// <summary>Session files that the user completed, and when.</summary>
    public Dictionary<string, DateTimeOffset> Archived { get; set; } = [];

    [JsonIgnore] public string? Path { get; private set; }

    public static string PathIn(string agentDir) => System.IO.Path.Combine(agentDir, "desktop.json");

    public static DesktopState Load(string agentDir)
    {
        var path = PathIn(agentDir);
        DesktopState state;
        try { state = File.Exists(path) ? JsonSerializer.Deserialize<DesktopState>(File.ReadAllText(path)) ?? new() : new(); }
        // A damaged file only costs the window size and similar, so start fresh.
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { state = new(); }
        state.Path = path;
        return state;
    }

    public void Save()
    {
        if (Path is null) return;
        try { AtomicFile.WriteAllText(Path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* The app works without it. */ }
    }

    public void Remember(string folder)
    {
        Folders.RemoveAll(f => string.Equals(f, folder, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        Folders.Insert(0, folder);
        Save();
    }
}
