using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TauSharp.Ai;
using TauSharp.Extensibility;

namespace TauSharp.CodingAgent;

/// <summary>One line of a session file after the header.</summary>
public sealed class SessionEntry
{
    // Usually only the text of the line is kept, because a parsed tree takes many times its size.
    readonly ReadOnlyMemory<byte> _line;
    readonly JsonObject? _raw;
    WeakReference<JsonObject>? _parsed;
    Message? _message;

    public SessionEntry(JsonObject raw)
    {
        _raw = raw;
        (Type, Id, ParentId) = (raw["type"].Str() ?? "", raw["id"].Str() ?? "", raw["parentId"].Str());
    }

    internal SessionEntry(in SessionLine line) { _line = line.Text; (Type, Id, ParentId) = (line.Type ?? "", line.Id ?? "", line.ParentId); }

    /// <summary>What the file holds.</summary>
    public JsonObject Raw
    {
        get
        {
            if (_raw is not null) return _raw;
            if (_parsed is { } p && p.TryGetTarget(out var known)) return known;
            var parsed = Parse();
            _parsed = new(parsed);
            return parsed;
        }
    }
    JsonObject Parse() => (JsonObject)JsonNode.Parse(_line.Span)!;
    /// <summary>A copy of <see cref="Raw"/> that the caller may change.</summary>
    public JsonObject CopyRaw() => _raw is { } r ? (JsonObject)r.DeepClone() : Parse();
    internal void WriteTo(Stream s) { if (_raw is { } r) JsonSerializer.Serialize<JsonNode>(s, r, Json.Options); else s.Write(_line.Span); }

    public string Type { get; }
    public string Id { get; }
    public string? ParentId { get; internal set; }
    public DateTimeOffset Time => DateTimeOffset.TryParse(this["timestamp"], out var t) ? t : default;
    public string? this[string name]
    {
        get
        {
            if (_raw is { } r) return r[name].Str();
            var reader = new Utf8JsonReader(_line.Span);
            return SessionLine.Seek(ref reader, name) && reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        }
    }
    Message? ReadMessage()
    {
        if (_raw is { } r) return Json.FromNode<Message>(r["message"]);
        var reader = new Utf8JsonReader(_line.Span);
        return SessionLine.Seek(ref reader, "message") ? JsonSerializer.Deserialize<Message>(ref reader, Json.Options) : null;
    }

    internal bool HasMessage => _message is not null;

    /// <summary>The message this entry adds to the context, or null.</summary>
    public Message? Message
    {
        get
        {
            if (_message is not null) return _message;
            var message = Type switch
            {
                "message" => ReadMessage(),
                "custom_message" => new CustomMessage { CustomType = this["customType"] ?? "", Content = Blocks(Raw["content"]), Display = Raw["display"].Bool() ?? true, Details = Raw["details"]?.DeepClone(), Timestamp = Time.ToUnixTimeMilliseconds() },
                "branch_summary" => new BranchSummaryMessage { Summary = this["summary"] ?? "", FromId = this["fromId"], Timestamp = Time.ToUnixTimeMilliseconds() },
                "compaction" => new CompactionSummaryMessage { Summary = this["summary"] ?? "", TokensBefore = Raw["tokensBefore"].Long(), Timestamp = Time.ToUnixTimeMilliseconds() },
                _ => (Message?)null,
            };
            // Everyone has to get the same object, also when several threads read it at once.
            return message is null ? null : Interlocked.CompareExchange(ref _message, message, null) ?? message;
        }
        internal init => _message = value;
    }

    public Usage? Usage => Type is "compaction" or "branch_summary" or "usage" ? Json.FromNode<Usage>(Raw["usage"]) : null;

    internal static List<ContentBlock> Blocks(JsonNode? n) => n switch
    {
        JsonArray a => a.Select(Json.FromNode<ContentBlock>).OfType<ContentBlock>().ToList(),
        _ => n.Str() is { Length: > 0 } s ? [new TextContent(s)] : [],
    };
}

