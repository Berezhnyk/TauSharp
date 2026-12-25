using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Ai;

namespace TauSharp.Extensions.BuiltIn.Discovery;

/// <param name="Pending">Its tools may still arrive; while there are none, it is listed as connecting.</param>
sealed record CatalogNamespace(string Name, string? Description = null, string? Instructions = null, IReadOnlyList<string>? Aliases = null, bool Pending = false);

/// <summary>The tools scripts can call and their namespaces: the prompt section, ranked search, and the discovery globals.</summary>
sealed partial class Catalog(IReadOnlyList<ToolDeclaration> tools, IReadOnlyList<CatalogNamespace> namespaces)
{
    /// <summary>The globals that <see cref="Discover"/> answers, called with spread arguments.</summary>
    public static readonly string[] Globals = ["api", "searchTools", "describeTool", "describeNamespace"];

    const int DefaultSearchLimit = 8;
    const string PendingNote = "connecting: its tools are not listed yet; a call to one by name waits for it";
    const int CharsPerToken = 4;
    /// <summary>Characters of the namespace lines together. Descriptions shrink evenly to fit; names are always listed.</summary>
    const int NamespaceLinesChars = 4096;

    public IReadOnlyList<ToolDeclaration> Tools => tools;
    public IReadOnlyList<CatalogNamespace> Namespaces => namespaces;

    IReadOnlyList<ToolDeclaration> ToolsOf(CatalogNamespace n) => tools.Where(t => t.Namespace == n.Name).ToList();
    bool IsConnecting(CatalogNamespace n) => n.Pending && !tools.Any(t => t.Namespace == n.Name);
    static IEnumerable<string> NamesOf(CatalogNamespace n) => [n.Name, .. n.Aliases ?? []];

    // ---- Prompt section ----

    sealed record Entry(string Name, string Text, int Cost);

    /// <summary>
    /// The <c>codemode</c> prompt section: tools without a namespace, then one line per namespace. Declarations are included as far as
    /// <paramref name="budget"/> (estimated tokens) allows, and always for <paramref name="inline"/>. Null when there is nothing to list.
    /// </summary>
    public string? Section(double budget, IReadOnlySet<string> inline)
    {
        if (tools.Count == 0 && namespaces.Count == 0) return null;
        var sorted = namespaces.OrderBy(n => n.Name, StringComparer.InvariantCultureIgnoreCase).ThenBy(n => n.Name, StringComparer.Ordinal).ToList();
        var ungrouped = new List<Entry>();
        var groups = sorted.DistinctBy(n => n.Name).ToDictionary(n => n.Name, _ => new List<Entry>());
        foreach (var tool in tools)
        {
            var id = Names.ToIdentifier(tool.Name);
            var text = (id == tool.Name ? $"### `{id}`" : $"### `{id}` (`{tool.Name}`)") + "\n" + Declarations.Sample(tool).Trim();
            (tool.Namespace is { } ns && groups.TryGetValue(ns, out var group) ? group : ungrouped).Add(new(tool.Name, text, (text.Length + CharsPerToken - 1) / CharsPerToken));
        }
        var shown = SelectDeclarations([ungrouped, .. sorted.Select(n => groups[n.Name])], inline, budget);
        IEnumerable<string> Shown(List<Entry> entries) => entries.Where(e => shown.Contains(e.Name)).Select(e => $"\n{e.Text}\n");

        var lines = Shown(ungrouped).ToList();
        var unlisted = ungrouped.Where(e => !shown.Contains(e.Name)).Select(e => Names.ToIdentifier(e.Name)).ToList();
        if (unlisted.Count > 0) lines.Add($"Tools scripts can call: {string.Join(", ", unlisted)}");
        if (sorted.Count > 0) lines.Add("Namespaces of tools scripts can call; a namespace is not a tool, api(\"<namespace>\") shows its tools:");
        var heads = sorted.Select(n => IsConnecting(n) ? $"{n.Name} ({PendingNote})" : n.Name).ToList();
        var perLine = (int)Math.Floor((NamespaceLinesChars - heads.Sum(h => h.Length + 3)) / (double)Math.Max(sorted.Count, 1)) - 2;
        for (var i = 0; i < sorted.Count; i++)
        {
            var whole = Js.Collapse(sorted[i].Description ?? "");
            var summary = whole.Length <= perLine ? whole : perLine > 1 ? Js.Head(whole, perLine - 1).TrimEnd() + "…" : "";
            lines.Add($"- {heads[i]}{(summary.Length > 0 ? ": " + summary : "")}");
            lines.AddRange(Shown(groups[sorted[i].Name]));
        }
        return string.Join("\n", lines);
    }

