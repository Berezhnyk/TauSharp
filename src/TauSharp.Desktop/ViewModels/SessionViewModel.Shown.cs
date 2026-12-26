using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace TauSharp.Desktop.ViewModels;

/// <summary>What the window shows of the transcript: every item, or one row for all steps of a turn.</summary>
public sealed partial class SessionViewModel
{
    /// <summary>Items shown at first. Text controls are costly, so older ones load on request.</summary>
    private const int PageSize = 80;
    private bool _paging;

    public ObservableCollection<TranscriptItem> Shown { get; } = [];
    [ObservableProperty] public partial bool HideSteps { get; set; }
    /// <summary>The steps since the last message, or null when there are none or they are not hidden.</summary>
    [ObservableProperty] public partial WorkItem? Work { get; private set; }
    /// <summary>Threads of this project that work now.</summary>
    [ObservableProperty] public partial int WorkingThreads { get; set; }

    public bool HasProgress => IsRunning || HideSteps && WorkingThreads > 0;
    public string Doing => !IsRunning ? "" : UI.WorkingMessage ?? Work?.Doing ?? "Working";
    /// <summary>The numbers after <see cref="Doing"/>.</summary>
    public string Progress => !HideSteps ? "" : string.Join(", ", new[] { Work is { IsLive: true } w ? w.Label : null, WorkingThreads > 0 ? $"{WorkItem.Count(WorkingThreads, "thread")} working" : null }.OfType<string>());

    /// <summary>What a phone gets. It has its own way to open the steps, so it does not follow what is open here.</summary>
    internal IList<TranscriptItem> ForPhone => HideSteps ? Shown.Where(i => !i.IsStep).ToList() : Items;

    partial void OnHideStepsChanged(bool value) { if (Items.Count > 0) ShowLatest([.. _older, .. Items]); ShowProgress(); }
    partial void OnWorkingThreadsChanged(int value) => ShowProgress();
    partial void OnIsRunningChanged(bool value) => ShowProgress();
    partial void OnWorkChanged(WorkItem? oldValue, WorkItem? newValue) { oldValue?.IsLive = false; ShowProgress(); }

    private void ShowProgress()
    {
        Work?.IsLive = IsRunning;
        OnPropertyChanged(nameof(HasProgress));
        OnPropertyChanged(nameof(Doing));
        OnPropertyChanged(nameof(Progress));
    }

    // ---- Pages ----

    /// <summary>Puts the end of the transcript into <see cref="Items"/> and the rest aside.</summary>
    private void ShowLatest(List<TranscriptItem> all)
    {
        var from = PageStart(all);
        Page(() =>
        {
            Items.Clear();
            _older.Clear();
            _older.AddRange(all[..from]);
            foreach (var i in all[from..]) Items.Add(i);
        });
    }

    [RelayCommand]
    internal void ShowOlder()
    {
        var from = PageStart(_older);
        Page(() =>
        {
            for (var i = _older.Count - 1; i >= from; i--) Items.Insert(0, _older[i]);
            _older.RemoveRange(from, _older.Count - from);
        });
    }

    private int PageStart(List<TranscriptItem> all)
    {
        if (!HideSteps) return Math.Max(0, all.Count - PageSize);
        // Hidden steps cost little. Whole turns keep their numbers right.
        var from = all.Count;
        for (var shown = 0; from > 0 && (shown < PageSize || !all[from].StartsTurn); from--) if (!all[from - 1].IsStep) shown++;
        return from;
    }

    private void Page(Action change)
    {
        _paging = true;
        try { change(); } finally { _paging = false; }
        OlderCount = HideSteps && _older.Count > 0 ? Math.Max(1, _older.Count(i => !i.IsStep)) : _older.Count;
        Shown.Clear();
        Work = null;
        foreach (var i in Items) Append(i);
    }

    // ---- One row for the steps of a turn ----

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Outside of paging, items only arrive at the end.
        if (!_paging && e.Action == NotifyCollectionChangedAction.Add) foreach (TranscriptItem i in e.NewItems!) Append(i);
    }

    private void Append(TranscriptItem item)
    {
        item.Work = null;
        if (HideSteps && item.StartsTurn) Work = null;
        if (HideSteps && item.IsStep)
        {
            if (Work is null) { var work = new WorkItem(ShowProgress); Shown.Add(work); Work = work; }
            Work.Add(item);
            if (!Work.IsExpanded) return;
        }
        Shown.Add(item);
    }

    /// <summary>Shows the steps of a turn where they happened, or hides them again.</summary>
    [RelayCommand]
    private void ToggleSteps(WorkItem? work)
    {
        if (work is null) return;
        var at = Shown.IndexOf(work);
        if (at < 0) return;
        work.IsExpanded = !work.IsExpanded;
        if (!work.IsExpanded)
        {
            for (var i = Shown.Count - 1; i > at; i--) if (Shown[i].Work == work) Shown.RemoveAt(i);
            return;
        }
        var left = work.Steps.Count;
        for (var i = Items.IndexOf(work.Steps[0]); left > 0; i++)
        {
            at++;
            if (Items[i].Work != work) continue;
            Shown.Insert(at, Items[i]);
            left--;
        }
    }
}
