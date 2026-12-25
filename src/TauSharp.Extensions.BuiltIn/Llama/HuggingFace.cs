using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Ai;

namespace TauSharp.Extensions.BuiltIn.Llama;

sealed record HubModel(string Id, long Downloads);
/// <param name="Size">Total size of the files; null when it is not known.</param>
sealed record Quantization(string Name, double? Size);
/// <param name="Gated">Null, <c>auto</c> or <c>manual</c>.</param>
sealed record HubDetails(string Id, string? Gated, IReadOnlyList<Quantization> Quantizations);

/// <summary>Finds GGUF models on Hugging Face. The llama.cpp server does the download itself.</summary>
sealed partial class HuggingFaceClient(string? token = null, string baseUrl = "https://huggingface.co", HttpClient? http = null)
{
    [GeneratedRegex(@"(?:^|[-_.])((?:UD-)?(?:IQ\d(?:_[A-Z0-9]+)+|Q\d(?:_[A-Z0-9]+)+|BF16|F16|F32|MXFP\d(?:_[A-Z0-9]+)*))$", RegexOptions.IgnoreCase)] private static partial Regex QuantizationName();
    [GeneratedRegex(@"-\d{5}-of-\d{5}$")] private static partial Regex ShardSuffix();
    [GeneratedRegex(@"(?:^|;)t=(\d+)")] private static partial Regex RateLimitDelay();

    /// <summary><c>HF_TOKEN</c>, or the token file that the Hugging Face tools write.</summary>
    public static string? FindToken()
    {
        static string? Env(string name) => Environment.GetEnvironmentVariable(name)?.Trim() is { Length: > 0 } v ? v : null;
        if (Env("HF_TOKEN") is { } direct) return direct;
        string?[] paths =
        [
            Env("HF_TOKEN_PATH"), Env("HF_HOME") is { } home ? Path.Combine(home, "token") : null, Env("XDG_CACHE_HOME") is { } cache ? Path.Combine(cache, "huggingface", "token") : null,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "huggingface", "token"),
        ];
        foreach (var path in paths.OfType<string>())
            try { if (File.ReadAllText(path).Trim() is { Length: > 0 } t) return t; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    async Task<JsonNode?> Get(string path, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + path);
            if (token is not null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            using var response = await (http ?? ProviderHttp.Client()).SendAsync(request, limit.Token);
            JsonNode? payload = null;
            try { payload = JsonNode.Parse(await response.Content.ReadAsStringAsync(limit.Token)); } catch (JsonException) { }
            if (response.IsSuccessStatusCode) return payload;
            if ((int)response.StatusCode != 429) throw new InvalidOperationException(payload.Get("error").Str() is { Length: > 0 } e ? e : $"Hugging Face returned HTTP {(int)response.StatusCode}");
            var delay = response.Headers.RetryAfter?.Delta?.TotalSeconds.ToString("0")
                ?? (response.Headers.TryGetValues("ratelimit", out var values) && RateLimitDelay().Match(string.Join(";", values)) is { Success: true } m ? m.Groups[1].Value : null);
            throw new InvalidOperationException("Hugging Face rate limit reached" + (delay is null ? "" : $"; retry in {delay}s"));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("Hugging Face did not answer in time"); }
    }

    public async Task<IReadOnlyList<HubModel>> SearchAsync(string query, CancellationToken ct = default)
    {
        var payload = await Get($"/api/models?search={Uri.EscapeDataString(query)}&filter=gguf&sort=downloads&direction=-1&limit=20", ct);
        return (payload as JsonArray ?? throw new InvalidOperationException("Hugging Face returned invalid search results"))
            .Where(m => m.Get("id").Str() is not null).Select(m => new HubModel(m.Get("id").Str()!, m.Get("downloads").Long())).ToList();
    }

    public async Task<HubDetails> DetailsAsync(string id, CancellationToken ct = default)
    {
        if (await Get($"/api/models/{string.Join('/', id.Split('/').Select(Uri.EscapeDataString))}?blobs=true", ct) is not JsonObject model) throw new InvalidOperationException("Hugging Face returned invalid model details");
        var sizes = new Dictionary<string, double?>();
        foreach (var file in model["siblings"] as JsonArray ?? [])
        {
            if (file.Get("rfilename").Str()?.Split('/')[^1] is not { } name || !name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || name.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase)) continue;
            var match = QuantizationName().Match(ShardSuffix().Replace(name[..^5], ""));
            if (!match.Success) continue;
            var quantization = match.Groups[1].Value.ToUpperInvariant();
            // One file without a size makes the total unknown.
            sizes[quantization] = sizes.GetValueOrDefault(quantization, 0) + file.Get("size").Num();
        }
        return new(model["id"].Str() ?? id, model["gated"].Str() is "auto" or "manual" ? model["gated"].Str() : null,
            sizes.OrderByDescending(s => s.Key == "Q4_K_M").ThenBy(s => s.Value ?? double.MaxValue).ThenBy(s => s.Key, StringComparer.Ordinal).Select(s => new Quantization(s.Key, s.Value)).ToList());
    }
}