    // In each round every group places its cheapest remaining tool, so every namespace is represented before any is complete.
    static HashSet<string> SelectDeclarations(IEnumerable<List<Entry>> groups, IReadOnlySet<string> inline, double budget)
    {
        var shown = new HashSet<string>(inline);
        var active = groups.Select(g => new Queue<Entry>(g.Where(e => !inline.Contains(e.Name)).OrderBy(e => e.Cost))).Where(q => q.Count > 0).ToList();
        while (active.Count > 0)
        {
            var next = new List<Queue<Entry>>();
            foreach (var queue in active)
            {
                if (queue.Peek().Cost > budget) continue;
                var entry = queue.Dequeue();
                budget -= entry.Cost;
                shown.Add(entry.Name);
                if (queue.Count > 0) next.Add(queue);
            }
            active = next;
        }
        return shown;
    }

    // ---- Search ----

    /// <summary>The best matches for a query. Within given namespaces their text is left out, because every candidate shares it.</summary>
    public List<ToolDeclaration> Search(string query, int limit, IReadOnlyList<CatalogNamespace>? within = null)
    {
        var byName = namespaces.DistinctBy(n => n.Name).ToDictionary(n => n.Name);
        var pool = within is null ? tools : tools.Where(t => within.Any(n => n.Name == t.Namespace)).ToList();
        var documents = pool.Select(t => new SearchDocument(t.Name, Ranking.SearchText(t),
            within is null && t.Namespace is { } ns && byName.TryGetValue(ns, out var n) ? $"{n.Name} {n.Description} {n.Instructions}" : null)).ToList();
        return Ranking.Rank(query, documents, limit).Select(i => pool[i]).ToList();
    }

    /// <summary>A name as models write it: <c>GitHub</c>, <c>mcp__github</c> and <c>github</c> are one name; <c>github.get_me</c> is <c>github__get_me</c>.</summary>
    static string Loose(string name)
    {
        var id = Names.ToIdentifier(name.Trim().Replace(".", "__").Replace("/", "__")).ToLowerInvariant();
        return id.StartsWith("mcp__", StringComparison.Ordinal) ? id[5..] : id;
    }

    List<CatalogNamespace> FindNamespaces(string name)
    {
        var wanted = Loose(name);
        return namespaces.Where(n => NamesOf(n).Any(a => Loose(a) == wanted)).ToList();
    }

    List<ToolDeclaration> FindTools(string name)
    {
        var wanted = Loose(name);
        if (tools.Where(t => Loose(t.Name) == wanted).ToList() is { Count: > 0 } named) return named;
        if (tools.Where(t => t.Namespace is not null && wanted == $"{Loose(t.Namespace)}__{Loose(t.Name)}").ToList() is { Count: > 0 } prefixed) return prefixed;
        return tools.Where(t => Loose(t.Name).EndsWith("__" + wanted, StringComparison.Ordinal)).Take(5).ToList();
    }

    // ---- Discovery globals ----

    static IEnumerable<JsonNode?> Flat(JsonArray args) => args.SelectMany(a => a is JsonArray inner ? inner : (IEnumerable<JsonNode?>)[a]);

