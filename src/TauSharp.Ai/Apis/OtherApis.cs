using System.Text.Json.Nodes;

namespace TauSharp.Ai.Apis;

/// <summary>OpenRouter's image endpoint.</summary>
public sealed class OpenRouterImagesApi : IImageApi
{
    public string Id => "openrouter-images";
    public async Task<ImageResult> GenerateAsync(Model model, ImageRequest request, StreamOptions o, CancellationToken ct)
    {
        var prompt = request.Input.PlainText("\n\n").Trim();
        if (prompt.Length == 0) throw new ProviderException("Image generation request requires a text prompt");
        var body = new JsonObject { ["model"] = model.Id, ["prompt"] = prompt, ["response_format"] = "b64_json" };
        if (request.AspectRatio is { } a) body["aspect_ratio"] = a;
        if (request.Size is { } s) body["resolution"] = s;
        var refs = request.Input.OfType<ImageContent>().Select(i => (JsonNode)new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{i.MimeType};base64,{i.Data}" } }).ToArray();
        if (refs.Length > 0) body["input_references"] = new JsonArray(refs);
        var res = await ProviderHttp.PostJsonAsync(model, model.BaseUrl.TrimEnd('/') + "/images", body, new() { ["Authorization"] = "Bearer " + ProviderHttp.RequireKey(model, o) }, o, ct);
        var images = (res.Get("data") as JsonArray ?? []).Where(d => d.Get("b64_json").Str() is { Length: > 0 })
            .Select(d => (ContentBlock)OpenRouterChatImagesApi.FromUrl(d.Get("b64_json").Str()!, d.Get("media_type").Str())).ToList();
        if (images.Count == 0) throw new ProviderException("Provider returned no images");
        return new(images, OpenRouterChatImagesApi.ReadUsage(res.Get("usage")));
    }
}

/// <summary>Image output through chat completions (<c>modalities: ["image","text"]</c>).</summary>
public sealed class OpenRouterChatImagesApi : IImageApi
{
    public string Id => "openrouter-chat-images";
    public async Task<ImageResult> GenerateAsync(Model model, ImageRequest request, StreamOptions o, CancellationToken ct)
    {
        var content = new JsonArray(request.Input.Select(c => (JsonNode)(c is ImageContent i
            ? new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{i.MimeType};base64,{i.Data}" } }
            : new JsonObject { ["type"] = "text", ["text"] = ((TextContent)c).Text })).ToArray());
        var body = new JsonObject { ["model"] = model.Id, ["stream"] = false, ["modalities"] = new JsonArray("image", "text"), ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = content }) };
        var cfg = new JsonObject();
        if (request.AspectRatio is { } a) cfg["aspect_ratio"] = a;
        if (request.Size is { } s) cfg["image_size"] = s;
        if (cfg.Count > 0) body["image_config"] = cfg;
        var res = await ProviderHttp.PostJsonAsync(model, model.BaseUrl.TrimEnd('/') + "/chat/completions", body, new() { ["Authorization"] = "Bearer " + ProviderHttp.RequireKey(model, o) }, o, ct);
        var msg = (res.Get("choices") as JsonArray)?.FirstOrDefault().Get("message");
        var output = new List<ContentBlock>();
        if (msg.Get("content").Str() is { Length: > 0 } text) output.Add(new TextContent(text));
        foreach (var i in msg.Get("images") as JsonArray ?? []) if (i.Get("image_url").Get("url").Str() is { } url) output.Add(FromUrl(url, null));
        if (!output.Any(x => x is ImageContent)) throw new ProviderException("Provider returned no images");
        return new(output, ReadUsage(res.Get("usage")));
    }

    internal static ImageContent FromUrl(string value, string? mime)
    {
        if (value.StartsWith("data:") && value.IndexOf(',') is > 0 and var c) return new(value[(c + 1)..], value[5..c].Split(';')[0]);
        return new(value, mime ?? throw new ProviderException("Provider returned an image without a media type"));
    }

    internal static Usage? ReadUsage(JsonNode? n) => n is null ? null : new Usage
    {
        Input = n.Get("prompt_tokens").Long(), Output = n.Get("completion_tokens").Long(), TotalTokens = n.Get("total_tokens").Long(),
        Cost = { Total = n.Get("cost").Num() ?? 0, TotalFromProvider = n.Get("cost").Num() is not null },
    };
}

