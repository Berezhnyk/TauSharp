using System.Text.Json;
using System.Text.Json.Nodes;
using TauSharp.Ai;
using TauSharp.Extensions.BuiltIn.Discovery;

namespace TauSharp.Extensions.BuiltIn.Codemode;

/// <summary>A script and the settings of its optional first line, <c>// @options: {"max_output_tokens": 2000, "timeout_ms": 30000}</c>.</summary>
/// <param name="Code">The script with the options line emptied, so line numbers are unchanged.</param>
sealed record ScriptSource(string Code, long? MaxOutputTokens = null, int? TimeoutMs = null)
{
    const string Prefix = "// @options:";
    const string Fields = "`max_output_tokens` and `timeout_ms`";
    const double MaxSafeInteger = 9007199254740991;

    /// <summary>For providers with grammar-constrained tool input. It only fixes the shape of the options line.</summary>
    public const string Grammar = """

        start: options_source | plain_source
        options_source: OPTIONS_LINE NEWLINE SOURCE
        plain_source: SOURCE

        OPTIONS_LINE: /[ \t]*\/\/ @options:[^\r\n]*/
        NEWLINE: /\r?\n/
        SOURCE: /[\s\S]+/

        """;

    public static ScriptSource Parse(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            throw new ArgumentException("Expected JavaScript source text (non-empty). Provide JS only, optionally with a first line `// @options: {\"max_output_tokens\": 1000}`.");
        var lines = input.Split('\n');
        for (var i = 1; i < lines.Length; i++)
            if (lines[i].TrimStart().StartsWith(Prefix, StringComparison.Ordinal))
                throw new ArgumentException($"The {Prefix} line must be the first line of the input; found one on line {i + 1}");
        var first = lines[0].TrimEnd('\r').TrimStart();
        if (!first.StartsWith(Prefix, StringComparison.Ordinal)) return new(input);
        var code = lines.Length == 1 ? "" : input[lines[0].Length..];
        if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("The @options line must be followed by JavaScript source on subsequent lines");
        return ParseOptions(code, first[Prefix.Length..].Trim());
    }

    static ScriptSource ParseOptions(string code, string json)
    {
        JsonNode? value = null;
        if (json.Length > 0)
            try { value = Js.Parse(json); }
            catch (JsonException e) { throw new ArgumentException($"@options must be valid JSON with supported fields {Fields}: {e.Message}"); }
        if (value is not JsonObject options) throw new ArgumentException($"@options must be a JSON object with supported fields {Fields}");
        var source = new ScriptSource(code);
        foreach (var (key, field) in options)
        {
            var number = field.Num() is { } d && d >= 0 && d <= MaxSafeInteger && Math.Floor(d) == d ? d : -1;
            source = key switch
            {
                "max_output_tokens" when number >= 0 => source with { MaxOutputTokens = (long)number },
                "max_output_tokens" => throw new ArgumentException("@options field `max_output_tokens` must be a non-negative safe integer"),
                "timeout_ms" when number is > 0 and <= int.MaxValue => source with { TimeoutMs = (int)number },
                "timeout_ms" => throw new ArgumentException($"@options field `timeout_ms` must be a positive integer up to {int.MaxValue}"),
                _ => throw new ArgumentException($"@options only supports {Fields}; got `{key}`"),
            };
        }
        return source;
    }
}
