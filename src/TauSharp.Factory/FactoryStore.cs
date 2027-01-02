using System.Globalization;
using Microsoft.Data.Sqlite;
using TauSharp.Projects;

namespace TauSharp.Factory;

/// <summary>Another process runs the jobs now, so this one may not change them any more.</summary>
internal sealed class NoLongerOwnerException() : Exception("Another TauSharp runs the jobs now.");

/// <summary>
/// The state of all jobs, in one SQLite file. Every process may read, add jobs and leave commands. The state of steps is
/// changed only by the owner, whose number is compared in the transaction of each change.
/// </summary>
internal sealed class FactoryStore : IDisposable
{
    public const string FileName = "factory.db";
    /// <summary>Each entry leads to the next version. Never change one that was released.</summary>
    private static readonly string[] Versions =
    [
        """
        CREATE TABLE meta (key TEXT PRIMARY KEY, value INTEGER NOT NULL) WITHOUT ROWID;
        INSERT INTO meta VALUES ('owner', 0);
        CREATE TABLE jobs (
          id INTEGER PRIMARY KEY AUTOINCREMENT, key TEXT NOT NULL, title TEXT NOT NULL, request TEXT NOT NULL, directory TEXT NOT NULL,
          conversation TEXT, rights TEXT NOT NULL, limits TEXT NOT NULL, allowed TEXT NOT NULL, plan_version INTEGER NOT NULL DEFAULT 1,
          created_at TEXT NOT NULL, finished_at TEXT);
        CREATE TABLE steps (
          job INTEGER NOT NULL REFERENCES jobs(id) ON DELETE CASCADE, name TEXT NOT NULL, position INTEGER NOT NULL, plan TEXT NOT NULL,
          plan_version INTEGER NOT NULL DEFAULT 1, state TEXT NOT NULL, activity TEXT, failures INTEGER NOT NULL DEFAULT 0,
          crashes INTEGER NOT NULL DEFAULT 0, start_over INTEGER NOT NULL DEFAULT 0, not_before TEXT, PRIMARY KEY (job, name)) WITHOUT ROWID;
        CREATE TABLE step_needs (
          job INTEGER NOT NULL, step TEXT NOT NULL, needs TEXT NOT NULL, PRIMARY KEY (job, step, needs),
          FOREIGN KEY (job, step) REFERENCES steps(job, name) ON DELETE CASCADE, FOREIGN KEY (job, needs) REFERENCES steps(job, name) ON DELETE CASCADE) WITHOUT ROWID;
        CREATE TABLE attempts (
          job INTEGER NOT NULL, step TEXT NOT NULL, number INTEGER NOT NULL, state TEXT NOT NULL, session_file TEXT, workspace TEXT, branch TEXT,
          repository TEXT, usage TEXT, result TEXT, error TEXT, started_at TEXT NOT NULL, ended_at TEXT, PRIMARY KEY (job, step, number),
          FOREIGN KEY (job, step) REFERENCES steps(job, name) ON DELETE CASCADE) WITHOUT ROWID;
        CREATE TABLE artifacts (
          job INTEGER NOT NULL, step TEXT NOT NULL, attempt INTEGER NOT NULL, name TEXT NOT NULL, type TEXT NOT NULL, size INTEGER NOT NULL, hash TEXT NOT NULL,
          PRIMARY KEY (job, step, attempt, name), FOREIGN KEY (job, step, attempt) REFERENCES attempts(job, step, number) ON DELETE CASCADE) WITHOUT ROWID;
        CREATE TABLE questions (
          id INTEGER PRIMARY KEY AUTOINCREMENT, job INTEGER NOT NULL REFERENCES jobs(id) ON DELETE CASCADE, step TEXT, kind TEXT NOT NULL, text TEXT NOT NULL,
          options TEXT NOT NULL, request_id TEXT, answer TEXT, delivered INTEGER NOT NULL DEFAULT 0, asked_at TEXT NOT NULL);
        CREATE INDEX questions_of_job ON questions(job);
        CREATE TABLE events (id INTEGER PRIMARY KEY AUTOINCREMENT, job INTEGER NOT NULL REFERENCES jobs(id) ON DELETE CASCADE, step TEXT, at TEXT NOT NULL, text TEXT NOT NULL);
        CREATE INDEX events_of_job ON events(job);
        CREATE TABLE commands (id INTEGER PRIMARY KEY AUTOINCREMENT, kind TEXT NOT NULL, job INTEGER NOT NULL, data TEXT, at TEXT NOT NULL);
        """,
    ];

