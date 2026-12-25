using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Ai;

namespace TauSharp.Extensions.BuiltIn.Discovery;

/// <summary>A tool as scripts see it. <see cref="Input"/> and <see cref="Output"/> are JSON Schemas; null means unknown.</summary>
sealed record ToolDeclaration(string Name, string? Description, JsonNode? Input, JsonNode? Output, string? Namespace = null);

/// <summary>Renders tool declarations and JSON Schemas as TypeScript.</summary>
static partial class Declarations
{
    /// <summary>Largest rendered input type, in characters, before it becomes <c>unknown</c>.</summary>
    const int InputMaxChars = 16_000;
    /// <summary>Local <c>$ref</c> expansions per rendered schema, so shared definitions cannot blow up the output.</summary>
    public const int MaxRefExpansions = 32;
    const string Indent = "  ";
    const int MaxTagChars = 80;
    static readonly string[] TagKeywords = ["minimum", "exclusiveMinimum", "maximum", "exclusiveMaximum", "multipleOf", "minLength", "maxLength", "pattern", "format", "minItems", "maxItems"];
    static readonly HashSet<string> LowerBounds = ["minimum", "exclusiveMinimum", "minLength", "minItems"];
    static readonly HashSet<string> UpperBounds = ["maximum", "exclusiveMaximum", "maxLength", "maxItems"];

    /// <summary>One tool as a member of <c>tools</c>: <c>name(args: T): Promise&lt;R&gt;;</c>.</summary>
    public static string Signature(ToolDeclaration tool) =>
        $"{Names.ToIdentifier(tool.Name)}(args: {(tool.Input is null ? "unknown" : ToType(tool.Input, InputMaxChars))}): Promise<{OutputType(tool.Output)}>;";

    /// <summary>The description followed by the tool's declaration, for listings and <c>ALL_TOOLS</c>.</summary>
    public static string Sample(ToolDeclaration tool) =>
        $"{tool.Description?.Trim() ?? ""}\n\ncodemode tool declaration:\n```ts\ndeclare const tools: {{ {Signature(tool)} }};\n```";

    static string OutputType(JsonNode? schema) => schema is null ? "unknown" : ToType(schema);

    /// <summary>What a call resolves to, in one line, or null for a string, which is the default the model is told about.</summary>
    public static string? DescribeOutput(string name, JsonNode? schema)
    {
        var type = OutputType(schema);
        if (type == "string") return null;
        var fields = schema is null ? null : Fields(schema, schema, 1) ?? UnionFields(schema, schema);
        if (fields is not null) return $"`{fields}`";
        return type.Contains('\n') ? $"a value; `await api({Js.Quote(name)})` shows its type" : $"`{type}`";
    }

    static string? Fields(JsonNode? schema, JsonNode root, int depth)
    {
        var s = FollowRef(schema, root);
        if (s.Get("type").Str() != "object" || s.Get("properties") is not JsonObject properties) return null;
        var required = StringSet(s.Get("required"));
        var fields = properties.Select(p =>
        {
            var nested = FollowRef(p.Value, root) is JsonObject f && f.TryGetPropertyValue("const", out var c) ? Js.Stringify(c)
                : depth > 0 ? Fields(p.Value, root, depth - 1) : null;
            return $"{p.Key}{(required.Contains(p.Key) ? "" : "?")}{(nested is null ? "" : $": {nested}")}";
        });
        return $"{{ {string.Join(", ", fields)} }}";
    }

    static string? UnionFields(JsonNode schema, JsonNode root)
    {
        var s = FollowRef(schema, root);
        if ((s.Get("anyOf") ?? s.Get("oneOf")) is not JsonArray { Count: > 0 } variants) return null;
        var described = variants.Select(v => Fields(v, root, 0)).ToList();
        return described.Contains(null) ? null : string.Join(" | ", described);
    }

    static JsonNode? FollowRef(JsonNode? schema, JsonNode root)
    {
        var seen = new HashSet<JsonNode>(ReferenceEqualityComparer.Instance);
        while (schema is JsonObject && seen.Add(schema) && schema.Get("$ref").Str() is { } r && ResolveRef(r, root) is { } target) schema = target;
        return schema;
    }

    public static HashSet<string> StringSet(JsonNode? node) => (node as JsonArray ?? []).Select(n => n.Str()).OfType<string>().ToHashSet();

