using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.Desktop.Hosting;

namespace TauSharp.Desktop.ViewModels;

/// <summary>What the user completed last, to take it back.</summary>
/// <param name="WasShown">It was in front, so taking it back opens it again.</param>
public sealed record CompletedSession(string Title, string File, bool WasShown);

/// <summary>Completing conversations and sessions, which moves them out of the way into the section "Archived".</summary>
public sealed partial class MainViewModel
{
    private static readonly TimeSpan UndoFor = TimeSpan.FromSeconds(8);
    private readonly HashSet<SessionRow> _completing = [];
    private IDisposable? _undo;

    /// <summary>Completed sessions of all folders, the last completed first.</summary>
    public FolderGroup Archived { get; } = new("");
    [ObservableProperty] public partial bool IsArchiveOpen { get; set; }
    [RelayCommand] private void ToggleArchive() => IsArchiveOpen = !IsArchiveOpen;

    /// <summary>Set for a few seconds after something was completed.</summary>
    [ObservableProperty] public partial CompletedSession? Completed { get; private set; }
    [RelayCommand] private void DismissCompleted() => Completed = null;

    partial void OnCompletedChanged(CompletedSession? value)
    {
        _undo?.Dispose();
        _undo = value is null ? null : DispatcherTimer.RunOnce(() => Completed = null, UndoFor);
    }

    /// <summary>A conversation that goes on after it was completed, here or in another program, is no longer archived.</summary>
    private bool IsArchived(SavedSession s) => State.Archived.TryGetValue(s.File, out var at) && s.UpdatedAt <= at;

    /// <summary>Completes the row, or moves it back when it is completed already.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task Complete(SessionRow row) => row.IsArchived ? RestoreAsync(row.Saved!.File) : CompleteAsync(row);

    /// <summary>The same for the session in front.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task CompleteSession()
    {
        if (Session is not { } s) return Task.CompletedTask;
        if (_sides.ContainsKey(s)) { Problem = "This is a project. To archive it with all its threads, send /project archive."; return Task.CompletedTask; }
        return AllRows.FirstOrDefault(r => r.Open == s) is { } row ? Complete(row) : Task.CompletedTask;
    }

    private async Task CompleteAsync(SessionRow row)
    {
        if (!_completing.Add(row)) return;
        try
        {
            var open = row.Open;
            string[] losses = [.. open?.IsRunning == true ? ["The agent is still working and stops."] : Array.Empty<string>(), .. open is not null && (open.Draft.Trim().Length > 0 || open.Attachments.Count > 0) ? ["The message you have not sent is lost."] : Array.Empty<string>()];
            if (losses.Length > 0 && Confirm is not null && !await Confirm($"Complete “{Short(row.Title)}”?", $"{string.Join(' ', losses)} The conversation so far is kept in Archived.")) return;

            var shown = open is not null && open == Session;
            // It leaves the list at once. Closing it can take a moment.
            if (row.Saved is { } saved) { State.Archived[saved.File] = DateTimeOffset.UtcNow; Arrange(_saved); }
            if (open is not null) await CloseAsync(open);
            row.Open = null;
            (row.IsRunning, row.NeedsYou, row.IsUnread) = (false, false, false);
            // Nothing was said in a session without a file, so it is only closed.
            if ((row.Saved?.File ?? open?.File) is { } file && File.Exists(file))
            {
                // Again, because an agent that was stopped has written its last message meanwhile.
                State.Archived[file] = DateTimeOffset.UtcNow;
                State.Save();
                Completed = new(Short(row.Title), file, shown);
            }
            await LoadAsync();
        }
        finally { _completing.Remove(row); }
    }

    private Task RestoreAsync(string file)
    {
        State.Archived.Remove(file);
        State.Save();
        if (Completed?.File == file) Completed = null;
        Arrange(_saved);
        return LoadAsync();
    }

    [RelayCommand]
    private async Task UndoComplete()
    {
        if (Completed is not { } last) return;
        await RestoreAsync(last.File);
        if (last.WasShown && Session is null && AllRows.FirstOrDefault(r => r.Saved?.File == last.File) is { } row) await OpenAsync(row, !IsSettings);
    }

    /// <summary>The row that takes the keyboard when this one leaves its list.</summary>
    public SidebarRow? Beside(SidebarRow row)
    {
        var rows = Siblings(row).ToList();
        var i = rows.IndexOf(row);
        return i < 0 ? null : rows.ElementAtOrDefault(i + 1) ?? rows.ElementAtOrDefault(i - 1);
    }
}
