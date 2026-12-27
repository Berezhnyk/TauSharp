using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.Remote;

namespace TauSharp.Mobile.ViewModels;

/// <param name="Place">Where it belongs, in lists that mix several places.</param>
public sealed record RowViewModel(Row Row, string? Place, IRelayCommand Open)
{
    public string Title => Row.Title;
    public string When => Row.When;
    public bool HasPlace => Place is not null;
    public bool IsWorking => Row is { IsWorking: true, NeedsYou: false };
    public bool NeedsYou => Row.NeedsYou || Row.Waiting > 0;
    public string Asks => Row.Waiting > 1 ? $"{Row.Waiting} questions" : "Asks you";
    public bool IsUnread => Row.IsUnread && !NeedsYou && !IsWorking;
    /// <summary>What happens now is worth more than the time.</summary>
    public bool ShowsWhen => !IsWorking && !NeedsYou && Row.When.Length > 0;
}

/// <param name="New">Null when nothing can be started here.</param>
public sealed record SectionViewModel(string Title, IReadOnlyList<RowViewModel> Rows, IRelayCommand? New, string? Empty)
{
    public bool CanStart => New is not null;
    public string NewLabel => $"New in {Title}";
    public bool ShowsEmpty => Rows.Count == 0 && Empty is not null;
}

/// <summary>The first page, where the user writes what they want, and the list of everything on the computer.</summary>
public sealed partial class HomeViewModel(AppViewModel app) : ComposerViewModel(app)
{
    private const int Few = 5;
    private Overview? _overview;
    private string? _model, _effort;

    /// <summary>Null for a conversation without a folder.</summary>
    public RowGroup? Folder { get; private set; }
    public string PlaceName => Folder?.Name ?? "No folder";
    public string PlaceIcon => Folder is null ? "message-square" : "folder";
    /// <summary>The same words as in the desktop app.</summary>
    public string Heading => Folder is null ? "What do you want to talk about?" : $"What should happen in {Folder.Name}?";
    public override string Hint => "Write a message";

    /// <summary>What needs the user, what works, and the latest, from everywhere.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasRecent))] public partial IReadOnlyList<RowViewModel> Recent { get; private set; } = [];
    public bool HasRecent => Recent.Count > 0;
    /// <summary>Stands in place of the latest when there are none.</summary>
    [ObservableProperty] public partial string NoRecent { get; private set; } = "";

