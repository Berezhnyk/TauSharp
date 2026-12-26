using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace TauSharp.Mobile.ViewModels;

public sealed record SheetOption(string Name, string? Detail, bool IsCurrent, Action Pick);
/// <param name="Title">Null for a list that needs no headings.</param>
public sealed record SheetGroup(string? Title, IReadOnlyList<SheetOption> Options);

public sealed record SheetHeading(string Text);
public sealed record SheetRow(string Name, string? Detail, bool IsCurrent, IRelayCommand Pick);

/// <summary>A list at the bottom of the screen to choose one thing from.</summary>
public sealed partial class SheetViewModel : ObservableObject
{
    /// <summary>More than this doesn't fit on the screen.</summary>
    private const int Many = 12;
    private readonly IReadOnlyList<SheetGroup> _groups;
    private readonly RelayCommand<SheetOption> _pick;

    public SheetViewModel(string title, IReadOnlyList<SheetGroup> groups, string? note = null)
    {
        (Title, _groups, Note) = (title, groups, note);
        _pick = new(o => { Closed?.Invoke(); o!.Pick(); });
        Rows = Find();
    }

    public string Title { get; }
    public string? Note { get; }
    public bool HasSearch => _groups.Sum(g => g.Options.Count) > Many;
    [ObservableProperty] public partial string Query { get; set; } = "";
    /// <summary>Headings and options in one list, so that a long one only makes controls for what is on the screen.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEmpty))] public partial IReadOnlyList<object> Rows { get; private set; }
    public bool IsEmpty => Rows.Count == 0 && _groups.Count > 0;
    public event Action? Closed;

    partial void OnQueryChanged(string value) => Rows = Find();

    private List<object> Find()
    {
        var words = Query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var rows = new List<object>();
        foreach (var g in _groups)
        {
            var found = g.Options.Where(o => words.All(w => $"{o.Name} {g.Title}".Contains(w, StringComparison.CurrentCultureIgnoreCase))).ToList();
            if (found.Count > 0 && g.Title is { } title) rows.Add(new SheetHeading(title));
            rows.AddRange(found.Select(o => new SheetRow(o.Name, o.Detail, o.IsCurrent, new RelayCommand(() => _pick.Execute(o)))));
        }
        return rows;
    }

    [RelayCommand] private void Close() => Closed?.Invoke();
}