    /// <summary>The namespaces a discovery call names, so that the host can wait for those still pending. A search across all names none.</summary>
    public List<CatalogNamespace> Named(string global, JsonArray args)
    {
        var names = global switch
        {
            "api" => Flat(args).Select(a => a is JsonObject o ? o["namespace"].Str() : a.Str()),
            "searchTools" => [args.ElementAtOrDefault(1).Get("namespace").Str()],
            _ => [args.ElementAtOrDefault(0).Str()],
        };
        var wanted = names.OfType<string>().Select(Loose).ToList();
        return namespaces.Where(n => NamesOf(n).Select(Loose).Any(a => wanted.Any(w => w == a || w.StartsWith(a + "__", StringComparison.Ordinal)))).ToList();
    }

    /// <summary>Answers a call of a discovery global as JSON text; null is <c>undefined</c>.</summary>
    public string? Discover(string global, JsonArray args)
    {
        var first = args.ElementAtOrDefault(0);
        switch (global)
        {
            case "api": return Js.Quote(new Answer(this).Run(Flat(args)));
            case "searchTools":
                if (first.Str() is not { } query) throw new ArgumentException("searchTools() expects a query string");
                var options = args.ElementAtOrDefault(1);
                var limit = options.Get("limit") is { } l ? l.Num() ?? 0 : DefaultSearchLimit;
                if (limit <= 0 || limit != Math.Floor(limit)) throw new ArgumentException("searchTools() limit must be a positive integer");
                var ns = options.Get("namespace");
                if (ns is not null && ns.Str() is null) throw new ArgumentException("searchTools() namespace must be a string");
                var found = Search(query, (int)Math.Min(limit, int.MaxValue), ns.Str() is { Length: > 0 } name ? FindNamespaces(name) : null);
                return Js.Stringify(new JsonArray(found.Select(t => (JsonNode)new JsonObject { ["name"] = Names.ToIdentifier(t.Name), ["description"] = Declarations.Sample(t) }).ToArray()));
            case "describeTool":
                if (first.Str() is not { } toolName) throw new ArgumentException("describeTool() expects a tool name");
                return tools.FirstOrDefault(t => t.Name == toolName || Names.ToIdentifier(t.Name) == toolName) is { } tool ? Js.Quote(Declarations.Sample(tool)) : null;
            case "describeNamespace":
                if (first.Str() is not { } nsName) throw new ArgumentException("describeNamespace() expects a namespace name");
                var id = Names.ToIdentifier(nsName);
                if (namespaces.FirstOrDefault(n => NamesOf(n).Any(a => a == nsName || Names.ToIdentifier(a) == id)) is not { } target) return null;
                var result = new JsonObject { ["name"] = target.Name };
                if (!string.IsNullOrEmpty(target.Description)) result["description"] = target.Description;
                if (!string.IsNullOrEmpty(target.Instructions)) result["instructions"] = target.Instructions;
                result["tools"] = new JsonArray(ToolsOf(target).Select(t => (JsonNode)Names.ToIdentifier(t.Name)!).ToArray());
                return Js.Stringify(result);
            default: throw new ArgumentException($"Unknown global \"{global}\"");
        }
    }

    enum Detail { Summary, Hit, Full }

    /// <summary>One <c>api()</c> answer: its blocks, the namespace headers already shown, and the named types it declares.</summary>
    sealed class Answer(Catalog catalog)
    {
        const int SearchLimit = 6, FullSearchHits = 2, NamespaceBudget = 6000, InstructionsChars = 400, HitDescriptionChars = 600;
        readonly List<string> _blocks = [];
        readonly HashSet<string> _headers = [];
        TypeWriter _types = new();

