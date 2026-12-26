using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.CodingAgent;
using TauSharp.Desktop.Hosting;
using TauSharp.Projects;

namespace TauSharp.Desktop.ViewModels;

/// <summary>The file that the user chose for an export.</summary>
/// <param name="Path">Null where the system does not tell it.</param>
public sealed record ExportTarget(string Name, string? Path, ExportFormat Format, Func<Task<Stream>> OpenAsync);

/// <summary>Renaming, exporting, deleting and ordering what the sidebar lists.</summary>
public sealed partial class MainViewModel
{
    // ---- Rename ----

    [RelayCommand] private void Rename(SidebarRow row) => row.IsRenaming = true;

    public async Task FinishRenameAsync(SidebarRow row, string name)
    {
        if (!row.IsRenaming) return;
        row.IsRenaming = false;
        name = ToolText.OneLine(name).Trim();
        if (name.Length == 0 || name == row.Label) return;
        if (row is ProjectRow p) RenameProject(p.Id, name);
        else if (row is SessionRow s) await RenameSessionAsync(s.Saved, s.Open, name);
    }

    /// <summary>Renames what is open: the project of a coordinator, or the session.</summary>
    private Task RenameAsync(SessionViewModel s, string name)
    {
        name = name.Trim();
        if (name.Length == 0) return Task.CompletedTask;
        if (_sides.TryGetValue(s, out var side)) { RenameProject(side.Id, name); return Task.CompletedTask; }
        return RenameSessionAsync(AllRows.FirstOrDefault(r => r.Open == s)?.Saved, s, name);
    }

    private void RenameProject(string id, string name)
    {
        try { if (_harness.Projects.Find(id) is { } store) _harness.Projects.Rename(store, name); }
        catch (Exception e) when (e is ProjectException or IOException or UnauthorizedAccessException) { Problem = e.Message; }
        RefreshProjects();
    }

    private async Task RenameSessionAsync(SavedSession? saved, SessionViewModel? open, string name)
    {
        try
        {
            if (saved is not null) await Task.Run(() => _harness.RenameSession(saved, name));
            // Nothing is written yet, so the name goes into the file with the first message.
            else if (open?.Conversation is { } c) c.Session.Name = name;
            else return;
            if (open is not null) open.Title = name;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _harness.Log.Write(LogKind.Notice, e, "Renaming a session"); Problem = $"The session could not be renamed: {e.Message}"; }
        await LoadAsync();
    }

    // ---- Export ----

    /// <summary>Asks where to save, with a suggested name without its extension. Null when the user cancels.</summary>
    public Func<string, Task<ExportTarget?>>? PickExportFile { get; set; }
    /// <summary>What was saved last, until the user dismisses it.</summary>
    [ObservableProperty] public partial ExportTarget? Exported { get; set; }
    [RelayCommand] private void DismissExported() => Exported = null;

    /// <summary>Whether the row has a conversation that something was said in.</summary>
    public bool CanExport(SidebarRow row) => row switch
    {
        SessionRow s => s.Saved is not null || s.Open is { IsNew: false },
        ProjectRow p => _coordinators.GetValueOrDefault(p.Id) is { IsNew: false } || CoordinatorFile(p) is not null,
        _ => false,
    };

    private string? CoordinatorFile(ProjectRow row) => State.Coordinators.GetValueOrDefault(row.Id) is { } f && File.Exists(f) ? f : null;

    [RelayCommand]
    private Task Export(SidebarRow row) => row switch
    {
        SessionRow s => ExportAsync(s.Title, s.Open, s.Saved?.File),
        ProjectRow p => ExportAsync(p.Name, _coordinators.GetValueOrDefault(p.Id), CoordinatorFile(p)),
        _ => Task.CompletedTask,
    };

    /// <summary>Exports the conversation that is in front.</summary>
    [RelayCommand] private Task ExportSession() => Session is { } s ? ExportAsync(s) : Task.CompletedTask;

    private Task ExportAsync(SessionViewModel s) => ExportAsync(s.Title, s, s.File);

