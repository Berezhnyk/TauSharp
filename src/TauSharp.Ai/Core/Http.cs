using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TauSharp.Ai;

public class ProviderException(string message, int? status = null, TimeSpan? retryAfter = null, Exception? inner = null) : Exception(message, inner)
{
    public int? Status => status;
    public TimeSpan? RetryAfter => retryAfter;
}

public static class ProviderErrors
{
    public static string Describe(Exception ex) => ex switch
    {
        ProviderException p => p.Message,
        TimeoutException t => t.Message,
        HttpRequestException h => "Network error: " + (h.InnerException is null ? h.Message : $"{h.Message} ({h.InnerException.Message})"),
        IOException io => "Network error: stream was interrupted: " + io.Message,
        _ => ex.Message,
    };
}

/// <summary>HTTP plumbing shared by the adapters: header merging, hooks, retries, idle timeouts and event streams.</summary>
public static class ProviderHttp
{
    static readonly Lazy<HttpClient> Shared = new(() => CreateClient(null));
    /// <summary>Replaces the client used for all requests, for example to set a proxy.</summary>
    public static HttpClient? Default { get; set; }
    public static string UserAgent { get; set; } = $"tausharp/{typeof(ProviderHttp).Assembly.GetName().Version?.ToString(3)}";

    public static HttpClient CreateClient(string? proxy) => new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromSeconds(30),
        // Servers on this computer are never behind the proxy.
        Proxy = proxy is null ? null : new WebProxy(proxy) { BypassProxyOnLocal = true },
        UseProxy = true,
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public static HttpClient Client(StreamOptions? o = null) => o?.Http ?? Default ?? Shared.Value;