        public string Run(IEnumerable<JsonNode?> args)
        {
            foreach (var arg in args)
            {
                if (arg is JsonObject o)
                {
                    var query = o["query"].Str()?.Trim() ?? "";
                    var ns = o["namespace"].Str();
                    if (query.Length > 0) Search(query, ns, o["limit"].Num() is > 0 and var l ? (int)Math.Min(Math.Ceiling(l), int.MaxValue) : SearchLimit);
                    else if (ns is not null) Namespace(ns);
                    else _blocks.Add("// api() takes tool and namespace names, { query, namespace?, limit? } and { namespace }");
                    continue;
                }
                var name = arg.Str() ?? Js.Stringify(arg);
                if (catalog.FindNamespaces(name) is { Count: > 0 } found) { found.ForEach(View); continue; }
                if (catalog.FindTools(name) is { Count: > 0 } tools)
                    _blocks.Add(string.Join("\n", tools.Select(t => Lines(Header(t.Namespace), Signature(t, Detail.Full, _types)))));
                else
                {
                    _blocks.Add($"// no namespace or tool named \"{name}\"; searching instead");
                    Search(name, null, SearchLimit);
                }
            }
            return string.Join("\n\n", _types.Declarations.Concat(_blocks));
        }

        static string Lines(params IEnumerable<string> lines) => string.Join("\n", lines.Where(l => l.Length > 0));

        void Namespace(string name)
        {
            var found = catalog.FindNamespaces(name);
            if (found.Count == 0) _blocks.Add($"// no namespace named \"{name}\"");
            found.ForEach(View);
        }

        /// <summary>A namespace: whole documentation when it fits, else its signatures, else an index of its tools.</summary>
        void View(CatalogNamespace ns)
        {
            if (Fits(ns, Detail.Full) || Fits(ns, Detail.Summary)) return;
            var tools = catalog.ToolsOf(ns);
            var header = Header(ns.Name);
            var prefix = ns.Name + "__";
            var names = tools.Select(t => t.Name.StartsWith(prefix, StringComparison.Ordinal) ? t.Name[prefix.Length..] : t.Name).ToList();
            var called = tools.All(t => t.Name.StartsWith(prefix, StringComparison.Ordinal)) ? $", called as tools.{Names.ToIdentifier(prefix)}<name>(args)" : "";
            _blocks.Add(Lines(header,
                $"// {tools.Count} tools{called}. Signatures, several names at once: api({string.Join(", ", names.Take(2).Select(Js.Quote))}); search: api({{ query: \"what you want to do\", namespace: \"{ns.Name}\" }}).",
                string.Join(", ", names)));
        }

        bool Fits(CatalogNamespace ns, Detail detail)
        {
            var types = _types.Fork();
            var shown = _headers.Contains(ns.Name);
            var signatures = catalog.ToolsOf(ns).Select(t => Signature(t, detail, types)).ToList();
            var text = Lines([Header(ns.Name), .. signatures]);
            if (text.Length > NamespaceBudget)
            {
                if (!shown) _headers.Remove(ns.Name);
                return false;
            }
            _types = types;
            _blocks.Add(text);
            return true;
        }

        void Search(string query, string? ns, int limit)
        {
            var within = ns is null ? null : catalog.FindNamespaces(ns);
            if (within is { Count: > 0 })
            {
                var trial = new Answer(catalog);
                if (within.All(n => trial.Fits(n, Detail.Full))) { within.ForEach(n => Fits(n, Detail.Full)); return; }
            }
            var where = ns is null ? "" : $" in {ns}";
            var found = within is { Count: 0 } ? [] : catalog.Search(query, limit, within);
            if (found.Count == 0)
            {
                _blocks.Add(within is { Count: 0 } ? $"// no namespace named \"{ns}\"" : $"// nothing matches \"{query}\"{where}");
                if (within is not { Count: 0 }) Unsearched(within);
                return;
            }
            var lines = new List<string> { $"// best matches for \"{query}\"{where}" };
            for (var i = 0; i < found.Count; i++)
            {
                if (i >= FullSearchHits) { lines.Add(Brief(found[i])); continue; }
                if (Header(found[i].Namespace) is { Length: > 0 } header) lines.Add(header);
                lines.Add(Signature(found[i], Detail.Hit, _types));
            }
            if (found.Count > FullSearchHits) lines.Add("// full signatures: api(\"<name>\")");
            _blocks.Add(string.Join("\n", lines));
            Unsearched(within);
        }

