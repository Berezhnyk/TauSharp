using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.CodingAgent;
using TauSharp.Desktop.Hosting;

namespace TauSharp.Desktop.ViewModels;

public sealed record LogFact(string Name, string Value);

/// <summary>One event of the log. Its details open in place.</summary>
public sealed partial class LogRow(LogEntry entry) : ObservableObject
{
    public LogEntry Entry => entry;
    public string When { get; } = entry.At.ToLocalTime() is var t && t.Date == DateTime.Today ? t.ToString("HH:mm:ss") : t.ToString("d MMM HH:mm");
    public string Kind { get; } = LogExport.Name(entry.Kind);
    public string Icon => entry.Level switch { LogLevel.Error => "circle-alert", LogLevel.Warning => "triangle-alert", _ => entry.Kind == LogKind.Slow ? "clock" : "info" };
    public bool IsError => entry.Level == LogLevel.Error;
    public string Summary { get; } = ToolText.OneLine(entry.Kind is LogKind.Slow or LogKind.Tool && entry.Action is { } a ? a : entry.Message);
    public string? Took { get; } = entry.DurationMs is { } ms ? LogExport.Duration(ms) : null;
    public IReadOnlyList<LogFact> Facts { get; } =
    [
        .. new (string, string?)[]
        {
            ("Message", entry.Message), ("Doing", entry.Action), ("Model", entry.Model), ("Folder", entry.Folder), ("Session", entry.Session), ("Program", entry.Program), ("Details", entry.Stack),
        }.Where(f => !string.IsNullOrEmpty(f.Item2)).Select(f => new LogFact(f.Item1, f.Item2!)),
    ];
    [ObservableProperty] public partial bool IsOpen { get; set; }

    public bool Matches(string word) => new[] { Kind, entry.Message, entry.Action, entry.Model, entry.Folder, entry.Session, entry.Stack }.Any(t => t?.Contains(word, StringComparison.OrdinalIgnoreCase) == true);
}

/// <param name="Kind">Null shows all events.</param>
public sealed record LogFilter(string Label, LogKind? Kind) { public override string ToString() => Label; }

/// <summary>TauSharp's own log, newest first, and its export as one text file.</summary>
public sealed partial class LogsViewModel : ObservableObject
{
    /// <summary>The export has all events. A list this long is enough to look through.</summary>
    private const int Shown = 1000;
    private readonly IHarness _harness;
    private List<LogRow> _all = [];
    private int _total;
    private bool _filling;

    public LogsViewModel(IHarness harness)
    {
        _harness = harness;
        Filters = [new("All events", null)];
        Filter = Filters[0];
    }

    public string Directory => _harness.Log.Directory;
    public string Note { get; } = "Your messages and the model's answers are not logged, and keys, tokens and passwords are left out. Folder and file names, commands and error messages are in the file, so check it before you share it.";
    /// <summary>Asks where to save, by suggested name. Null when the user changed their mind.</summary>
    public Func<string, Task<Stream?>>? OpenExport { get; set; }

    public ObservableCollection<LogRow> Rows { get; } = [];
    public ObservableCollection<LogFilter> Filters { get; }
    [ObservableProperty] public partial LogFilter? Filter { get; set; }
    [ObservableProperty] public partial string Query { get; set; } = "";
    [ObservableProperty] public partial string? Empty { get; private set; }
    [ObservableProperty] public partial string? More { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }
    [ObservableProperty] public partial string? Done { get; private set; }
    partial void OnFilterChanged(LogFilter? value) { if (!_filling) Apply(); }
    partial void OnQueryChanged(string value) => Apply();

    [RelayCommand]
    public async Task LoadAsync()
    {
        (Error, Done) = (null, null);
        try
        {
            (_all, _total) = await Task.Run(() =>
            {
                var entries = _harness.Log.Read();
                return (entries.Reverse().Take(Shown).Select(e => new LogRow(e)).ToList(), entries.Count);
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Error = $"The log could not be read: {e.Message}"; return; }
        More = _total > _all.Count ? $"The latest {_all.Count:N0} of {_total:N0} events. The export has all of them." : null;
        var kind = Filter?.Kind;
        // The box drops its selection while the list changes, which must not count as a choice.
        _filling = true;
        Filters.Clear();
        Filters.Add(new("All events", null));
        foreach (var g in _all.GroupBy(r => r.Entry.Kind).OrderBy(g => g.Key)) Filters.Add(new($"{LogExport.Name(g.Key)} ({g.Count()})", g.Key));
        Filter = Filters.FirstOrDefault(f => f.Kind == kind) ?? Filters[0];
        _filling = false;
        Apply();
    }

    private void Apply()
    {
        var words = Query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Rows.Clear();
        foreach (var r in _all.Where(r => (Filter?.Kind is not { } kind || r.Entry.Kind == kind) && words.All(r.Matches))) Rows.Add(r);
        Empty = Rows.Count > 0 ? null : _all.Count == 0 ? "Nothing logged yet." : "No event matches.";
    }

    [RelayCommand] private void Toggle(LogRow row) => row.IsOpen = !row.IsOpen;

    [RelayCommand]
    private async Task ExportAsync()
    {
        (Error, Done) = (null, null);
        var now = DateTimeOffset.Now;
        try
        {
            var stream = await (OpenExport?.Invoke(LogExport.FileName(now)) ?? Task.FromResult<Stream?>(null));
            if (stream is null) return;
            await using (stream) await Task.Run(async () => await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(_harness.ExportLog(now))));
            Done = "The log is saved.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Error = $"The log could not be saved: {e.Message}"; }
    }
}