/// <summary>A line of a session file with the fields that every entry has. The rest is only checked, not kept.</summary>
readonly record struct SessionLine(ReadOnlyMemory<byte> Text, string? Type, string? Id, string? ParentId)
{
    /// <summary>Lines of the file that hold a JSON object. A crash can leave a cut last line; what does not parse is skipped.</summary>
    public static IEnumerable<SessionLine> Read(string file)
    {
        byte[] all;
        using (var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1))
        {
            all = GC.AllocateUninitializedArray<byte>(checked((int)s.Length));
            // Another program may be shortening the file.
            var n = s.ReadAtLeast(all, all.Length, throwOnEndOfStream: false);
            if (n < all.Length) Array.Resize(ref all, n);
        }
        var lines = Split(all);
        var parsed = new SessionLine?[lines.Count];
        if (all.Length < 1 << 20) for (var i = 0; i < parsed.Length; i++) parsed[i] = Parse(lines[i]);
        else Parallel.For(0, parsed.Length, i => parsed[i] = Parse(lines[i]));
        return parsed.OfType<SessionLine>();
    }

    static List<ReadOnlyMemory<byte>> Split(ReadOnlyMemory<byte> rest)
    {
        var lines = new List<ReadOnlyMemory<byte>>();
        if (rest.Span.StartsWith(Encoding.UTF8.Preamble)) rest = rest[3..];
        while (rest.Length > 0)
        {
            var end = rest.Span.IndexOf((byte)'\n');
            lines.Add(end < 0 ? rest : rest[..end]);
            rest = end < 0 ? default : rest[(end + 1)..];
        }
        return lines;
    }

    public static SessionLine? Parse(ReadOnlyMemory<byte> text)
    {
        if (text.Span.Trim(" \t\r"u8).IsEmpty) return null;
        if (!System.Text.Unicode.Utf8.IsValid(text.Span)) text = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(text.Span));
        string? type = null, id = null, parent = null;
        try
        {
            var r = new Utf8JsonReader(text.Span);
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject) return null;
            while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
            {
                var field = r.ValueTextEquals("type"u8) ? 1 : r.ValueTextEquals("id"u8) ? 2 : r.ValueTextEquals("parentId"u8) ? 3 : 0;
                r.Read();
                if (field == 0 || r.TokenType != JsonTokenType.String) r.Skip();
                else if (field == 1) type = r.ValueTextEquals("message"u8) ? "message" : r.GetString();
                else if (field == 2) id = r.GetString();
                else parent = r.GetString();
            }
            r.Read(); // Throws when something follows the object.
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
        return new(text, type, id, parent);
    }

    /// <summary>Moves a new reader to the value of a property of the outermost object.</summary>
    public static bool Seek(ref Utf8JsonReader r, string name)
    {
        r.Read();
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            var found = r.ValueTextEquals(name);
            r.Read();
            if (found) return true;
            r.Skip();
        }
        return false;
    }

    public JsonObject ToObject() => (JsonObject)JsonNode.Parse(Text.Span)!;
}

/// <param name="Messages">What the model sees of the entry; empty when it contributes nothing or was omitted.</param>
public sealed record ProjectedEntry(SessionEntry Source, IReadOnlyList<Message> Messages);

public sealed record SessionContext(List<Message> Messages, ThinkingLevel? ThinkingLevel, string? Provider, string? ModelId);

public sealed record SessionSummary(string Path, string Id, string Cwd, string? Name, DateTimeOffset Created, DateTimeOffset Modified, int MessageCount, string FirstMessage, string? ParentSession, string SearchText);

public sealed class SessionTreeNode(SessionEntry entry) { public SessionEntry Entry => entry; public List<SessionTreeNode> Children { get; } = []; public string? Label { get; set; } }

/// <summary>
/// A conversation as an append-only JSONL file whose entries form a tree. The leaf marks the current position; appending adds
/// a child there. The format is the same as pi's, version 3.
/// </summary>
public sealed class SessionStore : ISessionView, ISessionEntryLookup
{
    const int Version = 3;
    readonly List<SessionEntry> _entries = [];
    readonly Dictionary<string, SessionEntry> _byId = [];
    readonly Dictionary<string, string> _labels = [];
    readonly Lock _lock = new();
    JsonObject _header;
    bool _written;

    SessionStore(JsonObject header, string? file, string dir) { _header = header; SessionFile = file; Directory = dir; }