    public static Dictionary<string, string?> MergeHeaders(params IEnumerable<KeyValuePair<string, string?>>?[] sources)
    {
        var r = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in sources) if (s is not null) foreach (var (k, v) in s) r[k] = v;
        return r;
    }

    /// <summary>Posts JSON and returns the successful response, headers read only. The caller disposes it.</summary>
    public static async Task<HttpResponseMessage> PostAsync(Model model, string url, JsonObject body, Dictionary<string, string?> headers,
        StreamOptions o, CancellationToken ct, string accept = "text/event-stream", Func<HttpRequestMessage, byte[], Task>? sign = null)
    {
        if (o.OnPayload is not null && await o.OnPayload(body, model) is { } replaced) body = replaced;
        headers = MergeHeaders(headers, model.Headers, o.Headers);
        if (o.OnHeaders is not null) await o.OnHeaders(headers, model);
        var bytes = JsonSerializer.SerializeToUtf8Bytes<JsonNode>(body, Json.Options);

        for (var attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(bytes) };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            req.Headers.TryAddWithoutValidation("Accept", accept);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            foreach (var (k, v) in headers)
            {
                req.Headers.Remove(k);
                if (v is not null) req.Headers.TryAddWithoutValidation(k, v);
            }
            if (sign is not null) await sign(req, bytes);
            HttpResponseMessage res;
            try { res = await Idle(t => Client(o).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, t), o.IdleTimeout, "response headers", ct); }
            catch (Exception e) when (attempt < o.MaxRetries && !ct.IsCancellationRequested && e is HttpRequestException or TimeoutException)
            {
                await Task.Delay(Backoff(attempt), ct);
                continue;
            }
            if (o.OnResponse is not null)
                await o.OnResponse((int)res.StatusCode, res.Headers.Concat(res.Content.Headers).ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(", ", h.Value)), model);
            if (res.IsSuccessStatusCode) return res;

            using (res)
            {
                var status = (int)res.StatusCode;
                var text = await res.Content.ReadAsStringAsync(ct);
                var after = RetryAfter(res);
                if (attempt < o.MaxRetries && status is 408 or 409 or 429 or >= 500 && attempt < o.MaxRetries)
                {
                    if (after > o.MaxRetryDelay && o.MaxRetryDelay > TimeSpan.Zero)
                        throw new ProviderException($"{model.Provider} API error ({status}): server asked to wait {after.Value.TotalSeconds:0}s before retrying. {Summarize(text)}", status, after);
                    await Task.Delay(after ?? Backoff(attempt), ct);
                    continue;
                }
                throw new ProviderException($"{model.Provider} API error ({status}): {Summarize(text)}", status, after);
            }
        }
    }

    static TimeSpan Backoff(int attempt) => TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt) * (0.75 + Random.Shared.NextDouble() / 2));

    static TimeSpan? RetryAfter(HttpResponseMessage r)
    {
        if (r.Headers.TryGetValues("retry-after-ms", out var ms) && double.TryParse(ms.First(), out var v)) return TimeSpan.FromMilliseconds(v);
        return r.Headers.RetryAfter?.Delta ?? (r.Headers.RetryAfter?.Date is { } d ? d - DateTimeOffset.UtcNow : null);
    }

    /// <summary>Extracts the readable message of an error body but keeps the code, which retry and overflow detection rely on.</summary>
    public static string Summarize(string body)
    {
        body = body.Trim();
        try
        {
            var n = JsonNode.Parse(body);
            if (n is JsonArray { Count: > 0 } arr) n = arr[0];
            var e = n.Get("error") ?? n;
            if (e.Str() is { } s) return s;
            var msg = e.Get("message").Str() ?? n.Get("message").Str() ?? n.Get("detail").Str();
            if (msg is not null)
            {
                var code = e.Get("code").Str() ?? e.Get("type").Str() ?? e.Get("status").Str();
                return code is null || msg.Contains(code) ? msg : $"{msg} [{code}]";
            }
        }
        catch (System.Text.Json.JsonException) { }
        if (body.StartsWith('<')) body = Regex.Replace(Regex.Replace(body, "<(script|style)[^>]*>.*?</\\1>", "", RegexOptions.Singleline), "<[^>]+>|\\s+", " ").Trim();
        return body.Length == 0 ? "(empty response)" : body.Length > 2000 ? body[..2000] + "…" : body;
    }

    static async Task<T> Idle<T>(Func<CancellationToken, Task<T>> action, TimeSpan? timeout, string what, CancellationToken ct)
    {
        if (timeout is not { } t || t <= TimeSpan.Zero) return await action(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(t);
        try { return await action(cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"Request timed out: no {what} for {t.TotalSeconds:0}s"); }
    }

    /// <summary>Reads server-sent events. Yields the event name and joined data of each event.</summary>
    public static async IAsyncEnumerable<(string? Event, string Data)> ReadSse(HttpResponseMessage res, StreamOptions o, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string? name = null;
        var data = new StringBuilder();
        // One timer for the whole stream: a source per line costs more than reading the line.
        using var idle = o.IdleTimeout is { } limit && limit > TimeSpan.Zero ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        while (true)
        {
            var read = reader.ReadLineAsync(idle?.Token ?? ct);
            string? line;
            if (read.IsCompletedSuccessfully) line = read.Result;
            else
            {
                idle?.CancelAfter(o.IdleTimeout!.Value);
                try { line = await read; }
                catch (OperationCanceledException) when (idle is not null && !ct.IsCancellationRequested) { throw new TimeoutException($"Request timed out: no data for {o.IdleTimeout!.Value.TotalSeconds:0}s"); }
                idle?.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            if (string.IsNullOrEmpty(line))
            {
                if (data.Length > 0) { yield return (name, data.ToString()); data.Clear(); }
                name = null;
                if (line is null) yield break;
                continue;
            }
            if (line[0] == ':') continue;
            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? "" : line[(colon + 1)..];
            if (value.StartsWith(' ')) value = value[1..];
            if (field == "event") name = value;
            else if (field == "data") { if (data.Length > 0) data.Append('\n'); data.Append(value); }
        }
    }

    /// <summary>Reads JSON server-sent events up to <c>[DONE]</c>, reporting each one to the observer hook.</summary>
    public static async IAsyncEnumerable<(string? Event, JsonNode Data)> ReadJsonSse(Model model, HttpResponseMessage res, StreamOptions o, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var (name, data) in ReadSse(res, o, ct))
        {
            if (data.Trim() == "[DONE]") yield break;
            JsonNode? n;
            try { n = JsonNode.Parse(data); } catch (System.Text.Json.JsonException) { throw new ProviderException("Provider sent invalid JSON in its event stream: " + data[..Math.Min(200, data.Length)]); }
            if (n is null) continue;
            if (o.OnProviderEvent is not null) await o.OnProviderEvent(n, model);
            yield return (name, n);
        }
    }

    public static async Task<JsonNode> PostJsonAsync(Model model, string url, JsonObject body, Dictionary<string, string?> headers, StreamOptions o, CancellationToken ct)
    {
        using var res = await PostAsync(model, url, body, headers, o, ct, "application/json");
        return JsonNode.Parse(await res.Content.ReadAsStringAsync(ct)) ?? throw new ProviderException("Provider returned an empty response");
    }

    /// <summary>The API key. Empty when the caller supplies its own authorization header instead.</summary>
    public static string RequireKey(Model model, StreamOptions o) =>
        o.ApiKey is { Length: > 0 } k ? k : o.Headers?.Keys.Any(h => h.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) == true ? "" : throw new ProviderException($"No API key for provider: {model.Provider}. Use /login or set the provider's environment variable.");
}