    private readonly Lock _lock = new();
    private readonly SqliteConnection _db;
    private readonly TimeProvider _time;
    private long _owner;
    private bool _changing;

    public string Root { get; }
    public static bool Exists(string root) => File.Exists(Path.Combine(root, FileName));

    /// <summary>Opens the database, or creates it.</summary>
    /// <param name="lockHeld">The caller holds the lock of the owner, so that no older program uses the database.</param>
    /// <exception cref="FactoryException">The database can't be used. The message says why.</exception>
    public FactoryStore(string root, TimeProvider? time = null, bool lockHeld = false, IReadOnlyList<string>? versions = null)
    {
        (Root, _time) = (root, time ?? TimeProvider.System);
        versions ??= Versions;
        try
        {
            Directory.CreateDirectory(root);
            // Without a pool the file is free as soon as this is disposed, which Windows needs to delete it.
            _db = new(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, FileName), Pooling = false, ForeignKeys = true, DefaultTimeout = 15 }.ToString());
            try { Open(versions, lockHeld); }
            catch { _db.Dispose(); throw; }
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or DllNotFoundException or TypeInitializationException or BadImageFormatException)
        {
            throw new FactoryException($"Factory is off, because its database {Path.Combine(root, FileName)} can't be used: {e.GetBaseException().Message}", e);
        }
    }

    private void Open(IReadOnlyList<string> versions, bool lockHeld)
    {
        _db.Open();
        // Waits for other processes instead of failing at once.
        Run("PRAGMA busy_timeout = 15000; PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL;");
        var version = Number("PRAGMA user_version");
        if (version > versions.Count) throw new FactoryException("Factory is off, because a newer TauSharp has changed its database. Update this one to use it again.");
        if (version == versions.Count) return;
        ProjectHostLock? mine = null;
        try
        {
            if (version > 0)
            {
                if (!lockHeld && (mine = ProjectHostLock.TryAcquire(Root)) is null) throw new FactoryException("Factory needs to update its database. Close the other open TauSharp first.");
                var copy = Path.Combine(Root, $"factory-version-{version}.db");
                File.Delete(copy);
                using var save = Command("VACUUM INTO $to", ("to", copy));
                save.ExecuteNonQuery();
            }
            using var t = _db.BeginTransaction(deferred: false);
            // Another process may have been faster.
            for (var v = (int)Number("PRAGMA user_version"); v < versions.Count; v++) Run($"{versions[v]}\nPRAGMA user_version = {v + 1};");
            t.Commit();
        }
        finally { mine?.Dispose(); }
    }

    public void Dispose() { lock (_lock) _db.Dispose(); }

    // ---- SQL ----

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] values)
    {
        var c = _db.CreateCommand();
        c.CommandText = sql;
        foreach (var (name, value) in values) c.Parameters.AddWithValue("$" + name, value switch { null => DBNull.Value, Enum e => e.ToString(), DateTimeOffset t => Time(t), bool b => b ? 1 : 0, _ => value });
        return c;
    }
    private int Run(string sql, params (string, object?)[] values) { using var c = Command(sql, values); return c.ExecuteNonQuery(); }
    private long Number(string sql, params (string, object?)[] values) { using var c = Command(sql, values); return Convert.ToInt64(c.ExecuteScalar(), CultureInfo.InvariantCulture); }
    private List<T> List<T>(string sql, Func<SqliteDataReader, T> read, params (string, object?)[] values)
    {
        using var c = Command(sql, values);
        using var r = c.ExecuteReader();
        var all = new List<T>();
        while (r.Read()) all.Add(read(r));
        return all;
    }
    private static string? Text(SqliteDataReader r, string column) => r[column] as string;
    private static T Value<T>(SqliteDataReader r, string column) where T : struct, Enum => Enum.Parse<T>((string)r[column]);
    private static string Time(DateTimeOffset t) => t.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset? Time(SqliteDataReader r, string column) => r[column] is string s ? DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal) : null;
    private DateTimeOffset Now => _time.GetUtcNow();

    /// <summary>One short transaction. Everything in it happens, or nothing.</summary>
    private T Change<T>(Func<T> work, bool asOwner = true)
    {
        lock (_lock)
        {
            using var t = _db.BeginTransaction(deferred: false);
            if (asOwner && Number("SELECT value FROM meta WHERE key = 'owner'") != _owner) throw new NoLongerOwnerException();
            _changing = true;
            try
            {
                var result = work();
                t.Commit();
                return result;
            }
            finally { _changing = false; }
        }
    }
    private void Change(Action work, bool asOwner = true) => Change(() => { work(); return 0; }, asOwner);
    /// <summary>All reads in it see the same state.</summary>
    private T Look<T>(Func<T> work)
    {
        lock (_lock)
        {
            if (_changing) return work();
            using var t = _db.BeginTransaction(deferred: true);
            return work();
        }
    }

    // ---- Every process ----

    /// <summary>Changes whenever another connection has written.</summary>
    public long DataVersion { get { lock (_lock) return Number("PRAGMA data_version"); } }

    public long Add(NewJob job) => Change(() =>
    {
        var id = Number("""
            INSERT INTO jobs (key, title, request, directory, conversation, rights, limits, allowed, created_at)
            VALUES ($key, $title, $request, $directory, $conversation, $rights, $limits, $limits, $now) RETURNING id
            """, ("key", Guid.NewGuid().ToString("N")[..8]), ("title", job.Plan.Title), ("request", job.Request), ("directory", job.Directory), ("conversation", job.Conversation),
            ("rights", Data.Write(job.Rights)), ("limits", Data.Write(job.Plan.Limits)), ("now", Now));
        foreach (var (i, s) in job.Plan.Steps.Index())
            Run("INSERT INTO steps (job, name, position, plan, state) VALUES ($job, $name, $position, $plan, $state)",
                ("job", id), ("name", s.Name), ("position", i), ("plan", Data.Write(s)), ("state", s.Needs.Count == 0 ? StepState.Ready : StepState.Waiting));
        foreach (var s in job.Plan.Steps)
            foreach (var need in s.Needs.Distinct()) Run("INSERT INTO step_needs VALUES ($job, $step, $needs)", ("job", id), ("step", s.Name), ("needs", need));
        AddEvent(id, null, "Started");
        return id;
    }, asOwner: false);

    /// <summary>Leaves a request for the owner.</summary>
    public void Send(string kind, long job, string? data = null) =>
        Change(() => Run("INSERT INTO commands (kind, job, data, at) VALUES ($kind, $job, $data, $now)", ("kind", kind), ("job", job), ("data", data), ("now", Now)), asOwner: false);

    /// <param name="onlyOpen">Leaves out jobs that have ended.</param>
    public IReadOnlyList<Job> Jobs(bool onlyOpen = false, string? conversation = null) =>
        Look<IReadOnlyList<Job>>(() => [.. List("SELECT id FROM jobs WHERE ($open = 0 OR finished_at IS NULL) AND ($conversation IS NULL OR conversation = $conversation) ORDER BY id", r => r.GetInt64(0), ("open", onlyOpen), ("conversation", conversation)).Select(Load)]);
    public Job? Find(long id) => Look(() => Number("SELECT COUNT(*) FROM jobs WHERE id = $id", ("id", id)) == 0 ? null : Load(id));

    private Job Load(long id)
    {
        var attempts = List("SELECT * FROM attempts WHERE job = $id ORDER BY step, number", r => (Step: (string)r["step"], Attempt: new Attempt
        {
            Number = (int)(long)r["number"], State = Value<AttemptState>(r, "state"), SessionFile = Text(r, "session_file"), Workspace = Text(r, "workspace"), Branch = Text(r, "branch"), Repository = Text(r, "repository"),
            Usage = Text(r, "usage") is { } u ? Data.Read<ThreadUsage>(u) : null, Result = Text(r, "result"), Error = Text(r, "error"), StartedAt = Time(r, "started_at")!.Value, EndedAt = Time(r, "ended_at"),
        }), ("id", id)).ToLookup(a => a.Step, a => a.Attempt);
        var steps = List("SELECT * FROM steps WHERE job = $id ORDER BY position", r => new Step
        {
            Plan = Data.Read<StepPlan>((string)r["plan"]), State = Value<StepState>(r, "state"), Activity = Text(r, "activity"), Failures = (int)(long)r["failures"], Crashes = (int)(long)r["crashes"],
            StartOver = (long)r["start_over"] != 0, NotBefore = Time(r, "not_before"), Attempts = [.. attempts[(string)r["name"]]],
        }, ("id", id));
        var questions = List("SELECT * FROM questions WHERE job = $id ORDER BY id", r =>
            new Question((long)r["id"], Text(r, "step"), Value<QuestionKind>(r, "kind"), (string)r["text"], Data.Read<List<string>>((string)r["options"]), Text(r, "request_id"), Text(r, "answer"), (long)r["delivered"] != 0), ("id", id));
        return List("SELECT * FROM jobs WHERE id = $id", r => new Job
        {
            Id = id, Key = (string)r["key"], Title = (string)r["title"], Request = (string)r["request"], Directory = (string)r["directory"], Conversation = Text(r, "conversation"),
            Rights = Data.Read<JobRights>((string)r["rights"]), Limits = Data.Read<JobLimits>((string)r["limits"]), Allowed = Data.Read<JobLimits>((string)r["allowed"]),
            CreatedAt = Time(r, "created_at")!.Value, FinishedAt = Time(r, "finished_at"), Steps = steps, Questions = questions,
        }, ("id", id))[0];
    }

    /// <summary>The results of the steps that succeeded.</summary>
    public IReadOnlyList<Artifact> Artifacts(Job job)
    {
        lock (_lock)
            return List("SELECT * FROM artifacts WHERE job = $id ORDER BY step, attempt, name", r =>
            {
                var (step, attempt, name) = ((string)r["step"], (int)(long)r["attempt"], (string)r["name"]);
                return new Artifact(step, attempt, name, (long)r["size"], (string)r["hash"], Path.Combine(ArtifactFolder(job, step, attempt), name));
            }, ("id", job.Id));
    }
    public string ArtifactFolder(Job job, string step, int attempt) => Path.Combine(Root, "artifacts", job.Key, step, attempt.ToString(CultureInfo.InvariantCulture));

    public IReadOnlyList<JobEvent> Events(long job, long after = 0) { lock (_lock) return List("SELECT * FROM events WHERE job = $job AND id > $after ORDER BY id", r => new JobEvent((long)r["id"], Text(r, "step"), Time(r, "at")!.Value, (string)r["text"]), ("job", job), ("after", after)); }

    private void AddEvent(long job, string? step, string text) => Run("INSERT INTO events (job, step, at, text) VALUES ($job, $step, $now, $text)", ("job", job), ("step", step), ("now", Now), ("text", text));

    // ---- The owner ----

    /// <summary>Makes this process the owner. A former one can change nothing from now on.</summary>
    public void TakeOver() => Change(() => { _owner = Number("UPDATE meta SET value = value + 1 WHERE key = 'owner' RETURNING value"); }, asOwner: false);

    /// <summary>Handles the oldest command and removes it, in one transaction.</summary>
    /// <returns>False when there is none.</returns>
    public bool HandleCommand(Action<string, long, string?> handle) => Change(() =>
    {
        if (List("SELECT * FROM commands ORDER BY id LIMIT 1", r => (Id: (long)r["id"], Kind: (string)r["kind"], Job: (long)r["job"], Data: Text(r, "data"))) is not [var c]) return false;
        if (Number("SELECT COUNT(*) FROM jobs WHERE id = $id", ("id", c.Job)) > 0) handle(c.Kind, c.Job, c.Data);
        Run("DELETE FROM commands WHERE id = $id", ("id", c.Id));
        return true;
    });

    private bool Move(long job, string step, StepState from, StepState to) =>
        Run("UPDATE steps SET state = $to, activity = NULL WHERE job = $job AND name = $step AND state = $from", ("to", to), ("job", job), ("step", step), ("from", from)) > 0;

    /// <summary>Makes steps ready whose needs are met, and skips those that can't be met any more. Notes when a job has ended.</summary>
    /// <returns>Whether anything has changed.</returns>
    public bool Advance(Job job)
    {
        var states = job.Steps.ToDictionary(s => s.Name, s => s.State);
        var moves = new List<(string Step, StepState To)>();
        for (var more = true; more;)
        {
            more = false;
            foreach (var s in job.Steps.Where(s => states[s.Name] == StepState.Waiting))
            {
                var needs = s.Plan.Needs.Select(n => states[n]).ToList();
                StepState? to = needs.Any(n => n is StepState.Failed or StepState.Skipped or StepState.Cancelled) ? StepState.Skipped : needs.All(n => n == StepState.Succeeded) ? StepState.Ready : null;
                if (to is not { } next) continue;
                states[s.Name] = next;
                moves.Add((s.Name, next));
                more = true;
            }
        }
        var ended = moves.Count == 0 && job.Ended && job.FinishedAt is null;
        if (moves.Count == 0 && !ended) return false;
        Change(() =>
        {
            foreach (var (step, to) in moves) Move(job.Id, step, StepState.Waiting, to);
            if (ended)
            {
                Run("UPDATE jobs SET finished_at = $now WHERE id = $id", ("now", Now), ("id", job.Id));
                AddEvent(job.Id, null, job.State switch { JobState.Succeeded => "Finished", JobState.Cancelled => "Cancelled", _ => "Failed" });
            }
        });
        return true;
    }

    /// <summary>Starts the next attempt of a step, or goes on with the last one after an answer.</summary>
    /// <returns>Null when the step is not ready any more.</returns>
    public Attempt? Begin(long job, Step step) => Change(() =>
    {
        if (!Move(job, step.Name, StepState.Ready, StepState.Running)) return null;
        if (step.Last is { State: AttemptState.Running } open) return open;
        var last = step.StartOver ? null : step.Last;
        var next = new Attempt { Number = step.Attempts.Count + 1, State = AttemptState.Running, SessionFile = last?.SessionFile, Workspace = last?.Workspace, Branch = last?.Branch, Repository = last?.Repository, StartedAt = Now };
        Run("INSERT INTO attempts (job, step, number, state, session_file, workspace, branch, repository, started_at) VALUES ($job, $step, $number, $state, $session, $workspace, $branch, $repository, $now)",
            ("job", job), ("step", step.Name), ("number", next.Number), ("state", next.State), ("session", next.SessionFile), ("workspace", next.Workspace), ("branch", next.Branch), ("repository", next.Repository), ("now", next.StartedAt));
        Run("UPDATE steps SET start_over = 0, not_before = NULL WHERE job = $job AND name = $step", ("job", job), ("step", step.Name));
        AddEvent(job, step.Name, next.Number == 1 ? "Started" : $"Attempt {next.Number} started");
        return next;
    });

    private const string OfAttempt = " WHERE job = $job AND step = $step AND number = $number AND state = 'Running'";

    public void SetWorkspace(long job, string step, int attempt, Workspace w) => Change(() =>
        Run("UPDATE attempts SET workspace = $workspace, branch = $branch, repository = $repository" + OfAttempt, ("workspace", w.Directory), ("branch", w.Branch), ("repository", w.Repository), ("job", job), ("step", step), ("number", attempt)));

    public void SaveProgress(long job, string step, int attempt, string? sessionFile, ThreadUsage? usage, string? activity) => Change(() =>
    {
        Run("UPDATE attempts SET session_file = COALESCE($session, session_file), usage = COALESCE($usage, usage)" + OfAttempt, ("session", sessionFile), ("usage", usage is null ? null : Data.Write(usage)), ("job", job), ("step", step), ("number", attempt));
        Run("UPDATE steps SET activity = $activity WHERE job = $job AND name = $step AND state IN ('Running', 'NeedsYou')", ("activity", activity), ("job", job), ("step", step));
    });

    /// <summary>Ends an attempt once. What it was decided to be before stays.</summary>
    public bool End(long job, string step, int attempt, AttemptState state, StepState next, string? result = null, string? error = null, IReadOnlyList<Artifact>? artifacts = null, bool crashed = false, bool failed = false, DateTimeOffset? notBefore = null) => Change(() =>
    {
        if (Run("UPDATE attempts SET state = $state, result = $result, error = $error, ended_at = $now" + OfAttempt, ("state", state), ("result", result), ("error", error), ("now", Now), ("job", job), ("step", step), ("number", attempt)) == 0) return false;
        Run("UPDATE steps SET state = $next, activity = NULL, crashes = crashes + $crashed, failures = failures + $failed, not_before = $before WHERE job = $job AND name = $step",
            ("next", next), ("crashed", crashed), ("failed", failed), ("before", notBefore), ("job", job), ("step", step));
        foreach (var a in artifacts ?? [])
            Run("INSERT INTO artifacts VALUES ($job, $step, $number, $name, $type, $size, $hash)", ("job", job), ("step", step), ("number", attempt), ("name", a.Name), ("type", Path.GetExtension(a.Name).TrimStart('.').ToLowerInvariant()), ("size", a.Size), ("hash", a.Hash));
        // A tool that waited for an answer has ended with its agent.
        Withdraw(job, step);
        AddEvent(job, step, state switch { AttemptState.Succeeded => "Finished", AttemptState.Cancelled => "Cancelled", AttemptState.Interrupted => $"Interrupted: {error}", AttemptState.TimedOut => $"Took too long: {error}", _ => $"Failed: {error}" });
        return true;
    });

    private void Withdraw(long job, string? step) => Run("DELETE FROM questions WHERE job = $job AND ($step IS NULL OR step = $step) AND answer IS NULL", ("job", job), ("step", step));

    /// <summary>Asks the person. The step waits, if the question is about one.</summary>
    public void Ask(long job, string? step, QuestionKind kind, string text, IReadOnlyList<string> options, string? requestId = null) => Change(() =>
    {
        if (step is null)
        {
            if (Number("SELECT COUNT(*) FROM questions WHERE job = $job AND kind = $kind AND answer IS NULL", ("job", job), ("kind", kind)) > 0) return;
        }
        else if (Run("UPDATE steps SET state = 'NeedsYou' WHERE job = $job AND name = $step AND state IN ('Running', 'Ready', 'NeedsYou')", ("job", job), ("step", step)) == 0) return;
        Run("INSERT INTO questions (job, step, kind, text, options, request_id, asked_at) VALUES ($job, $step, $kind, $text, $options, $request, $now)",
            ("job", job), ("step", step), ("kind", kind), ("text", text), ("options", Data.Write(options)), ("request", requestId), ("now", Now));
        AddEvent(job, step, $"Asked: {TauSharp.Projects.Text.OneLine(text, 300)}");
    });

    /// <summary>A dialog ended without an answer, for example after its own time limit.</summary>
    public void DropPrompt(long job, string step, string requestId) => Change(() =>
    {
        Run("DELETE FROM questions WHERE job = $job AND step = $step AND request_id = $request AND answer IS NULL", ("job", job), ("step", step), ("request", requestId));
        Resume(job, step);
    });

    /// <summary>A running agent got its last open answer.</summary>
    private void Resume(long job, string step)
    {
        if (Number("SELECT COUNT(*) FROM questions WHERE job = $job AND step = $step AND answer IS NULL", ("job", job), ("step", step)) == 0) Move(job, step, StepState.NeedsYou, StepState.Running);
    }

    public void Note(long job, string? step, string text) => Change(() => AddEvent(job, step, text));

    public void SetDelivered(IEnumerable<long> questions) => Change(() => { foreach (var id in questions) Run("UPDATE questions SET delivered = 1 WHERE id = $id", ("id", id)); });

    // These run inside HandleCommand.

    public void Cancel(long job)
    {
        Run("UPDATE attempts SET state = 'Cancelled', error = 'Cancelled', ended_at = $now WHERE job = $job AND state = 'Running'", ("now", Now), ("job", job));
        Run("UPDATE steps SET state = 'Cancelled', activity = NULL WHERE job = $job AND state IN ('Waiting', 'Ready', 'Running', 'NeedsYou')", ("job", job));
        Withdraw(job, null);
    }

    /// <summary>Runs what failed or was cancelled again, and what waited for it.</summary>
    public void Retry(long job, string? step)
    {
        if (Run("UPDATE steps SET state = 'Ready', failures = 0, crashes = 0, not_before = NULL WHERE job = $job AND state IN ('Failed', 'Cancelled') AND ($step IS NULL OR name = $step)", ("job", job), ("step", step)) == 0) return;
        Run("UPDATE steps SET state = 'Waiting' WHERE job = $job AND state = 'Skipped'", ("job", job));
        // A cancelled step that never had its needs waits for them again.
        Run("""
            UPDATE steps SET state = 'Waiting' WHERE job = $job AND state = 'Ready' AND EXISTS (
              SELECT 1 FROM step_needs n JOIN steps s ON s.job = n.job AND s.name = n.needs WHERE n.job = steps.job AND n.step = steps.name AND s.state <> 'Succeeded')
            """, ("job", job));
        Run("UPDATE jobs SET finished_at = NULL WHERE id = $job", ("job", job));
        AddEvent(job, step, "Retried");
    }

    /// <returns>The question, or null when it is answered already.</returns>
    public Question? Answer(long job, long question, string answer)
    {
        if (Run("UPDATE questions SET answer = $answer WHERE id = $id AND job = $job AND answer IS NULL", ("answer", answer), ("id", question), ("job", job)) == 0) return null;
        var q = Load(job).Questions.First(q => q.Id == question);
        switch (q.Kind)
        {
            case QuestionKind.Ask: Move(job, q.Step!, StepState.NeedsYou, StepState.Ready); break;
            case QuestionKind.Prompt: Resume(job, q.Step!); break;
            case QuestionKind.Recover when answer == Prompts.Stop: Move(job, q.Step!, StepState.NeedsYou, StepState.Failed); break;
            case QuestionKind.Recover:
                Run("UPDATE steps SET crashes = 0, start_over = $over WHERE job = $job AND name = $step", ("over", answer == Prompts.StartOver), ("job", job), ("step", q.Step));
                Move(job, q.Step!, StepState.NeedsYou, StepState.Ready);
                break;
            case QuestionKind.Limit when answer == Prompts.Stop: Cancel(job); break;
            case QuestionKind.Limit:
                var j = Load(job);
                // Counted from what was used, because the last request may have gone far over the limit.
                var allowed = new JobLimits { Cost = Math.Max(j.Allowed.Cost, j.Usage.Cost) + j.Limits.Cost, UnpricedTokens = Math.Max(j.Allowed.UnpricedTokens, j.Usage.UnpricedTokens) + j.Limits.UnpricedTokens };
                Run("UPDATE jobs SET allowed = $allowed WHERE id = $job", ("allowed", Data.Write(allowed)), ("job", job));
                break;
        }
        AddEvent(job, q.Step, $"Answered: {TauSharp.Projects.Text.OneLine(answer, 300)}");
        return q;
    }

    public void Delete(long job) => Run("DELETE FROM jobs WHERE id = $job", ("job", job));
}