    public JsonObject HeaderRecord => (JsonObject)_header.DeepClone();
    public string SessionId => _header["id"].Str() ?? "";
    public string Cwd => _header["cwd"].Str() ?? "";
    public string? ParentSession => _header["parentSession"].Str();
    public string? SessionFile { get; }
    /// <summary>Directory for new sessions of this project.</summary>
    public string Directory { get; }
    public string? LeafId { get; private set; }
    public bool Persisted => SessionFile is not null;
    public IReadOnlyList<SessionEntry> Entries { get { lock (_lock) return _entries.ToList(); } }
    public event Action<SessionEntry>? Appended;

    // ---- Locations ----

    public static string DirectoryFor(string cwd, string agentDir)
    {
        var safe = Path.GetFullPath(cwd).TrimStart('/', '\\').Replace('/', '-').Replace('\\', '-').Replace(':', '-');
        return Path.Combine(agentDir, "sessions", $"--{safe}--");
    }

    public static bool IsValidId(string id) => id.Length > 0 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') && char.IsAsciiLetterOrDigit(id[0]) && char.IsAsciiLetterOrDigit(id[^1]);

    // ---- Creation ----

    static JsonObject Header(string cwd, string? id, string? parent)
    {
        if (id is not null && !IsValidId(id)) throw new ArgumentException("Session ids may contain letters, numbers, '.', '_' and '-', and must start and end with a letter or number");
        var h = new JsonObject { ["type"] = "session", ["version"] = Version, ["id"] = id ?? Guid.CreateVersion7().ToString(), ["timestamp"] = Now(), ["cwd"] = cwd };
        if (parent is not null) h["parentSession"] = parent;
        return h;
    }
    static string Now() => DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
    static string NewFile(string dir, JsonObject h) => Path.Combine(dir, $"{h["timestamp"].Str()!.Replace(':', '-').Replace('.', '-')}_{h["id"].Str()}.jsonl");

    public static SessionStore Create(string cwd, string dir, string? id = null, string? parent = null) { var h = Header(cwd, id, parent); return new(h, NewFile(dir, h), dir); }
    public static SessionStore InMemory(string cwd, string? id = null) => new(Header(cwd, id, null), null, "");

    public static SessionStore Open(string file, string? dir = null)
    {
        file = Path.GetFullPath(file);
        var lines = SessionLine.Read(file).ToList();
        if (lines.Count == 0 || lines[0].Type != "session") throw new InvalidDataException($"Not a session file: {file}");
        var header = lines[0].ToObject();
        var old = header["version"].Int() ?? 1;
        if (old < Version)
        {
            var parsed = lines.Select(l => l.ToObject()).ToList();
            Migrate(parsed, old);
            var migrated = new SessionStore(parsed[0], file, dir ?? Path.GetDirectoryName(file)!) { _written = true };
            foreach (var l in parsed.Skip(1)) if (l["id"].Str() is not null) migrated.Add(new(l));
            migrated.Rewrite();
            return migrated;
        }
        var s = new SessionStore(header, file, dir ?? Path.GetDirectoryName(file)!) { _written = true };
        foreach (var l in lines.Skip(1)) if (l.Id is not null) s.Add(new(l));
        return s;
    }

    /// <summary>The most recently used session for a directory, or a new one.</summary>
    public static SessionStore ContinueRecent(string cwd, string dir)
    {
        if (System.IO.Directory.Exists(dir))
            foreach (var f in new DirectoryInfo(dir).GetFiles("*.jsonl").OrderByDescending(f => f.LastWriteTimeUtc))
                try { if (ReadHeader(f.FullName) is { } h && SamePath(h["cwd"].Str(), cwd)) return Open(f.FullName, dir); } catch (Exception e) when (e is IOException or InvalidDataException) { }
        return Create(cwd, dir);
    }

    /// <summary>Copies a session into a new file for <paramref name="cwd"/>.</summary>
    public static SessionStore ForkFrom(string file, string cwd, string dir, string? id = null)
    {
        var source = Open(file);
        var s = Create(cwd, dir, id, source.SessionFile);
        foreach (var e in source._entries) s.Add(new(e.CopyRaw()));
        s.LeafId = source.LeafId;
        s.Rewrite();
        return s;
    }

