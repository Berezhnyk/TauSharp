using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TauSharp.Ai;

/// <summary>JSON Schema validation for tool arguments, with coercion of the loose values that models produce.</summary>
public static class Schema
{
    /// <summary>Coerces and validates. Returns the arguments to use, or the list of problems.</summary>
    public static (JsonObject? Value, List<string> Errors) ValidateArguments(JsonObject schema, JsonObject args)
    {
        var value = Coerce(schema, args.DeepClone(), schema, 0) as JsonObject ?? args;
        var errors = new List<string>();
        Check(schema, value, "", schema, errors, 0);
        return errors.Count == 0 ? (value, errors) : (null, errors);
    }

    public static List<string> Validate(JsonObject schema, JsonNode? value)
    {
        var errors = new List<string>();
        Check(schema, value, "", schema, errors, 0);
        return errors;
    }

    static JsonObject? Deref(JsonNode? s, JsonObject root)
    {
        for (var i = 0; i < 16 && s.Get("$ref").Str() is { } r; i++)
        {
            JsonNode? n = root;
            foreach (var p in r.TrimStart('#').Split('/', StringSplitOptions.RemoveEmptyEntries)) n = n.Get(p.Replace("~1", "/").Replace("~0", "~"));
            s = n;
        }
        return s as JsonObject;
    }

    static IEnumerable<string> Types(JsonObject s) => s["type"] switch
    {
        JsonArray a => a.Select(x => x.Str() ?? ""), JsonValue v when v.Str() is { } t => [t], _ => [],
    };

    static string TypeOf(JsonNode? v) => v?.GetValueKind() switch
    {
        null or JsonValueKind.Null => "null", JsonValueKind.Object => "object", JsonValueKind.Array => "array",
        JsonValueKind.String => "string", JsonValueKind.True or JsonValueKind.False => "boolean", _ => "number",
    };

    static bool Is(JsonNode? v, string type) => type switch
    {
        "integer" => v.Num() is { } d && Math.Floor(d) == d, _ => TypeOf(v) == type,
    };

    static JsonNode? Coerce(JsonNode? schemaNode, JsonNode? v, JsonObject root, int depth)
    {
        if (depth > 64 || Deref(schemaNode, root) is not { } s) return v;
        var types = Types(s).ToList();
        if (types.Count > 0 && !types.Any(t => Is(v, t)))
        {
            foreach (var t in types)
            {
                JsonNode? c = null;
                if (v.Str() is { } str)
                {
                    if (t is "number" or "integer" && double.TryParse(str.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)) c = Math.Floor(d) == d && Math.Abs(d) < 1e15 ? (long)d : d;
                    else if (t == "boolean" && bool.TryParse(str, out var b)) c = b;
                    else if (t is "array" or "object" && str.TrimStart() is ['[' or '{', ..])
                        try { c = JsonNode.Parse(str); if (TypeOf(c) != t) c = null; } catch (JsonException) { }
                }
                else if (t == "string" && v is JsonValue && TypeOf(v) is "number" or "boolean") c = v!.ToJsonString();
                if (c is null && t == "array" && v is not null and not JsonArray) c = new JsonArray(v.DeepClone());
                if (c is not null) { v = c; break; }
            }
        }
        if (v is JsonObject o)
        {
            var required = (s["required"] as JsonArray)?.Select(x => x.Str()).ToHashSet() ?? [];
            foreach (var (name, ps) in s["properties"] as JsonObject ?? [])
            {
                if (!o.TryGetPropertyValue(name, out var pv)) continue;
                if (pv is null && !required.Contains(name) && Deref(ps, root) is { } pso && !Types(pso).Contains("null")) { o.Remove(name); continue; }
                var c = Coerce(ps, pv, root, depth + 1);
                if (!ReferenceEquals(c, pv)) o[name] = c;
            }
        }
        else if (v is JsonArray a && s["items"] is JsonObject items)
            for (var i = 0; i < a.Count; i++)
            {
                var c = Coerce(items, a[i], root, depth + 1);
                if (!ReferenceEquals(c, a[i])) a[i] = c;
            }
        return v;
    }

    static string At(string path) => path.Length == 0 ? "(root)" : path;
    static string Join(string path, string name) => path.Length == 0 ? name : path + "." + name;

