using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.Remote;

namespace TauSharp.Mobile.ViewModels;

public sealed record RowViewModel(Row Row, string? Folder, IRelayCommand Open)
{
    public string Title => Row.Title;
    /// <summary>What needs the user is worth more than the time.</summary>
    public string? Detail => Folder is not null && Row.When.Length > 0 ? $"{Folder}, {Row.When}" : Folder ?? (Row.When.Length > 0 ? Row.When : null);
    public bool HasDetail => Detail is not null;
    public bool IsWorking => Row is { IsWorking: true, NeedsYou: false };
    public bool NeedsYou => Row.NeedsYou || Row.Waiting > 0;
    public string Asks => Row.Waiting > 1 ? $"{Row.Waiting} questions" : "Asks you";
    public bool IsUnread => Row.IsUnread && !NeedsYou;
    public bool IsQuiet => !IsWorking && !NeedsYou && !IsUnread;
}

/// <param name="New">Null when nothing can be started here.</param>
public sealed record SectionViewModel(string Title, IReadOnlyList<RowViewModel> Rows, IRelayCommand? New, string? Empty)
{
    public bool CanStart => New is not null;
    public string NewLabel => $"New in {Title}";
    public bool ShowsEmpty => Rows.Count == 0 && Empty is not null;
}

/// <summary>All projects, conversations and sessions of the computer. What waits for the user comes first.</summary>
public sealed partial class HomeViewModel(AppViewModel app) : ObservableObject
{
    public ObservableCollection<SectionViewModel> Sections { get; } = [];
    [ObservableProperty] public partial bool IsLoading { get; private set; } = true;
    [ObservableProperty] public partial bool NeedsProvider { get; private set; }

    public void Clear() { Sections.Clear(); IsLoading = true; NeedsProvider = false; }

    public void Show(Overview o)
    {
        RowViewModel Of(Row row, string? folder = null) => new(row, folder, new RelayCommand(() => app.Open(row)));
        var next = new List<SectionViewModel>();
        var waiting = o.Projects.Select(p => (Row: p, Folder: "Project")).Concat(o.Conversations.Rows.Select(r => (Row: r, Folder: "Conversation"))).Concat(o.Folders.SelectMany(f => f.Rows.Select(r => (Row: r, Folder: f.Name))))
            .Where(r => r.Row.NeedsYou || r.Row.Waiting > 0).Select(r => Of(r.Row, r.Folder)).ToList();
        if (waiting.Count > 0) next.Add(new("Waiting for you", waiting, null, null));
        if (o.Projects.Count > 0) next.Add(new("Projects", [.. o.Projects.Select(p => Of(p))], null, null));
        next.Add(new(o.Conversations.Name, [.. o.Conversations.Rows.Select(r => Of(r))], o.CanStart ? new RelayCommand(() => app.StartNew(null, "")) : null, "Ask about anything. A conversation needs no folder."));
        next.AddRange(o.Folders.Select(f => new SectionViewModel(f.Name, [.. f.Rows.Select(r => Of(r))], o.CanStart ? new RelayCommand(() => app.StartNew(f.Id, f.Name)) : null, null)));
        // Sections that stay the same keep their controls, so that a list does not jump under a finger.
        for (var i = 0; i < next.Count; i++)
            if (i >= Sections.Count) Sections.Add(next[i]);
            else if (Sections[i].Title != next[i].Title || Sections[i].CanStart != next[i].CanStart || !Sections[i].Rows.Select(r => (r.Row, r.Folder)).SequenceEqual(next[i].Rows.Select(r => (r.Row, r.Folder)))) Sections[i] = next[i];
        while (Sections.Count > next.Count) Sections.RemoveAt(Sections.Count - 1);
        IsLoading = false;
        NeedsProvider = !o.CanStart;
    }
}