    /// <summary>A new session with only the path from the root to <paramref name="leafId"/>. Labels on that path are kept.</summary>
    public SessionStore ExtractBranch(string? leafId, string? cwd = null)
    {
        lock (_lock)
        {
            var path = leafId is null ? [] : PathTo(leafId);
            var s = Persisted ? Create(cwd ?? Cwd, Directory, null, SessionFile) : InMemory(cwd ?? Cwd);
            string? parent = null;
            foreach (var e in path.Where(e => e.Type != "label"))
            {
                // Leaving labels out breaks parent links, so connect the rest again.
                var raw = e.CopyRaw(); raw["parentId"] = parent;
                s.Add(new(raw)); parent = e.Id;
            }
            foreach (var e in path) if (_labels.TryGetValue(e.Id, out var l)) s.SetLabel(e.Id, l);
            if (s.Persisted && s._entries.Any(e => e.Message is AssistantMessage)) s.Rewrite();
            return s;
        }
    }

    static bool SamePath(string? a, string b) => a is not null && string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    static JsonObject? ReadHeader(string file)
    {
        using var s = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        try { return s.ReadLine() is { } l && JsonNode.Parse(l) is JsonObject o && o["type"].Str() == "session" ? o : null; } catch (System.Text.Json.JsonException) { return null; }
    }

    static void Migrate(List<JsonObject> lines, int version)
    {
        if (version < 2)
        {
            string? parent = null;
            foreach (var l in lines.Skip(1)) { l["id"] = parent = NewId(_ => false); }
            parent = null;
            foreach (var l in lines.Skip(1))
            {
                l["parentId"] = parent; parent = l["id"].Str();
                if (l["type"].Str() == "compaction" && l["firstKeptEntryIndex"].Int() is { } i && i > 0 && i < lines.Count) { l["firstKeptEntryId"] = lines[i]["id"].Str(); l.Remove("firstKeptEntryIndex"); }
            }
        }
        foreach (var l in lines) if (l["message"].Get("role").Str() == "hookMessage") l["message"]!["role"] = "custom";
        lines[0]["version"] = Version;
    }

