using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.Desktop.Hosting;

namespace TauSharp.Desktop.ViewModels;

/// <summary>What the user can open, rename, delete and move in the sidebar.</summary>
public abstract partial class SidebarRow : ObservableObject
{
    public abstract string Label { get; }
    [ObservableProperty] public partial bool IsSelected { get; set; }
    [ObservableProperty] public partial bool NeedsYou { get; set; }
    [ObservableProperty] public partial bool IsRenaming { get; set; }
}

public sealed partial class SessionRow : SidebarRow
{
    public required string Cwd { get; init; }
    public SavedSession? Saved { get; set; }
    /// <summary>Set while the session is open in this window.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsOpen))] public partial SessionViewModel? Open { get; set; }
    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial string When { get; set; } = "";
    [ObservableProperty] public partial bool IsRunning { get; set; }
    /// <summary>The agent finished while another session was in front.</summary>
    [ObservableProperty] public partial bool IsUnread { get; set; }
    /// <summary>The user completed it.</summary>
    [ObservableProperty] public partial bool IsArchived { get; set; }
    public bool IsOpen => Open is not null;
    public override string Label => Title;
}

public sealed partial class ProjectRow : SidebarRow
{
    public required string Id { get; init; }
    [ObservableProperty] public partial string Name { get; set; } = "";
    /// <summary>The full working folder(s), shown in the row's tooltip so a project is never just a name.</summary>
    [ObservableProperty] public partial string Folder { get; set; } = "";
    [ObservableProperty] public partial int Waiting { get; set; }
    [ObservableProperty] public partial bool IsWorking { get; set; }
    public override string Label => Name;
}

public sealed partial class FolderGroup(string path) : ObservableObject
{
    private const int Short = 6;
    public string Path => path;
    public string Name { get; } = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } n ? n : path;
    public ObservableCollection<SessionRow> Rows { get; } = [];
    public List<SessionRow> All { get; } = [];
    [ObservableProperty] public partial bool ShowAll { get; set; }
    [ObservableProperty] public partial int HiddenCount { get; set; }
    /// <summary>All sessions, hidden ones included.</summary>
    [ObservableProperty] public partial int Count { get; private set; }
    [RelayCommand] private void More() { ShowAll = true; Apply(); }

    /// <param name="rows">Latest first.</param>
    /// <param name="order">Session files in the user's order. What is not in it is new and comes first.</param>
    public void Show(IEnumerable<SessionRow> rows, List<string>? order)
    {
        var sorted = rows.OrderBy(r => r.Saved is null || order is null ? -1 : order.IndexOf(r.Saved.File)).ToList();
        All.Clear();
        All.AddRange(sorted);
        Apply();
    }

    public void Apply()
    {
        // Open sessions always show, so that a running one cannot hide.
        var shown = All.Where((r, i) => ShowAll || i < Short || r.IsOpen).ToList();
        Rows.Become(shown);
        Count = All.Count;
        HiddenCount = All.Count - shown.Count;
    }
}

internal static class Rows
{
    /// <summary>Changes only what differs, so that the other rows keep their controls and the keyboard focus.</summary>
    public static void Become<T>(this ObservableCollection<T> rows, IReadOnlyList<T> wanted)
    {
        for (var i = rows.Count - 1; i >= 0; i--) if (!wanted.Contains(rows[i])) rows.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
        {
            var at = rows.IndexOf(wanted[i]);
            if (at < 0) rows.Insert(i, wanted[i]);
            else if (at != i) rows.Move(at, i);
        }
    }
}