    static void Check(JsonNode? node, JsonNode? v, string path, JsonObject root, List<string> e, int depth)
    {
        if (depth > 64) return;
        if (node.Bool() == false) { e.Add($"{At(path)}: not allowed"); return; }
        if (Deref(node, root) is not { } s) return;

        var types = Types(s).ToList();
        if (types.Count > 0 && !types.Any(t => Is(v, t))) { e.Add($"{At(path)}: expected {string.Join(" or ", types)}, got {TypeOf(v)}"); return; }
        if (s["enum"] is JsonArray en && !en.Any(x => JsonNode.DeepEquals(x, v))) e.Add($"{At(path)}: expected one of {string.Join(", ", en.Select(x => x?.ToJsonString() ?? "null"))}");
        if (s.TryGetPropertyValue("const", out var cv) && !JsonNode.DeepEquals(cv, v)) e.Add($"{At(path)}: expected {cv?.ToJsonString() ?? "null"}");

        foreach (var sub in s["allOf"] as JsonArray ?? []) Check(sub, v, path, root, e, depth + 1);
        foreach (var (key, exact) in new[] { ("anyOf", false), ("oneOf", true) })
            if (s[key] is JsonArray alts)
            {
                var ok = alts.Count(a => { var t = new List<string>(); Check(a, v, path, root, t, depth + 1); return t.Count == 0; });
                if (ok == 0) e.Add($"{At(path)}: does not match any allowed form");
                else if (exact && ok > 1) e.Add($"{At(path)}: matches more than one form");
            }
        if (s["not"] is { } not) { var t = new List<string>(); Check(not, v, path, root, t, depth + 1); if (t.Count == 0) e.Add($"{At(path)}: matches a forbidden form"); }

        if (v is JsonObject o)
        {
            foreach (var r in s["required"] as JsonArray ?? []) if (r.Str() is { } name && !o.ContainsKey(name)) e.Add($"{Join(path, name)}: missing");
            var props = s["properties"] as JsonObject;
            var patterns = s["patternProperties"] as JsonObject;
            foreach (var (name, pv) in o)
            {
                var known = false;
                if (props is not null && props.TryGetPropertyValue(name, out var ps)) { known = true; Check(ps, pv, Join(path, name), root, e, depth + 1); }
                foreach (var (pat, pps) in patterns ?? []) if (Regex.IsMatch(name, pat)) { known = true; Check(pps, pv, Join(path, name), root, e, depth + 1); }
                if (known) continue;
                if (s["additionalProperties"].Bool() == false) e.Add($"{Join(path, name)}: unknown property");
                else if (s["additionalProperties"] is JsonObject ap) Check(ap, pv, Join(path, name), root, e, depth + 1);
            }
            if (s["minProperties"].Int() is { } mp && o.Count < mp) e.Add($"{At(path)}: needs at least {mp} properties");
        }
        else if (v is JsonArray a)
        {
            if (s["minItems"].Int() is { } min && a.Count < min) e.Add($"{At(path)}: needs at least {min} items");
            if (s["maxItems"].Int() is { } max && a.Count > max) e.Add($"{At(path)}: allows at most {max} items");
            var prefix = s["prefixItems"] as JsonArray;
            for (var i = 0; i < a.Count; i++)
                Check(prefix is not null && i < prefix.Count ? prefix[i] : s["items"], a[i], $"{path}[{i}]", root, e, depth + 1);
        }
        else if (v.Str() is { } str)
        {
            if (s["minLength"].Int() is { } min && str.Length < min) e.Add($"{At(path)}: shorter than {min} characters");
            if (s["maxLength"].Int() is { } max && str.Length > max) e.Add($"{At(path)}: longer than {max} characters");
            if (s["pattern"].Str() is { } pat && !Regex.IsMatch(str, pat)) e.Add($"{At(path)}: does not match pattern {pat}");
        }
        else if (v.Num() is { } d)
        {
            if (s["minimum"].Num() is { } min && d < min) e.Add($"{At(path)}: must be at least {min}");
            if (s["maximum"].Num() is { } max && d > max) e.Add($"{At(path)}: must be at most {max}");
            if (s["exclusiveMinimum"].Num() is { } xmin && d <= xmin) e.Add($"{At(path)}: must be greater than {xmin}");
            if (s["exclusiveMaximum"].Num() is { } xmax && d >= xmax) e.Add($"{At(path)}: must be less than {xmax}");
        }
    }
}

/// <summary>Small fluent builder for tool parameter schemas.</summary>
public static class S
{
    public static JsonObject Object(params (string Name, JsonObject Schema, bool Required)[] props)
    {
        var p = new JsonObject(); var req = new JsonArray();
        foreach (var (n, s, r) in props) { p[n] = s; if (r) req.Add(n); }
        var o = new JsonObject { ["type"] = "object", ["properties"] = p };
        if (req.Count > 0) o["required"] = req;
        return o;
    }
    static JsonObject T(string type, string? d) { var o = new JsonObject { ["type"] = type }; if (d is not null) o["description"] = d; return o; }
    public static JsonObject String(string? description = null) => T("string", description);
    public static JsonObject Number(string? description = null) => T("number", description);
    public static JsonObject Integer(string? description = null) => T("integer", description);
    public static JsonObject Boolean(string? description = null) => T("boolean", description);
    public static JsonObject Array(JsonObject items, string? description = null) { var o = T("array", description); o["items"] = items; return o; }
    public static JsonObject Enum(string? description, params string[] values) { var o = T("string", description); o["enum"] = new JsonArray(values.Select(v => (JsonNode)v!).ToArray()); return o; }
}