    static string NewId(Func<string, bool> taken)
    {
        for (var i = 0; i < 100; i++) { var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)); if (!taken(id)) return id; }
        return Guid.NewGuid().ToString();
    }

    // ---- Writing ----

    void Add(SessionEntry e)
    {
        _entries.Add(e); _byId[e.Id] = e; LeafId = e.Id;
        if (e.Type == "label" && e["targetId"] is { } t) { if (e["label"] is { Length: > 0 } l) _labels[t] = l; else _labels.Remove(t); }
    }

    string Append(string type, Action<JsonObject> fill, Message? message = null)
    {
        SessionEntry e;
        lock (_lock)
        {
            var raw = new JsonObject { ["type"] = type, ["id"] = NewId(_byId.ContainsKey), ["parentId"] = LeafId, ["timestamp"] = Now() };
            fill(raw);
            var line = JsonSerializer.SerializeToUtf8Bytes<JsonNode>(raw, Json.Options);
            e = new(new SessionLine(line, type, raw["id"].Str(), LeafId)) { Message = message! };
            Add(e);
            if (Persisted)
            {
                // The file appears with the first answer, so sessions without one leave nothing behind.
                if (!_written) { if (message is AssistantMessage) Rewrite(); }
                else
                {
                    using var s = new FileStream(SessionFile!, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
                    // A crash can leave a cut last line. Without a line break, this entry would be lost with it.
                    if (s.Length > 0) { s.Seek(-1, SeekOrigin.End); if (s.ReadByte() != '\n') s.WriteByte((byte)'\n'); }
                    s.Write([.. line, (byte)'\n']);
                }
            }
        }
        Appended?.Invoke(e);
        return e.Id;
    }

    void Rewrite()
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(SessionFile!)!);
        using var all = new MemoryStream();
        JsonSerializer.Serialize<JsonNode>(all, _header, Json.Options); all.WriteByte((byte)'\n');
        foreach (var e in _entries) { e.WriteTo(all); all.WriteByte((byte)'\n'); }
        AtomicFile.WriteAllBytes(SessionFile!, all.GetBuffer().AsSpan(0, (int)all.Length), true);
        _written = true;
    }

    /// <summary>Writes the file now, even without an answer.</summary>
    public void Flush() { lock (_lock) if (Persisted && !_written) Rewrite(); }

    public string AppendMessage(Message m)
    {
        if (m is CustomMessage c)
            return Append("custom_message", r => { r["customType"] = c.CustomType; r["content"] = Content(c.Content); r["display"] = c.Display; if (c.Details is not null) r["details"] = c.Details.DeepClone(); }, m);
        return Append("message", r => r["message"] = Json.ToNode<Message>(m), m);
    }
    static JsonNode? Content(List<ContentBlock> c) => c is [TextContent { TextSignature: null } t] ? t.Text : new JsonArray([.. c.Select(b => Json.ToNode<ContentBlock>(b))]);

    public string AppendModelChange(string provider, string model) => Append("model_change", r => { r["provider"] = provider; r["modelId"] = model; });
    public string AppendThinkingChange(ThinkingLevel l) => Append("thinking_level_change", r => r["thinkingLevel"] = l.Wire());
    public string AppendCustom(string customType, JsonNode? data) => Append("custom", r => { r["customType"] = customType; if (data is not null) r["data"] = data.DeepClone(); });
    public string AppendUsage(string kind, string provider, string model, Usage u) => Append("usage", r => { r["kind"] = kind; r["provider"] = provider; r["model"] = model; r["usage"] = Json.ToNode(u); });
    public string AppendContextEdit(string targetId, JsonNode? replacement) => Append("context_edit", r => { r["targetId"] = targetId; r["replacement"] = replacement?.DeepClone(); });
    public string SetName(string name) => Append("session_info", r => r["name"] = name.Trim());
    public string SetLabel(string targetId, string? label)
    {
        if (!_byId.ContainsKey(targetId)) throw new ArgumentException($"Entry {targetId} not found");
        return Append("label", r => { r["targetId"] = targetId; if (!string.IsNullOrWhiteSpace(label)) r["label"] = label.Trim(); });
    }

    /// <param name="firstKept">Null keeps nothing from before the compaction.</param>
    public string AppendCompaction(string summary, string? firstKept, long tokensBefore, Usage? usage, JsonNode? details, bool fromExtension)
    {
        var system = Transcript.Current(Context().Messages);
        return Append("compaction", r =>
        {
            r["summary"] = summary; r["firstKeptEntryId"] = firstKept ?? r["id"].Str(); r["tokensBefore"] = tokensBefore;
            if (system is not null) r["systemMessage"] = Json.ToNode<Message>(system);
            if (usage is not null) r["usage"] = Json.ToNode(usage);
            if (details is not null) r["details"] = details.DeepClone();
            if (fromExtension) r["fromHook"] = true;
        });
    }

    // ---- Tree ----

    public SessionEntry? Find(string id) { lock (_lock) return _byId.GetValueOrDefault(id); }
    public string? LabelOf(string id) { lock (_lock) return _labels.GetValueOrDefault(id); }
    public string? Name { get { lock (_lock) return _entries.LastOrDefault(e => e.Type == "session_info")?["name"] is { Length: > 0 } n ? n : null; } }

    List<SessionEntry> PathTo(string? id)
    {
        var r = new List<SessionEntry>(); var seen = new HashSet<string>();
        while (id is not null && _byId.TryGetValue(id, out var e) && seen.Add(id)) { r.Add(e); id = e.ParentId; }
        r.Reverse();
        return r;
    }
    /// <summary>Entries from the root to an entry; to the leaf by default.</summary>
    public IReadOnlyList<SessionEntry> Branch(string? id = null) { lock (_lock) return PathTo(id ?? LeafId); }

    /// <summary>Moves the current position. Null makes the next entry a new root.</summary>
    public void MoveTo(string? id)
    {
        lock (_lock) { if (id is not null && !_byId.ContainsKey(id)) throw new ArgumentException($"Entry {id} not found"); LeafId = id; }
    }

    public string BranchWithSummary(string? at, string fromId, string summary, Usage? usage, JsonNode? details, bool fromExtension)
    {
        MoveTo(at);
        return Append("branch_summary", r =>
        {
            r["fromId"] = fromId; r["summary"] = summary;
            if (usage is not null) r["usage"] = Json.ToNode(usage);
            if (details is not null) r["details"] = details.DeepClone();
            if (fromExtension) r["fromHook"] = true;
        });
    }

    public List<SessionTreeNode> Tree()
    {
        lock (_lock)
        {
            var nodes = _entries.ToDictionary(e => e.Id, e => new SessionTreeNode(e) { Label = _labels.GetValueOrDefault(e.Id) });
            var roots = new List<SessionTreeNode>();
            foreach (var e in _entries) if (e.ParentId is { } p && nodes.TryGetValue(p, out var n)) n.Children.Add(nodes[e.Id]); else roots.Add(nodes[e.Id]);
            return roots;
        }
    }

    // ---- Context ----

    /// <summary>Reads the messages of a session that was just opened on several processors.</summary>
    static void ReadMessages(List<SessionEntry> path)
    {
        var unread = path.Where(e => e.Type == "message" && !e.HasMessage).ToList();
        if (unread.Count < 100) return;
        try { Parallel.ForEach(unread, e => _ = e.Message); }
        catch (AggregateException) { } // Whoever needs the message gets the error.
    }

    /// <summary>The active entries with the messages the model sees, after compaction and context edits.</summary>
    public List<ProjectedEntry> Project(string? leaf = null)
    {
        List<SessionEntry> path; lock (_lock) path = PathTo(leaf ?? LeafId);
        ReadMessages(path);
        var c = path.FindLastIndex(e => e.Type == "compaction");
        var edits = path.Where(e => e.Type == "context_edit").GroupBy(e => e["targetId"] ?? "").ToDictionary(g => g.Key, g => g.Last());
        IReadOnlyList<Message> See(SessionEntry e)
        {
            if (e.Message is not { } m) return [];
            if (!edits.TryGetValue(e.Id, out var edit)) return [m];
            return edit.Raw["replacement"] is { } r ? [WithContent(m, SessionEntry.Blocks(r))] : [];
        }
        if (c < 0) return path.Select(e => new ProjectedEntry(e, See(e))).ToList();
        var result = new List<ProjectedEntry>();
        var system = Json.FromNode<Message>(path[c].Raw["systemMessage"]) ?? Transcript.Current(path.Take(c).Select(e => e.Message).OfType<Message>());
        result.Add(new(path[c], system is null ? [path[c].Message!] : [system, path[c].Message!]));
        var kept = path.FindIndex(e => e.Id == path[c]["firstKeptEntryId"]);
        if (kept >= 0) result.AddRange(path.Skip(kept).Take(Math.Max(0, c - kept)).Where(e => e.Message is not SystemMessage && e.Type != "compaction").Select(e => new ProjectedEntry(e, See(e))));
        result.AddRange(path.Skip(c + 1).Select(e => new ProjectedEntry(e, See(e))));
        return result;
    }

    static Message WithContent(Message m, List<ContentBlock> content)
    {
        var copy = Json.FromNode<Message>(Json.ToNode<Message>(m))!;
        switch (copy) { case UserMessage u: u.Content = content; break; case AssistantMessage a: a.Content = content; break; case ToolResultMessage t: t.Content = content; break; case CustomMessage c: c.Content = content; break; }
        return copy;
    }

    public SessionContext Context(string? leaf = null)
    {
        List<SessionEntry> path; lock (_lock) path = PathTo(leaf ?? LeafId);
        ThinkingLevel? level = null; string? provider = null, model = null;
        foreach (var e in path)
        {
            if (e.Type == "thinking_level_change" && ThinkingLevels.TryParse(e["thinkingLevel"], out var l)) level = l;
            else if (e.Type == "model_change") (provider, model) = (e["provider"], e["modelId"]);
            else if (provider is null && e.Message is AssistantMessage a) (provider, model) = (a.Provider, a.Model);
        }
        return new(Project(leaf).SelectMany(p => p.Messages).ToList(), level, provider, model);
    }

    /// <summary>Estimated context size. Reported usage from before the last compaction or edit does not count.</summary>
    public long EstimateTokens()
    {
        var messages = new List<Message>(); var trust = 0;
        foreach (var p in Project())
        {
            messages.AddRange(p.Messages);
            if (p.Source.Type == "context_edit") trust = messages.Count;
        }
        // Kept entries come after the compaction in the projection but were measured before it.
        List<SessionEntry> path; lock (_lock) path = PathTo(LeafId);
        var c = path.FindLastIndex(e => e.Type == "compaction");
        if (c >= 0)
        {
            var after = path.Skip(c + 1).Select(e => e.Message).OfType<AssistantMessage>().FirstOrDefault();
            var i = after is null ? -1 : messages.IndexOf(after);
            trust = Math.Max(trust, i < 0 ? messages.Count : i);
        }
        return TokenEstimate.Context(messages, trust).Tokens;
    }

    /// <summary>Usage of every entry in the file, abandoned branches included.</summary>
    /// <param name="isFree">Tells free answers from those whose price is unknown. Without it, all answers without a cost count as unknown.</param>
    public Usage TotalUsage(Func<AssistantMessage, bool>? isFree = null)
    {
        var u = new Usage();
        foreach (var e in Entries)
        {
            var own = e.Message switch { AssistantMessage a => a.Usage, ToolResultMessage t => t.Usage, _ => null };
            u.Add(own).Add(e.Usage);
            foreach (var part in new[] { own, e.Usage })
                if (part is { Cost: { Total: > 0, TotalFromProvider: not true } }) u.HasEstimates = true;
            if (e.Message is AssistantMessage { Usage: { ContextTokens: > 0, Cost.Total: 0 } } m && isFree?.Invoke(m) != true) u.UnpricedTokens += m.Usage.ContextTokens;
        }
        return u;
    }

    IReadOnlyList<JsonObject> ISessionView.GetEntries() => Entries.Select(e => e.Raw).ToList();
    JsonObject? ISessionEntryLookup.LastEntryOf(string customType) => Entries.LastOrDefault(e => e.Type is "custom" or "custom_message" && e["customType"] == customType)?.Raw;
    IReadOnlyList<JsonObject> ISessionView.GetBranch() => Branch().Select(e => e.Raw).ToList();

    // ---- Listing ----

    public static List<SessionSummary> List(string dir, string? cwd = null, CancellationToken ct = default)
    {
        if (!System.IO.Directory.Exists(dir)) return [];
        var r = new System.Collections.Concurrent.ConcurrentBag<SessionSummary>();
        Parallel.ForEach(System.IO.Directory.EnumerateFiles(dir, "*.jsonl"), new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 8 }, f =>
        {
            try { if (Summarize(f) is { } s && (cwd is null || SamePath(s.Cwd, cwd))) r.Add(s); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        });
        return r.OrderByDescending(s => s.Modified).ToList();
    }

    /// <summary>Sessions of all projects.</summary>
    public static List<SessionSummary> ListAll(string agentDir, CancellationToken ct = default)
    {
        var root = Path.Combine(agentDir, "sessions");
        return System.IO.Directory.Exists(root) ? System.IO.Directory.EnumerateDirectories(root).SelectMany(d => List(d, null, ct)).OrderByDescending(s => s.Modified).ToList() : [];
    }

    static string? Role(SessionLine line)
    {
        var r = new Utf8JsonReader(line.Text.Span);
        if (!SessionLine.Seek(ref r, "message") || r.TokenType != JsonTokenType.StartObject) return null;
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            var found = r.ValueTextEquals("role"u8);
            r.Read();
            if (found) return r.TokenType == JsonTokenType.String ? r.GetString() : null;
            r.Skip();
        }
        return null;
    }

    static SessionSummary? Summarize(string file)
    {
        JsonObject? h = null;
        string? name = null, first = null; var count = 0; long last = 0; var text = new StringBuilder();
        foreach (var line in SessionLine.Read(file))
        {
            if (h is null) { if (line.Type != "session") return null; h = line.ToObject(); continue; }
            if (line.Type == "session_info") name = line.ToObject()["name"].Str();
            // Results of tools are most of a file, and nothing of them is shown.
            if (line.Type != "message" || Role(line) is not ("user" or "assistant")) continue;
            var m = line.ToObject()["message"]; var role = m.Get("role").Str();
            if (role is not ("user" or "assistant")) continue;
            count++;
            last = Math.Max(last, m.Get("timestamp").Long());
            var t = SessionEntry.Blocks(m.Get("content")).PlainText(" ");
            if (role == "user" && first is null && t.Length > 0) first = t;
            if (text.Length < 200_000) text.Append(t).Append(' ');
        }
        if (h is null) return null;
        var modified = last > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(last) : new DateTimeOffset(File.GetLastWriteTimeUtc(file));
        return new(file, h["id"].Str() ?? "", h["cwd"].Str() ?? "", string.IsNullOrEmpty(name) ? null : name, DateTimeOffset.TryParse(h["timestamp"].Str(), out var c) ? c : modified, modified, count, first ?? "(no messages)", h["parentSession"].Str(), text.ToString());
    }
}
