using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TauSharp.Ai;

namespace TauSharp.Extensions.BuiltIn.Llama;

/// <summary>A model as the router lists it.</summary>
/// <param name="Status"><c>unloaded</c>, <c>loading</c>, <c>loaded</c>, <c>downloading</c> or <c>sleeping</c>.</param>
/// <param name="Source"><c>preset</c>, <c>models_dir</c> or <c>cache</c>.</param>
/// <param name="ContextLength">Trained context length, reported without loading the model.</param>
/// <param name="RuntimeContext">Context size of the running model.</param>
sealed record LlamaModel(string Id, string Status, IReadOnlyList<string> Args, bool Failed = false, int? ExitCode = null, JsonNode? Progress = null,
    IReadOnlyList<string>? InputModalities = null, IReadOnlyList<string>? OutputModalities = null, string? Source = null,
    int? ContextLength = null, int? RuntimeContext = null, int? TrainedContext = null)
{
    /// <summary>Loaded, or asleep, which the next request wakes it from.</summary>
    public bool IsLoaded => Status is "loaded" or "sleeping";
    public bool AcceptsImages => InputModalities?.Contains("image") == true;

    /// <summary>The context size among the server arguments.</summary>
    public int? ContextArgument()
    {
        for (var i = 0; i < Args.Count - 1; i++)
            if (Args[i] is "--ctx-size" or "-c" or "-ctx" && int.TryParse(Args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0) return n;
        return null;
    }

    public static LlamaModel? Read(JsonNode? n)
    {
        static List<string>? Strings(JsonNode? a) => (a as JsonArray)?.Select(x => x.Str()).OfType<string>().ToList();
        var status = n.Get("status");
        if (n.Get("id").Str() is not { } id || status.Get("value").Str() is not { } value) return null;
        return new(id, value, Strings(status.Get("args")) ?? [], status.Get("failed").Bool() == true, status.Get("exit_code").Int(), status.Get("progress")?.DeepClone(),
            Strings(n.Get("architecture").Get("input_modalities")), Strings(n.Get("architecture").Get("output_modalities")), n.Get("source").Str(),
            n.Get("context_length").Int(), n.Get("meta").Get("n_ctx").Int(), n.Get("meta").Get("n_ctx_train").Int());
    }
}

/// <param name="EffortLevels">Reasoning effort levels that the chat template renders distinctly. Older servers report none.</param>
sealed record LlamaProps(bool Autoload = false, string? ChatTemplate = null, IReadOnlyList<string>? EffortLevels = null);

sealed record LlamaProgress(string Message, double? Ratio = null, string? Detail = null);

/// <summary>The management API of llama.cpp's router server.</summary>
sealed class LlamaClient
{
    static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    readonly string? _apiKey;
    readonly HttpClient _http;
    public string ServerUrl { get; }

    public LlamaClient(string serverUrl, string? apiKey = null, HttpClient? http = null)
    {
        ServerUrl = NormalizeUrl(serverUrl);
        _apiKey = apiKey;
        _http = http ?? ProviderHttp.Client();
    }

    /// <summary>The server root, without <c>/v1</c>, query and trailing slashes.</summary>
    public static string NormalizeUrl(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)) throw new ArgumentException($"Invalid server URL: {value}");
        if (uri.Scheme is not ("http" or "https")) throw new ArgumentException("Server URL must use http or https");
        return Root(uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.UserInfo | UriComponents.Path, UriFormat.UriEscaped));
    }

    public static string Root(string url)
    {
        url = url.TrimEnd('/');
        return url.EndsWith("/v1", StringComparison.Ordinal) ? url[..^3].TrimEnd('/') : url;
    }

    public static string InferenceUrl(string serverUrl) => NormalizeUrl(serverUrl) + "/v1";

    async Task<HttpResponseMessage> Send(HttpMethod method, string path, JsonObject? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, ServerUrl + path);
        if (!string.IsNullOrEmpty(_apiKey)) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _apiKey);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(Json.Options), Encoding.UTF8, "application/json");
        try { return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException e) { throw new LlamaConnectionException($"Could not reach llama.cpp server at {ServerUrl}: {e.InnerException?.Message ?? e.Message}", e); }
    }

    async Task<JsonNode?> Request(HttpMethod method, string path, JsonObject? body, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(RequestTimeout);
        try
        {
            using var response = await Send(method, path, body, limit.Token);
            var text = await response.Content.ReadAsStringAsync(limit.Token);
            JsonNode? payload = null;
            try { payload = JsonNode.Parse(text); } catch (JsonException) { }
            return response.IsSuccessStatusCode ? payload : throw new InvalidOperationException(ErrorMessage(payload, $"llama.cpp returned HTTP {(int)response.StatusCode}"));
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested) { throw new LlamaConnectionException($"Could not reach llama.cpp server at {ServerUrl}: request timed out", e); }
    }

    static string ErrorMessage(JsonNode? payload, string fallback) => payload.Get("error").Get("message").Str() is { Length: > 0 } m ? m : fallback;

    public async Task<IReadOnlyList<LlamaModel>> ListAsync(CancellationToken ct = default, bool reload = false)
    {
        if ((await Request(HttpMethod.Get, "/models" + (reload ? "?reload=1" : ""), null, ct)).Get("data") is not JsonArray data) throw new InvalidOperationException("llama.cpp returned an invalid model catalog");
        return data.Select(m => LlamaModel.Read(m) ?? throw new InvalidOperationException("Server is not running in llama.cpp router mode")).ToList();
    }

    /// <summary>Server properties, or those of a model. Asking does not load or wake the model.</summary>
    public async Task<LlamaProps> PropsAsync(string? model, CancellationToken ct = default)
    {
        var p = await Request(HttpMethod.Get, "/props" + (model is null ? "" : $"?model={Uri.EscapeDataString(model)}&autoload=false"), null, ct);
        return new(p.Get("models_autoload").Bool() == true, p.Get("chat_template").Str(),
            (p.Get("chat_template_caps").Get("reasoning_effort_levels") as JsonArray)?.Select(l => l.Str()).OfType<string>().ToList());
    }

    static JsonObject Name(string model) => new() { ["model"] = model };
    public Task LoadAsync(string model, CancellationToken ct = default) => Request(HttpMethod.Post, "/models/load", Name(model), ct);
    /// <summary>Unloads a model, or stops its download.</summary>
    public Task UnloadAsync(string model, CancellationToken ct = default) => Request(HttpMethod.Post, "/models/unload", Name(model), ct);
    public Task DownloadAsync(string model, CancellationToken ct = default) => Request(HttpMethod.Post, "/models", Name(model), ct);

    public async Task UnloadAndWaitAsync(string model, CancellationToken ct = default)
    {
        await UnloadAsync(model, ct);
        while ((await ListAsync(ct)).FirstOrDefault(m => m.Id == model) is { Status: not "unloaded" }) await Task.Delay(100, ct);
    }

    async IAsyncEnumerable<(string Event, JsonNode? Data)> WatchAsync(string model, [EnumeratorCancellation] CancellationToken ct)
    {
        using var response = await Send(HttpMethod.Get, "/models/sse", null, ct);
        response.EnsureSuccessStatusCode();
        await foreach (var (_, data) in ProviderHttp.ReadSse(response, new StreamOptions { IdleTimeout = null }, ct))
        {
            JsonNode? e = null;
            try { e = JsonNode.Parse(data); } catch (JsonException) { }
            if (e.Get("model").Str() == model && e.Get("event").Str() is { } name) yield return (name, e.Get("data"));
        }
    }

    /// <summary>Follows events in the background. They only add progress: polling the catalog stays authoritative, so failures are ignored.</summary>
    async Task Follow(string model, Action<string, JsonNode?> onEvent, CancellationToken ct)
    {
        try { await foreach (var (name, data) in WatchAsync(model, ct)) onEvent(name, data); }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException or LlamaConnectionException or ProviderException or TimeoutException) { }
    }

    public async Task<LlamaModel> LoadAndWaitAsync(string model, Action<LlamaProgress> onProgress, CancellationToken ct = default)
    {
        using var watcher = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var loaded = false;
        string? error = null;
        _ = Follow(model, (name, data) =>
        {
            if (name is not ("model_status" or "status_change")) return;
            if (data.Get("status").Str() == "loaded") Volatile.Write(ref loaded, true);
            if (data.Get("status").Str() == "unloaded") Volatile.Write(ref error, "Model failed to load");
            if (LoadProgress(data) is { } p) onProgress(p);
        }, watcher.Token);
        try
        {
            await LoadAsync(model, ct);
            onProgress(new("Loading model"));
            while (true)
            {
                var entry = (await ListAsync(ct)).FirstOrDefault(m => m.Id == model);
                if (entry?.Status == "loaded") return entry;
                if (entry is null && Volatile.Read(ref loaded)) return new(model, "loaded", []);
                if (entry?.Failed == true || Volatile.Read(ref error) is not null)
                    throw new InvalidOperationException(entry?.ExitCode is { } code ? $"Model exited with code {code}" : Volatile.Read(ref error) ?? "Model failed to load");
                await Task.Delay(250, ct);
            }
        }
        finally { await watcher.CancelAsync(); }
    }

    /// <summary>Downloads <c>owner/repository[:quant]</c> from Hugging Face on the server and returns the new catalog.</summary>
    public async Task<IReadOnlyList<LlamaModel>> DownloadAndWaitAsync(string model, Action<LlamaProgress> onProgress, CancellationToken ct = default)
    {
        using var watcher = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool finished = false, downloading = false;
        string? failure = null;
        _ = Follow(model, (name, data) =>
        {
            if (name == "download_finished") Volatile.Write(ref finished, true);
            if (name == "download_failed") Volatile.Write(ref failure, ErrorMessage(data, "Download failed"));
            if (name != "download_progress") return;
            Volatile.Write(ref downloading, true);
            if (DownloadProgress(data) is { } p) onProgress(p);
        }, watcher.Token);
        try
        {
            await DownloadAsync(model, ct);
            onProgress(new("Downloading model"));
            for (var polls = 1; ; polls++)
            {
                if (Volatile.Read(ref failure) is { } f) throw new InvalidOperationException(f);
                var entry = (await ListAsync(ct)).FirstOrDefault(m => m.Id == model);
                if (entry?.Status == "downloading")
                {
                    Volatile.Write(ref downloading, true);
                    if (DownloadProgress(entry.Progress) is { } p) onProgress(p);
                }
                else if (Volatile.Read(ref finished) || entry is not null && (Volatile.Read(ref downloading) || polls >= 2)) return await ListAsync(ct, reload: true);
                await Task.Delay(500, ct);
            }
        }
        finally { await watcher.CancelAsync(); }
    }

    static LlamaProgress? LoadProgress(JsonNode? data)
    {
        if (data.Get("progress") is not JsonObject p) return null;
        var stage = p["current"].Str() ?? p["stage"].Str();
        var stages = (p["stages"] as JsonArray ?? []).Select(s => s.Str()).OfType<string>().ToList();
        double? ratio = p["value"].Num() is { } v ? Math.Clamp(v, 0, 1) : null;
        if (stage is not null && stages.IndexOf(stage) is >= 0 and var i) ratio = (i + (ratio ?? 0)) / stages.Count;
        return new(stage is null ? "Loading model" : $"Loading {stage.Replace('_', ' ')}", ratio);
    }

    static LlamaProgress? DownloadProgress(JsonNode? data)
    {
        double done = 0, total = 0;
        foreach (var (_, file) in data.Get("progress") as JsonObject ?? data as JsonObject ?? [])
            if (file.Get("done").Num() is { } d && file.Get("total").Num() is { } t) { done += d; total += t; }
        return total > 0 ? new("Downloading model", done / total, $"{FormatBytes(done)} / {FormatBytes(total)}") : null;
    }

    public static string FormatBytes(double bytes)
    {
        if (bytes < 1024) return $"{bytes:0} B";
        string[] units = ["KiB", "MiB", "GiB", "TiB"];
        var unit = 0;
        for (bytes /= 1024; bytes >= 1024 && unit < units.Length - 1; unit++) bytes /= 1024;
        return $"{bytes.ToString(bytes >= 10 ? "F1" : "F2", CultureInfo.InvariantCulture)} {units[unit]}";
    }
}

sealed class LlamaConnectionException(string message, Exception inner) : Exception(message, inner);