    /// <summary>The subschema a local <c>$ref</c> names, or null for remote references and references that name nothing.</summary>
    public static JsonNode? ResolveRef(string reference, JsonNode? root)
    {
        if (reference != "#" && !reference.StartsWith("#/", StringComparison.Ordinal)) return null;
        var current = root;
        foreach (var segment in (reference.Length > 2 ? reference[2..] : "").Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var key = Uri.UnescapeDataString(segment).Replace("~1", "/").Replace("~0", "~");
            if (current is not JsonObject o || !o.TryGetPropertyValue(key, out current)) return null;
        }
        return current is JsonObject || current.Bool() is not null ? current : null;
    }

    public static string Union(IEnumerable<string> types)
    {
        var unique = types.Distinct().ToList();
        return unique.Contains("unknown") ? "unknown" : unique.Count == 0 ? "never" : string.Join(" | ", unique);
    }

    public static string Intersection(IEnumerable<string> types)
    {
        var parts = types.Where(p => p != "unknown").ToList();
        return parts.Count == 0 ? "unknown" : string.Join(" & ", parts.Select(p => p.Contains(" | ") ? $"({p})" : p));
    }

    public static string PropertyKey(string name) => Names.IsIdentifier(name) ? name : Js.Quote(name);

    public static JsonObject WithType(JsonObject schema, JsonNode? type)
    {
        var copy = (JsonObject)schema.DeepClone();
        copy["type"] = type?.DeepClone();
        return copy;
    }

    sealed class Context(JsonNode root, bool tags)
    {
        public JsonNode Root => root;
        public bool Tags => tags;
        public HashSet<string> Resolving { get; } = [];
        public int Expansions;
    }

    /// <summary>
    /// A JSON Schema as a TypeScript type. Objects take one line, or one per property with <c>//</c> comments when a property has a
    /// description or constraints. A result over <paramref name="maxChars"/> is rendered without constraints, then as <c>unknown</c>.
    /// </summary>
    public static string ToType(JsonNode schema, int? maxChars = null)
    {
        var type = ToType(schema, new Context(schema, true));
        if (maxChars is not { } max || type.Length <= max) return type;
        type = ToType(schema, new Context(schema, false));
        return type.Length <= max ? type : "unknown";
    }

    static string ToType(JsonNode? node, Context c)
    {
        if (node.Bool() == false) return "never";
        if (node is not JsonObject s) return "unknown";
        if (s["$ref"].Str() is { } r)
        {
            if (c.Resolving.Contains(r) || c.Expansions >= MaxRefExpansions || ResolveRef(r, c.Root) is not { } target) return "unknown";
            c.Expansions++;
            c.Resolving.Add(r);
            try { return ToType(target, c); }
            finally { c.Resolving.Remove(r); }
        }
        if (s.TryGetPropertyValue("const", out var cv)) return Js.Stringify(cv);
        if (s["enum"] is JsonArray en) return Union(en.Select(Js.Stringify));
        if ((s["anyOf"] as JsonArray ?? s["oneOf"] as JsonArray) is { } variants) return Union(variants.Select(v => ToType(v, c)));
        if (s["allOf"] is JsonArray all) return Intersection(all.Select(p => ToType(p, c)));
        if (s["type"] is JsonArray types) return Union(types.Select(t => ToType(WithType(s, t), c)));
        return s["type"].Str() switch
        {
            "string" => "string", "number" or "integer" => "number", "boolean" => "boolean", "null" => "null",
            "array" => ArrayType(s, c), "object" => ObjectType(s, c),
            null when !s.ContainsKey("type") => s.ContainsKey("properties") || s.ContainsKey("additionalProperties") || s.ContainsKey("required") ? ObjectType(s, c)
                : s.ContainsKey("items") || s.ContainsKey("prefixItems") ? ArrayType(s, c) : "unknown",
            _ => "unknown",
        };
    }

    static string ArrayType(JsonObject s, Context c)
    {
        if (s.TryGetPropertyValue("items", out var items) && items is not JsonArray) return $"Array<{ToType(items, c)}>";
        return (s["prefixItems"] as JsonArray ?? items as JsonArray) is { Count: > 0 } tuple ? $"[{string.Join(", ", tuple.Select(i => ToType(i, c)))}]" : "unknown[]";
    }

