using System.Text;
using System.Text.Json;

namespace TauSharp.Projects;

/// <summary>Finds and creates projects under one root, normally <c>~/.tausharp/agent/projects</c>.</summary>
public sealed class ProjectCatalog(string root, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    public string Root { get; } = Path.GetFullPath(root);

    public ProjectStore Create(string name, string? goal, IEnumerable<string> directories)
    {
        name = Text.OneLine(name, 80);
        if (name.Length == 0) throw new ProjectException("A project needs a name.");
        if (Find(name) is not null) throw new ProjectException($"A project named \"{name}\" already exists.");
        foreach (var directory in directories)
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) throw new ProjectException($"The folder {directory} does not exist. Choose a folder that exists before creating the project.");
        Directory.CreateDirectory(Root);
        var slug = Text.Slug(name, "project");
        var id = slug;
        for (var n = 2; Directory.Exists(Path.Combine(Root, id)); n++) id = $"{slug}-{n}";
        var store = new ProjectStore(Path.Combine(Root, id), _time);
        store.Initialize(new Project
        {
            Id = id,
            Name = name,
            Goal = string.IsNullOrWhiteSpace(goal) ? null : goal.Trim(),
            Directories = [.. directories.Select(Path.GetFullPath)],
            CreatedAt = _time.GetUtcNow(),
        });
        return store;
    }

    public IReadOnlyList<ProjectStore> List()
    {
        if (!Directory.Exists(Root)) return [];
        return [.. Directory.GetDirectories(Root)
            .Where(d => File.Exists(Path.Combine(d, "project.json")))
            .Order(StringComparer.Ordinal)
            .Select(d => new ProjectStore(d, _time))];
    }

    /// <summary>Matches an id exactly, then a name without regard to case.</summary>
    public ProjectStore? Find(string idOrName)
    {
        var all = List();
        return all.FirstOrDefault(p => p.Id == idOrName)
            ?? all.FirstOrDefault(p => string.Equals(p.Project.Name, idOrName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Projects that list this directory or one of its parents.</summary>
    public IReadOnlyList<ProjectStore> ForDirectory(string directory)
    {
        var full = Path.GetFullPath(directory);
        return [.. List().Where(p => !p.Project.Archived && p.Project.Directories.Any(d => Text.IsInside(d, full)))];
    }

    /// <summary>Changes only the name. The id, which others write to, stays.</summary>
    public void Rename(ProjectStore store, string name)
    {
        name = Text.OneLine(name, 80);
        if (name.Length == 0) throw new ProjectException("A project needs a name.");
        if (Find(name) is { } other && other.Id != store.Id) throw new ProjectException($"A project named \"{name}\" already exists.");
        store.UpdateProject(p => p with { Name = name });
    }

    /// <summary>Also deletes read-only files, such as git objects, which Windows refuses otherwise. Links are removed, not followed.</summary>
    internal static void DeleteTree(string root)
    {
        if (OperatingSystem.IsWindows())
            foreach (var f in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(root, recursive: true);
    }

    /// <summary>Deletes everything that is kept about the project. The person's directories and the threads' branches stay.</summary>
    public async Task DeleteAsync(ProjectStore store)
    {
        var repositories = store.ListThreads().Select(t => t.Repository).OfType<string>().Distinct().ToList();
        Delete(store);
        await Worktrees.PruneAsync(repositories);
    }

    public void Delete(ProjectStore store)
    {
        if (!Text.IsInside(Root, store.Root) || store.Root == Root)
            throw new ProjectException("That project is not in this catalog.");
        using (ProjectHostLock.TryAcquire(store.Root) ?? throw new ProjectException("The project is open. Close it before deleting it."))
        {
        }
        DeleteTree(store.Root);
    }
}

/// <summary>
/// All state of one project, as files. Every write goes through a cross-process lock and replaces
/// files atomically, because the host and each thread process share the directory.
/// </summary>
public sealed class ProjectStore
{
    public const int MaxInstructions = 16_000;
    private readonly TimeProvider _time;

    public ProjectStore(string root, TimeProvider? time = null)
    {
        Root = Path.GetFullPath(root);
        _time = time ?? TimeProvider.System;
        Memory = new MemoryStore(Path.Combine(Root, "memory"), Lock);
    }

    public string Root { get; }
    public string Id => Path.GetFileName(Root);
    public MemoryStore Memory { get; }
    public string FilesDirectory => Path.Combine(Root, "files");
    public string WorktreesDirectory => Path.Combine(Root, "worktrees");
    private string ProjectFile => Path.Combine(Root, "project.json");
    private string InstructionsFile => Path.Combine(Root, "instructions.md");
    private string EventsFile => Path.Combine(Root, "events.jsonl");
    private string CursorFile => Path.Combine(Root, "events.cursor");
    private string InboxFile => Path.Combine(Root, "inbox.jsonl");
    private string SchedulesFile => Path.Combine(Root, "schedules.json");
    public string ThreadDirectory(int id) => Path.Combine(Root, "threads", id.ToString());
    private string ThreadFile(int id) => Path.Combine(ThreadDirectory(id), "thread.json");
    private string TranscriptFile(int id) => Path.Combine(ThreadDirectory(id), "messages.jsonl");
    private string ActivityFile(int id) => Path.Combine(ThreadDirectory(id), "activity.jsonl");
    private string PulseFile(int id) => Path.Combine(ThreadDirectory(id), "pulse.json");

    internal void Initialize(Project project)
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(FilesDirectory);
        using (Lock()) WriteJson(ProjectFile, project);
        Memory.EnsureIndex(project);
    }

    public Project Project => ReadJson<Project>(ProjectFile) ?? throw new ProjectException("The project no longer exists.");

    public Project UpdateProject(Func<Project, Project> change)
    {
        using var _ = Lock();
        var next = change(Project);
        WriteJson(ProjectFile, next);
        return next;
    }

    public string Instructions
    {
        get => File.Exists(InstructionsFile) ? File.ReadAllText(InstructionsFile) : "";
        set
        {
            if (value.Length > MaxInstructions)
                throw new ProjectException($"Project instructions can hold {MaxInstructions} characters; this text has {value.Length}.");
            using var _ = Lock();
            WriteAtomic(InstructionsFile, value);
        }
    }

    // Threads

    public ProjectThread CreateThread(Func<int, ProjectThread> make)
    {
        using var _ = Lock();
        var project = Project;
        var thread = make(project.NextThread) with { CreatedAt = _time.GetUtcNow(), UpdatedAt = _time.GetUtcNow() };
        Directory.CreateDirectory(ThreadDirectory(thread.Id));
        WriteJson(ThreadFile(thread.Id), thread);
        WriteJson(ProjectFile, project with { NextThread = project.NextThread + 1 });
        return thread;
    }

    public ProjectThread? TryGetThread(int id) => ReadJson<ProjectThread>(ThreadFile(id));

    public ProjectThread GetThread(int id) =>
        TryGetThread(id) ?? throw new ProjectException($"There is no thread #{id} in this project.");

    public IReadOnlyList<ProjectThread> ListThreads()
    {
        var dir = Path.Combine(Root, "threads");
        if (!Directory.Exists(dir)) return [];
        return [.. Directory.GetDirectories(dir)
            .Select(d => int.TryParse(Path.GetFileName(d), out var id) ? TryGetThread(id) : null)
            .OfType<ProjectThread>()
            .OrderBy(t => t.Id)];
    }

    public ProjectThread UpdateThread(int id, Func<ProjectThread, ProjectThread> change)
    {
        using var _ = Lock();
        var current = GetThread(id);
        var next = change(current);
        if (ReferenceEquals(next, current)) return current;
        next = next with { UpdatedAt = _time.GetUtcNow() };
        WriteJson(ThreadFile(id), next);
        return next;
    }

    public void AppendTranscript(int id, Author from, string? name, string text)
    {
        using var _ = Lock();
        AppendLine(TranscriptFile(id), new TranscriptEntry(_time.GetUtcNow(), from, name, text));
    }

    public IReadOnlyList<TranscriptEntry> ReadTranscript(int id, int last = 20)
    {
        using var _ = Lock();
        return [.. ReadLines<TranscriptEntry>(TranscriptFile(id)).TakeLast(last)];
    }

    // Activity. It is written while a thread works, so that every program that reads the project sees the thread move.

    public void AppendActivity(int id, ActivityKind kind, string text, string? tool = null)
    {
        using var _ = Lock();
        AppendLine(ActivityFile(id), new ActivityEntry(_time.GetUtcNow(), kind, text, tool));
    }

    public IReadOnlyList<ActivityEntry> ReadActivity(int id, int last = 20)
    {
        using var _ = Lock();
        return [.. ReadLines<ActivityEntry>(ActivityFile(id)).TakeLast(last)];
    }

    /// <summary>What the thread does now, or null while it does not work.</summary>
    public ThreadPulse? ReadPulse(int id) => ReadJson<ThreadPulse>(PulseFile(id));

    public void WritePulse(int id, ThreadPulse? pulse)
    {
        if (pulse is not null) WriteJson(PulseFile(id), pulse);
        else File.Delete(PulseFile(id));
    }

    // Events. Delivery is at least once: the cursor moves after the host has handled an event.

    public void AppendEvent(ProjectEvent e)
    {
        using var _ = Lock();
        AppendLine(EventsFile, e with { At = _time.GetUtcNow() });
    }

    public IReadOnlyList<(ProjectEvent Event, long Next)> ReadEvents()
    {
        using var _ = Lock();
        if (!File.Exists(EventsFile)) return [];
        var cursor = File.Exists(CursorFile) && long.TryParse(File.ReadAllText(CursorFile), out var c) ? c : 0;
        using var stream = new FileStream(EventsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (cursor > stream.Length) cursor = 0;
        if (cursor == stream.Length) return [];
        stream.Position = cursor;
        var bytes = new byte[stream.Length - cursor];
        stream.ReadExactly(bytes);
        var result = new List<(ProjectEvent, long)>();
        var start = 0;
        for (int i; (i = Array.IndexOf(bytes, (byte)'\n', start)) >= 0; start = i + 1)
        {
            if (TryParse<ProjectEvent>(Encoding.UTF8.GetString(bytes, start, i - start)) is { } e) result.Add((e, cursor + i + 1));
        }
        return result;
    }

    public void AdvanceEvents(long cursor)
    {
        using var _ = Lock();
        WriteAtomic(CursorFile, cursor.ToString());
    }

    // Messages for the coordinator that no conversation has received yet.

    public void AddToInbox(InboxItem item)
    {
        using var _ = Lock();
        AppendLine(InboxFile, item);
    }

    public IReadOnlyList<InboxItem> ReadInbox()
    {
        using var _ = Lock();
        return [.. ReadLines<InboxItem>(InboxFile)];
    }

    public void RemoveFromInbox(int count)
    {
        using var _ = Lock();
        var rest = ReadLines<InboxItem>(InboxFile).Skip(count).Select(i => JsonSerializer.Serialize(i, Json.Line) + "\n");
        WriteAtomic(InboxFile, string.Concat(rest));
    }

    // Schedules

    public IReadOnlyList<Schedule> Schedules => ReadJson<List<Schedule>>(SchedulesFile) ?? [];

    public Schedule AddSchedule(string title, string cron, string task)
    {
        CronExpression.Parse(cron);
        using var _ = Lock();
        var project = Project;
        var schedule = new Schedule { Id = project.NextSchedule, Title = Text.OneLine(title, 80), Cron = cron, Task = task, LastRun = _time.GetUtcNow() };
        WriteJson(SchedulesFile, Schedules.Append(schedule).ToList());
        WriteJson(ProjectFile, project with { NextSchedule = project.NextSchedule + 1 });
        return schedule;
    }

    /// <summary>Changes a schedule, or removes it when <paramref name="change"/> returns null.</summary>
    public void UpdateSchedule(int id, Func<Schedule, Schedule?> change)
    {
        using var _ = Lock();
        var all = Schedules.ToList();
        var index = all.FindIndex(s => s.Id == id);
        if (index < 0) throw new ProjectException($"There is no schedule {id}.");
        if (change(all[index]) is { } next) all[index] = next; else all.RemoveAt(index);
        WriteJson(SchedulesFile, all);
    }

    // Files

    public IReadOnlyList<string> ListFiles() => !Directory.Exists(FilesDirectory) ? [] :
        [.. Directory.EnumerateFiles(FilesDirectory, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Select(f => Path.GetRelativePath(FilesDirectory, f).Replace('\\', '/')).Order(StringComparer.Ordinal)];

    /// <summary>Copies a file into the project's files and returns its path there.</summary>
    public string AddFile(string source, string? folder = null)
    {
        if (!File.Exists(source)) throw new ProjectException($"There is no file at {source}.");
        var full = Path.GetFullPath(source);
        if (Text.IsInside(FilesDirectory, full)) return full;
        var target = Path.GetFullPath(Path.Combine(FilesDirectory, folder ?? "", Path.GetFileName(full)));
        if (!Text.IsInside(FilesDirectory, target)) throw new ProjectException("The target is outside the project's files.");
        using var _ = Lock();
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(full, target, overwrite: true);
        return target;
    }

    // Plumbing

    private readonly Lock _local = new();

    /// <summary>Serializes writers across threads and processes. Reentrant within one thread.</summary>
    internal IDisposable Lock()
    {
        _local.Enter();
        try
        {
            if (_depth++ == 0) _file = Acquire();
            return new Releaser(this);
        }
        catch
        {
            _depth--;
            _local.Exit();
            throw;
        }
    }

    private int _depth;
    private FileStream? _file;

    private FileStream Acquire()
    {
        var path = Path.Combine(Root, ".lock");
        for (var attempt = 0; ; attempt++)
        {
            if (!Directory.Exists(Root)) throw new ProjectException("The project no longer exists.");
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 500) { Thread.Sleep(20); }
        }
    }

    private sealed class Releaser(ProjectStore store) : IDisposable
    {
        private ProjectStore? _store = store;
        public void Dispose()
        {
            if (_store is not { } s) return;
            _store = null;
            if (--s._depth == 0) { s._file?.Dispose(); s._file = null; }
            s._local.Exit();
        }
    }

    internal static void WriteAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temp, content);
        // On Windows a reader that has the file open for a moment makes the replace fail.
        for (var attempt = 0; ; attempt++)
        {
            try { File.Move(temp, path, overwrite: true); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 50) { Thread.Sleep(10); }
        }
    }

    private static void WriteJson<T>(string path, T value) => WriteAtomic(path, JsonSerializer.Serialize(value, Json.Pretty));

    internal static T? ReadJson<T>(string path) where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json.Pretty); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 50) { Thread.Sleep(10); }
        }
    }

    private static void AppendLine<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.AppendAllText(path, JsonSerializer.Serialize(value, Json.Line) + "\n");
    }

    private static IEnumerable<T> ReadLines<T>(string path) where T : class =>
        !File.Exists(path) ? [] : File.ReadAllText(path).Split('\n').Select(TryParse<T>).OfType<T>();

    private static T? TryParse<T>(string line) where T : class
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try { return JsonSerializer.Deserialize<T>(line, Json.Line); }
        catch (JsonException) { return null; } // A line cut short by a crash.
    }
}

/// <summary>Held by the one process that runs a project's threads, or that shows a conversation.</summary>
public sealed class ProjectHostLock : IDisposable
{
    private readonly FileStream _stream;
    private ProjectHostLock(FileStream stream) => _stream = stream;

    public static ProjectHostLock? TryAcquire(string projectRoot)
    {
        try { return new(new FileStream(Path.Combine(projectRoot, ".host"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Dispose() => _stream.Dispose();
}