    /// <summary>What the user completed on the computer.</summary>
    public ObservableCollection<RowViewModel> Archived { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasArchived))] public partial int ArchivedCount { get; private set; }
    public bool HasArchived => ArchivedCount > 0;
    /// <summary>Set when the computer has more than it sends.</summary>
    [ObservableProperty] public partial string? MoreArchived { get; private set; }
    /// <summary>TauSharp there is too old to send what is archived.</summary>
    [ObservableProperty] public partial bool HidesArchive { get; private set; }
    public ObservableCollection<SectionViewModel> Sections { get; } = [];
    [ObservableProperty] public partial bool IsLoading { get; private set; } = true;
    [ObservableProperty] public partial bool NeedsProvider { get; private set; }
    [ObservableProperty] public partial bool CanChoosePlace { get; private set; }
    /// <summary>The user chose where to write, so the message box takes the keyboard.</summary>
    public event Action? WriteHere;

    public void Clear()
    {
        Sections.Clear();
        ShowArchived(null);
        HidesArchive = false;
        (Recent, IsLoading, NeedsProvider, CanChoosePlace, Draft, _overview, _model, _effort) = ([], true, false, false, "", null, null, null);
        WriteIn(null, false);
    }

    public void Show(Overview o)
    {
        _overview = o;
        RowViewModel Of(Row row, string? place = null) => new(row, place, new RelayCommand(() => App.Open(row)));
        IRelayCommand? New(RowGroup? folder) => o.CanStart ? new RelayCommand(() => WriteIn(folder, true)) : null;

        var recent = Latest(o).Select(r => Of(r.Row, r.Place)).ToList();
        if (!Recent.Select(r => (r.Row, r.Place)).SequenceEqual(recent.Select(r => (r.Row, r.Place)))) Recent = recent;

        var next = new List<SectionViewModel>();
        if (o.Projects.Count > 0) next.Add(new("Projects", [.. o.Projects.Select(p => Of(p))], null, null));
        next.Add(new(o.Conversations.Name, [.. o.Conversations.Rows.Select(r => Of(r))], New(null), "Ask about anything. A conversation needs no folder."));
        next.AddRange(o.Folders.Select(f => new SectionViewModel(f.Name, [.. f.Rows.Select(r => Of(r))], New(f), "Nothing here right now.")));
        // Sections that stay the same keep their controls, so that a list does not jump under a finger.
        for (var i = 0; i < next.Count; i++)
            if (i >= Sections.Count) Sections.Add(next[i]);
            else if (Sections[i].Title != next[i].Title || Sections[i].CanStart != next[i].CanStart || !Sections[i].Rows.Select(r => r.Row).SequenceEqual(next[i].Rows.Select(r => r.Row))) Sections[i] = next[i];
        while (Sections.Count > next.Count) Sections.RemoveAt(Sections.Count - 1);
        ShowArchived(o.Archived);
        HidesArchive = o.Archived is null;
        // An older computer may have an archive that it does not tell of.
        NoRecent = HasArchived ? "Nothing recent. What you completed is in Archived." : HidesArchive || next.Any(s => s.Rows.Count > 0) ? "Nothing recent." : "Nothing here yet.";
        (IsLoading, NeedsProvider, CanChoosePlace) = (false, !o.CanStart, o.Folders.Count > 0);
        // The folder may be gone from the computer's list.
        if (Folder is { } folder) WriteIn(o.Folders.FirstOrDefault(f => f.Id == folder.Id), false);
        SendCommand.NotifyCanExecuteChanged();
    }

    private void ShowArchived(RowGroup? archived)
    {
        var rows = archived?.Rows ?? [];
        // Row by row, so that the list stays where the user scrolled to.
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (i < Archived.Count && Archived[i].Row == row) continue;
            var next = new RowViewModel(row, PlaceOf(row), new RelayCommand(() => App.Open(row)));
            if (i < Archived.Count) Archived[i] = next; else Archived.Add(next);
        }
        while (Archived.Count > rows.Count) Archived.RemoveAt(Archived.Count - 1);
        var more = archived?.More ?? 0;
        (ArchivedCount, MoreArchived) = (rows.Count + more, more > 0 ? $"{more} older ones are on the computer." : null);
    }

    private static string PlaceOf(Row row) => row.Folder ?? "Conversation";

    private static IEnumerable<(Row Row, string Place)> Latest(Overview o)
    {
        var projects = o.Projects.Where(p => p.NeedsYou || p.Waiting > 0 || p.IsWorking).Select((p, i) => (Row: p, Place: "Project", Index: i));
        var others = o.Folders.Select(f => (f.Name, f.Rows)).Prepend(("Conversation", o.Conversations.Rows)).SelectMany(g => g.Rows.Select((r, i) => (Row: r, Place: g.Item1, Index: i)))
            // One that goes on stays archived until its first new message is saved.
            .Concat((o.Archived?.Rows ?? []).Where(r => r.IsWorking || r.NeedsYou).Select((r, i) => (Row: r, Place: PlaceOf(r), Index: i))).ToList();
        // A session without a time is still empty. Older computers send no time to sort by, and then the latest of each folder come first.
        var all = projects.Concat(others.Where(r => r.Row.When.Length > 0 || r.Row.IsWorking || r.Row.NeedsYou))
            .OrderBy(r => r.Row.NeedsYou || r.Row.Waiting > 0 ? 0 : r.Row.IsWorking ? 1 : r.Row.IsUnread ? 2 : 3).ThenByDescending(r => r.Row.At).ThenBy(r => r.Index).ToList();
        return all.Take(Math.Max(Few, all.Count(r => r.Row.NeedsYou || r.Row.Waiting > 0))).Select(r => (r.Row, r.Place));
    }

    private void WriteIn(RowGroup? folder, bool focus)
    {
        var isNew = folder?.Id != Folder?.Id;
        Folder = folder;
        if (isNew) { OnPropertyChanged(nameof(PlaceName)); OnPropertyChanged(nameof(PlaceIcon)); OnPropertyChanged(nameof(Heading)); }
        if (!focus) return;
        App.ShowHome();
        WriteHere?.Invoke();
    }

    [RelayCommand]
    private void ChoosePlace()
    {
        if (_overview is not { } o) return;
        App.Show(new("Where", [new(null, [new("No folder", "A conversation about anything", Folder is null, () => WriteIn(null, false)),
            .. o.Folders.Select(f => new SheetOption(f.Name, null, f.Id == Folder?.Id, () => WriteIn(f, false)))])]));
    }

    public void ModelsChanged() => ShowChoice(App.Models?.Models.Any(m => m.Id == _model) == true ? _model : App.Models?.Default, _effort, "Choose a model");

    protected override void OnChoose(ModelOption? model, string? effort)
    {
        (_model, _effort) = (model?.Id ?? _model, effort ?? _effort);
        ModelsChanged();
    }

    protected override bool CanSend => base.CanSend && !NeedsProvider;

    protected override void OnSend(string text)
    {
        if (!App.StartNew(Folder?.Id, text, Model?.Id, Effort)) { App.Tell("Not connected. Your message is still here."); return; }
        // The next one starts with the computer's defaults again, as in the desktop app.
        (Draft, _model, _effort) = ("", null, null);
        ModelsChanged();
    }
}
