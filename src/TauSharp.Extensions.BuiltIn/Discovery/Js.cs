using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TauSharp.Extensions.BuiltIn.Discovery;

/// <summary>JSON as scripts see it: parsing with a script-sized depth limit and text identical to <c>JSON.stringify</c>.</summary>
static class Js
{
    /// <summary>Deepest nesting that crosses the sandbox boundary.</summary>
    public const int MaxDepth = 1000;
    static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = MaxDepth };

    public static JsonNode? Parse(string json) => JsonNode.Parse(json, null, ParseOptions);

    public static string Stringify(JsonNode? node)
    {
        var sb = new StringBuilder();
        Write(sb, node);
        return sb.ToString();
    }

    public static string Quote(string text)
    {
        var sb = new StringBuilder(text.Length + 2);
        Write(sb, text);
        return sb.ToString();
    }

    static void Write(StringBuilder sb, JsonNode? node)
    {
        switch (node)
        {
            case null: sb.Append("null"); break;
            case JsonObject o:
                sb.Append('{');
                var first = true;
                foreach (var (name, value) in o)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    Write(sb, name);
                    sb.Append(':');
                    Write(sb, value);
                }
                sb.Append('}');
                break;
            case JsonArray a:
                sb.Append('[');
                for (var i = 0; i < a.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    Write(sb, a[i]);
                }
                sb.Append(']');
                break;
            default:
                switch (node.GetValueKind())
                {
                    case JsonValueKind.String: Write(sb, node.AsValue().TryGetValue<string>(out var s) ? s : JsonSerializer.Deserialize<string>(node.ToJsonString())!); break;
                    case JsonValueKind.Number: sb.Append(Number(node.ToJsonString())); break;
                    default: sb.Append(node.ToJsonString()); break;
                }
                break;
        }
    }

    static string Number(string raw)
    {
        if (raw.AsSpan().IndexOfAny('.', 'e', 'E') < 0) return raw;
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? Number(d) : raw;
    }

    /// <summary>A number the way JavaScript prints it: no exponent between 1e-7 and 1e21.</summary>
    public static string Number(double d)
    {
        var text = d.ToString("R", CultureInfo.InvariantCulture);
        var e = text.IndexOf('E');
        if (e < 0) return text;
        var abs = Math.Abs(d);
        if (abs is >= 1e-6 and < 1e21) return d.ToString("0.#################################", CultureInfo.InvariantCulture);
        var exponent = int.Parse(text.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        return $"{text[..e]}e{(exponent < 0 ? "-" : "+")}{Math.Abs(exponent)}";
    }

    static void Write(StringBuilder sb, string text)
    {
        sb.Append('"');
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) sb.Append(c).Append(text[++i]);
                    else if (c < ' ' || char.IsSurrogate(c)) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    /// <summary>The first <paramref name="chars"/> characters, without splitting a surrogate pair.</summary>
    public static string Head(string text, int chars)
    {
        if (chars >= text.Length) return text;
        chars = Math.Max(0, chars);
        return text[..(chars > 0 && char.IsHighSurrogate(text[chars - 1]) ? chars - 1 : chars)];
    }

    /// <summary>The last <paramref name="chars"/> characters, without splitting a surrogate pair.</summary>
    public static string Tail(string text, int chars)
    {
        if (chars >= text.Length) return text;
        var start = text.Length - Math.Max(0, chars);
        return text[(start < text.Length && char.IsLowSurrogate(text[start]) ? start + 1 : start)..];
    }

    public static string Truncate(string text, int maxChars) => text.Length > maxChars ? Head(text, maxChars - 3) + "..." : text;

    /// <summary>Runs of whitespace as one space, trimmed.</summary>
    public static string Collapse(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