/// <summary>TypeSafe's System One protocol for decision models. Public <c>bool</c> questions are called <c>noul</c> on the wire.</summary>
public class SystemOneApi : IClassifierApi
{
    public virtual string Id => "typesafe-system-one";
    protected virtual string Url(Model model) => model.BaseUrl.TrimEnd('/') + "/systemone";
    protected virtual JsonObject Payload(Model model, JsonObject request) { request.Insert(0, "model", model.Id); return request; }
    protected virtual JsonNode? Output(JsonNode body) => body;
    protected virtual string DefaultImageInput(Model model) => IsOpenRouter(model) ? "state-image-urls" : "assets";
    static bool IsOpenRouter(Model m) => m.Provider == "openrouter" || m.BaseUrl.Contains("openrouter.ai");

    /// <param name="how"><c>assets</c> names files in the state, <c>images</c> is a list of data URLs, <c>state-image-urls</c> puts them before the state.</param>
    static void AddImages(Model model, JsonObject request, IReadOnlyList<ImageContent> images, string how)
    {
        if (model.InputLimits.Get("images").Get("maxPerRequest").Int() is { } max && images.Count > max) throw new ProviderException($"{model.Id} accepts at most {max} images, got {images.Count}");
        static string DataUrl(ImageContent i) => $"data:{i.MimeType};base64,{i.Data}";
        void Check(params string[] types) { if (images.FirstOrDefault(i => !types.Contains(i.MimeType)) is { } bad) throw new ProviderException($"{model.Id} does not accept {bad.MimeType} images"); }
        var state = request["state"]!.DeepClone();
        switch (how)
        {
            case "images": Check("image/png", "image/jpeg", "image/webp"); request["images"] = new JsonArray([.. images.Select(i => JsonValue.Create(DataUrl(i)))]); break;
            case "state-image-urls": request["state"] = new JsonArray([.. images.Select(i => new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = DataUrl(i) } }), state]); break;
            default:
                Check("image/png", "image/jpeg");
                var assets = new JsonObject();
                foreach (var i in images) assets[$"<image-{assets.Count + 1}>"] = new JsonObject { ["type"] = "image", ["format"] = i.MimeType[6..], ["data_base64"] = i.Data };
                request["state"] = new JsonArray([.. assets.Select(a => JsonValue.Create(a.Key)), state]);
                request["assets"] = assets;
                break;
        }
    }

    public async Task<JsonObject> ClassifyAsync(Model model, JsonObject state, JsonObject questions, StreamOptions o, CancellationToken ct)
    {
        var wire = (JsonObject)questions.DeepClone();
        foreach (var (_, q) in wire) if (q.Get("type").Str() == "bool") q!["type"] = "noul";
        var request = new JsonObject { ["state"] = state.DeepClone(), ["questions"] = wire };
        var headers = new Dictionary<string, string?> { ["Authorization"] = "Bearer " + ProviderHttp.RequireKey(model, o) };
        if (o.ClassifierImages.Count > 0)
        {
            AddImages(model, request, o.ClassifierImages, model.Compat("imageInput", DefaultImageInput(model))!);
            if (model.Compat("sendImageOptInHeader", Id == "typesafe-system-one" && !IsOpenRouter(model))) headers["TypeSafe-Danger-Zone-Images"] = "true";
        }
        var body = Payload(model, request);
        var res = Output(await ProviderHttp.PostJsonAsync(model, Url(model), body, headers, o, ct));
        var result = new JsonObject();
        foreach (var (id, q) in questions)
        {
            var a = res.Get("answers").Get(id) as JsonObject ?? throw new ProviderException($"Provider did not return an answer for {id}");
            result[id] = q.Get("type").Str() == "bool" ? new JsonObject { ["type"] = "bool", ["probability"] = a["noul"]?.DeepClone() } : a.DeepClone();
        }
        return result;
    }
}

