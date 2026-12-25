using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Ai;

namespace TauSharp.CodingAgent;

/// <summary>Takes credentials out of text, because people send logs to others.</summary>
public static partial class LogMask
{
    public const string Hidden = "[hidden]";
    /// <summary>Shorter ones would blank out ordinary words.</summary>
    const int ShortestSecret = 8;

    [GeneratedRegex(@"-----BEGIN [^-\n]*PRIVATE KEY-----[\s\S]*?(?:-----END [^-\n]*PRIVATE KEY-----|$)")] private static partial Regex PrivateKey();
    [GeneratedRegex(@"(?<=://[^\s/:@]*:)[^\s/@]+(?=@)")] private static partial Regex UrlPassword();
    /// <summary>Keys and tokens that are known by how they start.</summary>
    [GeneratedRegex(@"\b(?:(?:sk|pk|rk|gsk|xai|pplx|nvapi|tvly|glpat|whsec)[-_][\w\-*.]{8,}|(?:hf|r8|npm)_[A-Za-z0-9]{20,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_\w{20,}|xox[a-z]-[\w-]{10,}|AIza[\w-]{30,}|ya29\.[\w.-]+|(?:AKIA|ASIA)[A-Z0-9]{16}\b|eyJ[\w-]{8,}\.[\w-]+(?:\.[\w-]*)?)")]
    private static partial Regex KnownToken();
    [GeneratedRegex(@"\b(?<scheme>Bearer|Basic)\s+(?=\S*[\d=])[\w.~+/=-]{8,}", RegexOptions.IgnoreCase)] private static partial Regex AuthScheme();
    /// <summary>Values with a telling name, as in <c>API_KEY=x</c>, <c>"token": "x"</c> or <c>?access_token=x</c>.</summary>
    [GeneratedRegex(@"(?<name>(?:api[-_]?key|access[-_]?key|private[-_]?key|account[-_]?key|secret|token|password|passwd|pwd|authorization|cookie|signature)[\\""']*\s*[:=]\s*)(?:\\?""[^""\n]*""|'[^'\n]*'|(?!\[hidden\])[^\s,;&""'\\]+)", RegexOptions.IgnoreCase)]
    private static partial Regex NamedValue();
    [GeneratedRegex(@"(?<name>\s(?:-u|--user)\s+[^\s:]+:|\s--?(?:[\w-]*-)?(?:password|token|secret|key)\s+)\S+", RegexOptions.IgnoreCase)] private static partial Regex Option();
    [GeneratedRegex(@"api[-_]?key|access[-_]?key|secret|token|passw|credential|authorization|cookie", RegexOptions.IgnoreCase)] private static partial Regex SecretName();
    [GeneratedRegex(@"(?:_API_KEY|_SECRET|_PASSWORD|_TOKEN|_ACCESS_KEY|_ACCESS_KEY_ID)$", RegexOptions.IgnoreCase)] private static partial Regex SecretVariable();

    /// <summary>Hides <paramref name="secrets"/>, everything that looks like a credential, and the name of the home directory.</summary>
    public static string Clean(string text, IEnumerable<string>? secrets = null)
    {
        if (secrets is not null) text = Hide(text, secrets);
        text = PrivateKey().Replace(text, Hidden);
        text = UrlPassword().Replace(text, Hidden);
        text = KnownToken().Replace(text, Hidden);
        text = AuthScheme().Replace(text, "${scheme} " + Hidden);
        text = NamedValue().Replace(text, "${name}" + Hidden);
        text = Option().Replace(text, "${name}" + Hidden);
        return ShortenHome(text, AppPaths.Home);
    }

    /// <summary>Hides exactly these values.</summary>
    public static string Hide(string text, IEnumerable<string> secrets)
    {
        // The longest first, so that a secret inside another one leaves no rest.
        foreach (var s in secrets.Where(s => s.Length >= ShortestSecret).Distinct().OrderByDescending(s => s.Length)) text = text.Replace(s, Hidden, StringComparison.Ordinal);
        return text;
    }

    internal static string ShortenHome(string text, string home)
    {
        home = home.TrimEnd('\\', '/');
        if (home.Length < 4) return text;
        // Windows paths also appear with forward slashes, and with doubled backslashes inside JSON.
        var pattern = string.Join(@"(?:\\\\|\\|/)", home.Split('\\', '/').Select(Regex.Escape)) + @"(?![\w-])";
        return Regex.Replace(text, pattern, "~", OperatingSystem.IsLinux() ? RegexOptions.None : RegexOptions.IgnoreCase);
    }

    /// <summary>The credentials TauSharp itself knows: saved ones, those in its configuration files, and those in the environment.</summary>
    public static IReadOnlyList<string> KnownSecrets(string agentDir, ICredentialStore credentials)
    {
        var found = new HashSet<string>();
        void Add(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (value[0] is not ('!' or '$')) found.Add(value);
            // The setting can name the place of the key instead of holding it.
            if (ConfigValue.Known(value) is not { } known) return;
            found.Add(known.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? known[7..].Trim() : known);
        }
        void Walk(JsonNode? node, bool all)
        {
            if (node is JsonArray list) foreach (var i in list) Walk(i, all);
            if (node is not JsonObject o) return;
            foreach (var (name, value) in o)
                if (value.Str() is { } text) { if (all || SecretName().IsMatch(name)) Add(text); }
                else Walk(value, all || name.Equals("headers", StringComparison.OrdinalIgnoreCase));
        }
        void Try(Action read) { try { read(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { /* What the text looks like still counts. */ } }

        Try(() =>
        {
            foreach (var id in credentials.List().Keys)
                if (credentials.Get(id) is { } c) { Add(c.Key); Add(c.Access); Add(c.Refresh); Walk(Json.ToNode(c), false); }
        });
        foreach (var file in new[] { "models.json", "mcp.json" })
            Try(() => { if (Path.Combine(agentDir, file) is var path && File.Exists(path)) Walk(Json.ParseObject(AtomicFile.ReadAllText(path)), false); });
        foreach (System.Collections.DictionaryEntry v in Environment.GetEnvironmentVariables())
            if (SecretVariable().IsMatch((string)v.Key) && v.Value is string text && text.Length > 0) found.Add(text);
        return [.. found.Where(s => s.Length >= ShortestSecret)];
    }
}