        void Unsearched(IReadOnlyList<CatalogNamespace>? within)
        {
            var connecting = (within ?? catalog.Namespaces).Where(catalog.IsConnecting).Select(n => n.Name).ToList();
            if (connecting.Count > 0) _blocks.Add($"// not searched, still connecting: {string.Join(", ", connecting)}; look again in a later script, or call a tool by name");
        }

        /// <summary>The namespace and its instructions, the first time the answer mentions it; else empty.</summary>
        string Header(string? name)
        {
            if (name is null || !_headers.Add(name)) return "";
            var ns = catalog.Namespaces.FirstOrDefault(n => n.Name == name);
            var title = ns is not null && catalog.IsConnecting(ns) ? $"// {name} ({PendingNote})" : $"// {name}";
            var text = Js.Collapse(ns?.Instructions ?? "");
            return text.Length == 0 ? title : text.Length > InstructionsChars ? $"{title} (instructions: describeNamespace(\"{name}\"))" : $"{title}\n// {Comment(text)}";
        }

        static string Signature(ToolDeclaration tool, Detail detail, TypeWriter types)
        {
            var description = tool.Description?.Trim() ?? "";
            var first = FirstSentence(description);
            var whole = detail == Detail.Full || detail == Detail.Hit && description.Length <= HitDescriptionChars;
            string[] lines = whole ? description.Split('\n').Select(l => l.TrimEnd('\r')).ToArray() : [first.Length < description.Length ? first + " …" : first];
            var input = tool.Input is null ? "unknown" : types.Render(tool.Input, detail == Detail.Full, true);
            var output = tool.Output is null ? "unknown" : types.Render(tool.Output, detail == Detail.Full, false);
            return string.Join("\n", [.. lines.Where(l => l.Trim().Length > 0).Select(l => $"// {Comment(l)}"), $"tools.{Names.ToIdentifier(tool.Name)}(args: {input}): Promise<{output}>;"]);
        }

        static string Brief(ToolDeclaration tool)
        {
            var required = Declarations.StringSet(tool.Input.Get("required"));
            var parameters = (tool.Input.Get("properties") as JsonObject ?? []).Select(p => required.Contains(p.Key) ? p.Key : p.Key + "?");
            return $"{Names.ToIdentifier(tool.Name)}({string.Join(", ", parameters)}) — {FirstSentence(tool.Description?.Trim() ?? "")}";
        }
    }

    [GeneratedRegex(@"^(?:[^.\n]|\.(?=\S))*\.?")] private static partial Regex Sentence();
    /// <summary>Up to the first period followed by whitespace, or the first line. "e.g." does not end it.</summary>
    static string FirstSentence(string text) => Sentence().Match(text).Value.Trim();
    static string Comment(string text) => text.Replace("*/", "*\\/");

    /// <summary>
    /// Renders schemas as one-line types. A nested object schema with a <c>title</c> is declared once per answer and named where it is
    /// used; a different schema under a title already declared is written out.
    /// </summary>
    sealed class TypeWriter
    {
        const int NoteChars = 120, OutlineDepth = 2;
        enum Notes { Whole, Short, None }
        sealed class Context { public required JsonNode Root; public HashSet<string> Resolving = []; public int Expansions; public Notes Notes; public int DepthLimit; }

        OrderedDictionary<string, (JsonObject Schema, Notes Notes, string Text)> _named = [];

        public TypeWriter Fork() => new() { _named = new(_named) };
        public IEnumerable<string> Declarations => _named.Select(n => $"type {n.Key} = {n.Value.Text};");

        public string Render(JsonNode schema, bool full, bool input) => Type(schema, 0, new Context
        {
            Root = schema, Notes = full ? Notes.Whole : input ? Notes.Short : Notes.None, DepthLimit = !input && !full ? OutlineDepth : int.MaxValue,
        });