public sealed class CloudflareSystemOneApi : SystemOneApi
{
    public override string Id => "cloudflare-workers-ai-system-one";
    protected override string Url(Model model) => model.BaseUrl.TrimEnd('/') + "/run";
    protected override string DefaultImageInput(Model model) => model.Id.StartsWith("@cf/cloudflare/clef") ? "images" : "assets";
    protected override JsonObject Payload(Model model, JsonObject request) => new() { ["model"] = model.Id, ["input"] = request };
    protected override JsonNode? Output(JsonNode body)
    {
        if (body.Get("success").Bool() == false) throw new ProviderException("Workers AI error: " + body.Get("errors")?.ToJsonString());
        var r = body.Get("result");
        return r.Get("answers") is not null ? r : r.Get("result");
    }
}

/// <summary>OpenAI's Decisions API. Yes/no questions are called predicates on the wire.</summary>
public sealed class OpenAIDecisionsApi : IClassifierApi
{
    public string Id => "openai-decisions";
    public async Task<JsonObject> ClassifyAsync(Model model, JsonObject state, JsonObject questions, StreamOptions o, CancellationToken ct)
    {
        var wire = new JsonArray();
        foreach (var (id, q) in questions)
        {
            var type = q.Get("type").Str();
            var w = new JsonObject { ["type"] = type == "bool" ? "predicate" : type, ["name"] = id, ["instructions"] = q.Get("instructions").Str() };
            var criteria = q.Get("criteria");
            if (type == "choice") w["choices"] = new JsonArray((criteria as JsonObject ?? []).Select(c => (JsonNode)new JsonObject { ["value"] = c.Key, ["description"] = c.Value.Str() }).ToArray());
            else if (type == "score") w["levels"] = new JsonArray((criteria as JsonArray ?? []).Select(c => (JsonNode)new JsonObject { ["label"] = c.Str() }).ToArray());
            else w["instructions"] = $"{q.Get("instructions").Str()}\n\nTrue means: {criteria.Get("true").Str()}\nFalse means: {criteria.Get("false").Str()}";
            wire.Add(w);
        }
        var body = new JsonObject { ["model"] = model.Id, ["input"] = state.ToJsonString(Json.Options), ["questions"] = wire };
        if (o.ClassifierImages is { Count: > 0 } images)
        {
            if (images.Count > 128) throw new ProviderException($"The Decisions API accepts at most 128 images, got {images.Count}");
            body["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = new JsonArray([new JsonObject { ["type"] = "input_text", ["text"] = body["input"]!.GetValue<string>() }, .. images.Select(i => new JsonObject { ["type"] = "input_image", ["image_url"] = $"data:{i.MimeType};base64,{i.Data}" })]) });
        }
        var res = await ProviderHttp.PostJsonAsync(model, model.BaseUrl.TrimEnd('/') + "/decisions", body, new() { ["Authorization"] = "Bearer " + ProviderHttp.RequireKey(model, o) }, o, ct);
        var answers = (res.Get("answers") as JsonArray ?? throw new ProviderException("Decisions API returned an unexpected response")).ToDictionary(a => a.Get("name").Str() ?? "", a => a);
        var result = new JsonObject();
        foreach (var (id, q) in questions)
        {
            var a = answers.GetValueOrDefault(id) ?? throw new ProviderException($"Decisions API did not return an answer for {id}");
            if (a.Get("type").Str() == "refusal") throw new ProviderException($"Decisions API refused to answer {id}");
            result[id] = q.Get("type").Str() switch
            {
                "bool" => new JsonObject { ["type"] = "bool", ["probability"] = a.Get("probability")?.DeepClone() },
                "choice" => new JsonObject
                {
                    ["type"] = "choice", ["choice"] = a.Get("choice").Str(), ["confidence"] = a.Get("confidence")?.DeepClone(),
                    ["probabilities"] = new JsonObject((a.Get("probabilities") as JsonArray ?? []).Select(p => KeyValuePair.Create(p.Get("value").Str()!, p.Get("probability")?.DeepClone()))),
                },
                _ => new JsonObject { ["type"] = "score", ["score"] = a.Get("score")?.DeepClone(), ["confidence"] = a.Get("confidence")?.DeepClone() },
            };
        }
        return result;
    }
}