    private async Task ExportAsync(string title, SessionViewModel? open, string? file)
    {
        (Exported, Problem) = (null, null);
        try
        {
            if (PickExportFile is null || await PickExportFile(SessionExport.FileName(title)) is not { } target) return;
            // The text comes first, so that a failure leaves a file that exists as it is.
            var text = await Task.Run(() => open?.Conversation is { } c ? c.Export(target.Format) : _harness.ExportSession(file ?? throw new InvalidOperationException("The conversation is still opening."), target.Format));
            await using (var stream = await target.OpenAsync()) await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text));
            Exported = target;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { _harness.Log.Write(LogKind.Notice, e, "Exporting a conversation"); Problem = $"The conversation could not be exported: {e.Message}"; }
    }

    // ---- Delete ----

    /// <summary>Projects that are being deleted. The timer must not show or open them meanwhile.</summary>
    private readonly HashSet<string> _deleting = [];

    [RelayCommand(AllowConcurrentExecutions = false)]
    private Task Delete(SidebarRow row) => row switch { ProjectRow p => DeleteProjectAsync(p), SessionRow s => DeleteSessionAsync(s), _ => Task.CompletedTask };

    private async Task DeleteSessionAsync(SessionRow row)
    {
        if (Confirm is null || !await Confirm($"Delete “{Short(row.Title)}”?", $"{(row.IsRunning ? "The agent is still working and stops. " : "")}The conversation is deleted from this computer for good. Files it changed stay as they are.")) return;
        if (row.Open is { } s) await CloseAsync(s);
        if (row.Saved is { } saved) await DeleteFileAsync(saved);
        await LoadAsync();
    }

    private async Task DeleteFileAsync(SavedSession saved)
    {
        try { await Task.Run(() => _harness.DeleteSession(saved)); if (State.Archived.Remove(saved.File)) State.Save(); if (Completed?.File == saved.File) Completed = null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _harness.Log.Write(LogKind.Notice, e, "Deleting a session"); Problem = $"The session could not be deleted: {e.Message}"; }
    }

    private async Task DeleteProjectAsync(ProjectRow row)
    {
        if (Confirm is null || _harness.Projects.Find(row.Id) is not { } store) return;
        try
        {
            var lost = await Task.Run(() => Worktrees.UncommittedAsync(store));
            var (threads, files, folders) = (store.ListThreads().Count, store.ListFiles().Count, store.Project.Directories);
            string[] parts = ["conversation", .. threads > 0 ? [Count(threads, "thread")] : Array.Empty<string>(), .. files > 0 ? [Count(files, "project file")] : Array.Empty<string>(), "rules"];
            var text = $"Its {string.Join(", ", parts)} and memory are deleted from this computer for good.";
            if (row.IsWorking) text += " Agents are still working and stop.";
            if (lost.Count > 0) text += $"\n\nThese threads have changes that are not committed, and lose them: {string.Join(", ", lost.Select(t => t.Label))}.";
            text += folders.Count > 0 ? $"\n\nYour own folder{(folders.Count > 1 ? "s stay" : " stays")} as {(folders.Count > 1 ? "they are" : "it is")}, with all branches: {string.Join(", ", folders)}" : "";
            if (!await Confirm($"Delete the project “{Short(row.Name)}”?", text)) return;

            _deleting.Add(row.Id);
            if (_coordinators.GetValueOrDefault(row.Id) is { } open) await CloseAsync(open);
            await Task.Run(() => _harness.Projects.DeleteAsync(store));
            // Without its project, the coordinator's conversation would turn up among the sessions.
            if (State.Coordinators.Remove(row.Id, out var file)) await DeleteFileAsync(new(file, "", "", default));
            State.ProjectOrder.Remove(row.Id);
            State.Save();
        }
        catch (Exception e) when (e is ProjectException or IOException or UnauthorizedAccessException) { _harness.Log.Write(LogKind.Notice, e, "Deleting a project"); Problem = $"The project could not be deleted: {e.Message}"; }
        finally { _deleting.Remove(row.Id); }
        RefreshProjects();
        await LoadAsync();
    }

    private static string Count(int n, string what) => n == 1 ? $"1 {what}" : $"{n} {what}s";
    private static string Short(string s) => s.Length > 60 ? s[..60] + "…" : s;

    // ---- Order ----

    private FolderGroup? GroupOf(SidebarRow row) => row is SessionRow s ? Folders.Prepend(Conversations).FirstOrDefault(g => g.All.Contains(s)) : null;

    /// <summary>The rows that this one can change places with, as the sidebar shows them.</summary>
    private IReadOnlyList<SidebarRow> Siblings(SidebarRow row) => row is ProjectRow ? Projects : row is SessionRow { IsArchived: true } ? Archived.Rows : GroupOf(row)?.Rows ?? (IReadOnlyList<SidebarRow>)[];

    /// <summary>A session has no place to remember until its first message is saved. Until then it stays on top. The archive keeps its own order.</summary>
    public bool CanMove(SidebarRow row) => row is not (SessionRow { Saved: null } or SessionRow { IsArchived: true });

    public bool CanMove(SidebarRow row, int step) => Neighbor(row, step) is not null;

    private SidebarRow? Neighbor(SidebarRow row, int step)
    {
        var rows = Siblings(row);
        var i = rows.ToList().IndexOf(row);
        return i >= 0 && CanMove(row) && rows.ElementAtOrDefault(i + step) is { } n && CanMove(n) ? n : null;
    }

    public void Move(SidebarRow row, int step) { if (Neighbor(row, step) is { } n) Move(row, n, step > 0); }

    /// <summary>Puts a row next to another one of the same list.</summary>
    public void Move(SidebarRow row, SidebarRow target, bool below)
    {
        if (row == target || !CanMove(row)) return;
        if (row is ProjectRow p && target is ProjectRow beside)
        {
            State.ProjectOrder = [.. Reorder(Projects, p, beside, below).Select(r => r.Id)];
            ArrangeProjects();
        }
        else if (row is SessionRow s && target is SessionRow next && GroupOf(s) is { } group && group.All.Contains(next))
        {
            var order = Reorder(group.All, s, next, below).Select(r => r.Saved?.File).OfType<string>().ToList();
            State.SessionOrder[group.Path] = order;
            group.Show(group.All.ToList(), order);
        }
        State.Save();
    }

    private static List<T> Reorder<T>(IEnumerable<T> rows, T row, T target, bool below) where T : class
    {
        var all = rows.Where(r => r != row).ToList();
        all.Insert(all.IndexOf(target) + (below ? 1 : 0), row);
        return all;
    }

    /// <summary>The user's order first. Projects that are not in it follow, by id.</summary>
    private void ArrangeProjects() =>
        Projects.Become([.. Projects.OrderBy(p => State.ProjectOrder.IndexOf(p.Id) is >= 0 and var i ? i : int.MaxValue).ThenBy(p => p.Id, StringComparer.Ordinal)]);

    /// <summary>Whether the user has put the sessions of this row's list in an order of their own.</summary>
    public bool HasOwnOrder(SidebarRow row) => GroupOf(row) is { } g && State.SessionOrder.ContainsKey(g.Path);

    public void SortByLatest(SidebarRow row)
    {
        if (GroupOf(row) is not { } g || !State.SessionOrder.Remove(g.Path)) return;
        g.Show([.. g.All.OrderByDescending(r => r.Saved?.UpdatedAt ?? DateTimeOffset.MaxValue)], null);
        State.Save();
    }
}