        string Type(JsonNode? node, int depth, Context c)
        {
            if (node.Bool() == false) return "never";
            if (node is not JsonObject s) return "unknown";
            if (s["$ref"].Str() is { } r)
            {
                if (c.Resolving.Contains(r) || c.Expansions >= Discovery.Declarations.MaxRefExpansions || Discovery.Declarations.ResolveRef(r, c.Root) is not { } target) return "unknown";
                c.Expansions++;
                c.Resolving.Add(r);
                try { return Type(target, depth, c); }
                finally { c.Resolving.Remove(r); }
            }
            if (s.TryGetPropertyValue("const", out var cv)) return Js.Stringify(cv);
            if (s["enum"] is JsonArray en) return Discovery.Declarations.Union(en.Select(Js.Stringify));
            if ((s["anyOf"] as JsonArray ?? s["oneOf"] as JsonArray) is { } variants) return Discovery.Declarations.Union(variants.Select(v => Type(v, depth, c)));
            if (s["allOf"] is JsonArray all) return Discovery.Declarations.Intersection(all.Select(p => Type(p, depth, c)));
            if (s["type"] is JsonArray types) return Discovery.Declarations.Union(types.Select(t => Type(Discovery.Declarations.WithType(s, t), depth, c)));
            return s["type"].Str() switch
            {
                "string" => "string", "number" or "integer" => "number", "boolean" => "boolean", "null" => "null",
                "array" => Array(s, depth, c), "object" => Object(s, depth, c),
                null when !s.ContainsKey("type") => s["properties"] is JsonObject || s.ContainsKey("additionalProperties") ? Object(s, depth, c) : s.ContainsKey("items") ? Array(s, depth, c) : "unknown",
                _ => "unknown",
            };
        }

        string Array(JsonObject s, int depth, Context c)
        {
            var item = Type(s["items"], depth, c);
            return IsCompound(item) ? $"({item})[]" : $"{item}[]";
        }

        string Object(JsonObject s, int depth, Context c)
        {
            var properties = s["properties"] as JsonObject;
            if (properties is not { Count: > 0 })
            {
                var additional = s["additionalProperties"];
                if (additional is JsonObject) return $"Record<string, {Type(additional, depth + 1, c)}>";
                return properties is not null && additional.Bool() != true ? "{}" : "object";
            }
            if (depth >= c.DepthLimit) return "{…}";
            var title = depth > 0 && c.DepthLimit == int.MaxValue && s["title"].Str() is { } t && Names.IsIdentifier(t) ? t : null;
            if (title is not null && _named.TryGetValue(title, out var known) && ReferenceEquals(known.Schema, s) && known.Notes == c.Notes) return title;
            var declared = title is not null && _named.ContainsKey(title);
            var required = Discovery.Declarations.StringSet(s["required"]);
            var text = $"{{ {string.Join("; ", properties.Select(p => $"{Discovery.Declarations.PropertyKey(p.Key)}{(required.Contains(p.Key) ? "" : "?")}: {Type(p.Value, depth + 1, c)}{Note(p.Value, c)}"))} }}";
            if (title is null || declared) return text;
            _named[title] = (s, c.Notes, text);
            return title;
        }

        static string Note(JsonNode? property, Context c)
        {
            if (c.Notes == Notes.None || property.Get("description").Str() is not { } description) return "";
            var text = Js.Collapse(description);
            if (text.EndsWith('.')) text = text[..^1];
            if (text.Length == 0) return "";
            if (c.Notes == Notes.Short && text.Length > NoteChars) text = Js.Head(text, NoteChars - 1).TrimEnd() + "…";
            return $" /* {Comment(text)} */";
        }

        /// <summary>Whether a type is a union or intersection at its top level, outside brackets and strings.</summary>
        static bool IsCompound(string type)
        {
            var depth = 0;
            for (var i = 0; i < type.Length; i++)
            {
                var ch = type[i];
                if (ch == '"') { while (++i < type.Length && type[i] != '"') if (type[i] == '\\') i++; }
                else if ("{([<".Contains(ch)) depth++;
                else if ("})]>".Contains(ch)) depth--;
                else if (depth == 0 && ch is '|' or '&') return true;
            }
            return false;
        }
    }
}