    static string ObjectType(JsonObject s, Context c)
    {
        var properties = s["properties"] as JsonObject ?? [];
        var required = StringSet(s["required"]);
        var names = properties.Select(p => p.Key).Order(StringComparer.Ordinal).ToList();
        var members = names.Select(n => $"{PropertyKey(n)}{(required.Contains(n) ? "" : "?")}: {ToType(properties[n], c)};").ToList();
        if (s.TryGetPropertyValue("additionalProperties", out var extra))
        {
            if (extra.Bool() != false) members.Add($"[key: string]: {ToType(extra, c)};");
        }
        else if (names.Count == 0) members.Add("[key: string]: unknown;");
        if (members.Count == 0) return "{}";
        var comments = names.Select(n =>
        {
            var lines = (properties[n].Get("description").Str() ?? "").Trim().Split('\r', '\n', '\u2028', '\u2029').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            if (c.Tags && ConstraintTags(properties[n]) is { Length: > 0 } tags) lines.Add(tags);
            return lines;
        }).ToList();
        if (comments.All(l => l.Count == 0)) return $"{{ {string.Join(" ", members)} }}";
        var output = new List<string> { "{" };
        for (var i = 0; i < members.Count; i++)
        {
            if (i < comments.Count) output.AddRange(comments[i].Select(l => $"{Indent}// {l}"));
            output.Add(Indent + (i < comments.Count ? members[i].Replace("\n", "\n" + Indent) : members[i]));
        }
        output.Add("}");
        return string.Join("\n", output);
    }

    [GeneratedRegex(@"[\r\n\u2028\u2029]")] private static partial Regex LineTerminator();

    /// <summary>Constraints that the TypeScript type cannot express: <c>@integer @minimum 1 @default 20</c>.</summary>
    static string ConstraintTags(JsonNode? node)
    {
        if (node is not JsonObject property) return "";
        // Optional fields such as Pydantic's `int | None` keep their constraints in the non-null branch; both apply.
        var variants = ((property["anyOf"] as JsonArray ?? property["oneOf"] as JsonArray) ?? []).Where(v => v.Get("type").Str() != "null").ToList();
        List<Dictionary<string, JsonNode?>> schemas = [Bounds(property)];
        if (variants is [JsonObject branch]) schemas.Add(Bounds(branch));

        var tags = new List<string>();
        if (schemas.Any(s => s.GetValueOrDefault("type") is var t && (t.Str() == "integer" || t is JsonArray a && a.Any(x => x.Str() == "integer")))) tags.Add("@integer");
        foreach (var keyword in TagKeywords)
        {
            var values = schemas.Select(s => s.GetValueOrDefault(keyword)).ToList();
            if (LowerBounds.Contains(keyword) || UpperBounds.Contains(keyword))
            {
                var numbers = values.Select(v => v.Num()).OfType<double>().ToList();
                if (numbers.Count > 0) tags.Add($"@{keyword} {Js.Number(LowerBounds.Contains(keyword) ? numbers.Max() : numbers.Min())}");
                continue;
            }
            foreach (var value in values.Select(v => v.Str() ?? (v.Num() is { } d ? Js.Number(d) : null)).OfType<string>().Distinct()) tags.Add($"@{keyword} {value}");
        }
        if (schemas.Any(s => s.GetValueOrDefault("uniqueItems").Bool() == true)) tags.Add("@uniqueItems");
        if (property["default"] is { } fallback) tags.Add($"@default {Js.Stringify(fallback)}");
        if (property["deprecated"].Bool() == true) tags.Add("@deprecated");
        return string.Join(" ", tags.Where(t => t.Length <= MaxTagChars)
            .Select(t => LineTerminator().Replace(t, m => "\\u" + ((int)m.Value[0]).ToString("x4", CultureInfo.InvariantCulture))));
    }

    // Draft-04 and OpenAPI 3.0 make minimum and maximum exclusive with a boolean exclusiveMinimum or exclusiveMaximum.
    static Dictionary<string, JsonNode?> Bounds(JsonObject schema)
    {
        var s = schema.ToDictionary(p => p.Key, p => p.Value);
        foreach (var (bound, exclusive) in new[] { ("minimum", "exclusiveMinimum"), ("maximum", "exclusiveMaximum") })
            if (s.GetValueOrDefault(exclusive).Bool() == true) { s[exclusive] = s.GetValueOrDefault(bound); s.Remove(bound); }
        return s;
    }
}
