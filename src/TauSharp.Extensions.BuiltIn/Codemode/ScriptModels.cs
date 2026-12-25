using System.Diagnostics;
using System.Text.Json.Nodes;
using TauSharp.Agent;
using TauSharp.Ai;
using TauSharp.Extensibility;
using TauSharp.Extensions.BuiltIn.Discovery;

namespace TauSharp.Extensions.BuiltIn.Codemode;

/// <summary>
/// The <c>models</c> object of scripts: the model catalog, classifiers and image generation. Classifier and image calls show as rows with
/// the model only, never with prompts or image data. Provider failures come back as results with <c>stopReason</c> and <c>errorMessage</c>.
/// </summary>
sealed class ScriptModels(ScriptRun run, string callId, IModelView models)
{
    static readonly string[] Types = ["chat", "image", "classifier"];
    const string ClassifierShape = "{ state: { ... }, images?: [{ type: \"image\", data: <base64>, mimeType }], questions: { <id>: { type: \"choice\", instructions, criteria: { <label>: <meaning> } } | { type: \"score\", instructions, criteria: [<lowest level>, ..., <highest level>] } | { type: \"bool\", instructions, criteria: { true: <meaning>, false: <meaning> } } } }";

    readonly Lock _lock = new();
    /// <summary>Calls in flight per script; <c>Promise.all</c> over many items queues the rest.</summary>
    readonly SemaphoreSlim _limit = new(4);
    int _count;

    public Usage? Usage { get; private set; }
    public int GeneratedImages { get; private set; }

    public IEnumerable<SandboxFunction> Globals()
    {
        SandboxFunction Global(string name, Func<JsonArray, CancellationToken, Task<string?>> run) =>
            new("models." + name, "", (args, ct) => Task.Run(() => run(Js.Parse(args ?? "[]")!.AsArray(), ct), CancellationToken.None), Spread: true);
        SandboxFunction List(string name, Func<IReadOnlyList<Model>> source) => Global(name, (args, _) =>
        {
            var type = TypeOf(args.ElementAtOrDefault(0));
            var provider = args.ElementAtOrDefault(1);
            if (provider is not null && provider.Str() is null) throw new ArgumentException("provider must be a string");
            return Task.FromResult<string?>(Js.Stringify(new JsonArray(source().Where(m => m.Type == type && (provider is null || m.Provider == provider.Str())).Select(Info).ToArray())));
        });
        return
        [
            List("getModelsOfType", () => models.All),
            List("getAvailableOfType", () => models.Available),
            Global("getModelOfType", (args, _) =>
            {
                if (args.ElementAtOrDefault(1).Str() is not { } provider || args.ElementAtOrDefault(2).Str() is not { } id)
                    throw new ArgumentException($"models.getModelOfType(type, provider, id) expects three strings, got ({string.Join(", ", args.Select(Describe))}). The provider and the id are separate arguments, for example models.getModelOfType(\"classifier\", \"typesafe\", \"jev-latest\").");
                return Task.FromResult(Find(TypeOf(args[0]), provider, id) is { } m ? Js.Stringify(Info(m)) : null);
            }),
            Global("classify", (args, ct) => RunAsync("models.classify", "classifier", args, CheckClassifier, async (model, _) =>
            {
                var input = args[1]!;
                var images = Json.FromNode<List<ContentBlock>>(input["images"])?.OfType<ImageContent>().ToList();
                return (new JsonObject { ["answers"] = await models.ClassifyAsync(model, (JsonObject)input["state"]!, (JsonObject)input["questions"]!, images, ct) }, null);
            }, ct)),
            Global("generateImages", (args, ct) => RunAsync("models.generateImages", "image", args, a => { CheckImages(a); CheckImageOptions(args.ElementAtOrDefault(2)); }, async (model, _) =>
            {
                var options = args.ElementAtOrDefault(2);
                var result = await models.GenerateImagesAsync(model, new(Json.FromNode<List<ContentBlock>>(args[1]!["input"])!, options.Get("aspectRatio").Str()?.Trim(), options.Get("size").Str()?.Trim()), ct);
                lock (_lock) GeneratedImages += result.Output.Count(o => o is ImageContent);
                return (new JsonObject { ["output"] = Json.ToNode(result.Output) }, result.Usage);
            }, ct)),
        ];
    }

    // models.json headers can carry credentials.
    static JsonNode Info(Model m) { var o = (JsonObject)Json.ToNode(m)!; o.Remove("headers"); return o; }
    Model? Find(string type, string provider, string id) => models.All.FirstOrDefault(m => m.Type == type && m.Provider == provider && m.Id == id);
    static string TypeOf(JsonNode? value) => value.Str() is { } s && Types.Contains(s) ? s : throw new ArgumentException($"Unknown model type {Js.Stringify(value)}. Use \"chat\", \"image\", or \"classifier\".");
    static string WithArticle(string word) => $"{("aeiou".Contains(word[0]) ? "an" : "a")} {word}";

    static string Describe(JsonNode? value) => value switch
    {
        null => "null",
        JsonArray a => a.Count == 0 ? "an empty array" : "an array",
        JsonObject o => o.Count == 0 ? "{}" : $"{{ {string.Join(", ", o.Select(p => p.Key).Take(6))}{(o.Count > 6 ? ", ..." : "")} }}",
        _ => value.Str() is not null ? "a string" : value.Bool() is not null ? "a boolean" : "a number",
    };

    /// <summary>Finds the model by provider and id only: credentials must never go to a URL that a script supplied.</summary>
    async Task<string?> RunAsync(string name, string type, JsonArray args, Action<JsonNode?> check, Func<Model, JsonArray, Task<(JsonObject Result, Usage? Usage)>> execute, CancellationToken ct)
    {
        var hint = $"List the {type} models you can use with models.getAvailableOfType(\"{type}\").";
        var given = args.ElementAtOrDefault(0);
        if (given.Get("provider").Str() is not { } provider || given.Get("id").Str() is not { } id)
            throw new ArgumentException($"{name}() expects {WithArticle(type)} model as its first argument, got {Describe(given)}.{(given is null ? " models.getModelOfType() returns undefined for an unknown provider or id." : "")} {hint}");
        if (Find(type, provider, id) is not { } model)
            throw new ArgumentException(Types.FirstOrDefault(t => t != type && Find(t, provider, id) is not null) is { } actual
                ? $"\"{provider}/{id}\" is {WithArticle(actual)} model, not {WithArticle(type)} model. {hint}" : $"Unknown {type} model \"{provider}/{id}\". {hint}");
        check(args.ElementAtOrDefault(1));

        var row = run.StartRow($"{callId}/{name}/{Interlocked.Increment(ref _count)}", name, model.Key);
        var time = Stopwatch.StartNew();
        var result = new JsonObject { ["provider"] = model.Provider, ["model"] = model.Id };
        try
        {
            await _limit.WaitAsync(ct);
            JsonObject values;
            Usage? usage;
            time.Restart();
            try { (values, usage) = await execute(model, args); }
            finally { _limit.Release(); }
            foreach (var (key, value) in values.ToList()) { values.Remove(key); result[key] = value; }
            result["stopReason"] = "stop";
            if (usage is not null)
            {
                result["usage"] = Json.ToNode(usage);
                lock (_lock) Usage = (Usage ?? new()).Add(usage);
            }
            run.EndRow(row, time, null, cost: usage?.Cost.Total);
        }
        catch (Exception e)
        {
            var message = ct.IsCancellationRequested ? "Request was aborted" : ProviderErrors.Describe(e);
            result[type == "image" ? "output" : "answers"] = type == "image" ? new JsonArray() : new JsonObject();
            result["stopReason"] = ct.IsCancellationRequested ? "aborted" : "error";
            result["errorMessage"] = message;
            run.EndRow(row, time, message, ct.IsCancellationRequested);
        }
        return Js.Stringify(result);
    }

    static bool IsImage(JsonNode? n) => n.Get("type").Str() == "image" && n.Get("data").Str() is not null && n.Get("mimeType").Str() is not null;

    static void CheckClassifier(JsonNode? context)
    {
        Exception Fail(string problem) => new ArgumentException($"models.classify() {problem}. Expected context: {ClassifierShape}. See \"Classify\" in {CodemodeExtension.DocsPath}.");
        if (context is not JsonObject c) throw Fail($"expects a context object as its second argument, got {Describe(context)}");
        if (c["state"] is not JsonObject) throw Fail($"context.state must be an object, got {Describe(c["state"])}");
        if (c["images"] is { } images)
        {
            if (images is not JsonArray list) throw Fail($"context.images must be an array, got {Describe(images)}");
            for (var i = 0; i < list.Count; i++) if (!IsImage(list[i])) throw Fail($"context.images[{i}] must be an image block, got {Describe(list[i])}");
        }
        if (c["questions"] is not JsonObject { Count: > 0 } questions) throw Fail($"context.questions must map question IDs to questions, got {Describe(c["questions"])}");
        foreach (var (id, node) in questions)
        {
            var at = $"context.questions.{id}";
            if (node is not JsonObject q) throw Fail($"{at} must be a question object, got {Describe(node)}");
            if (q["instructions"].Str() is null) throw Fail($"{at}.instructions must be a string");
            var criteria = q["criteria"];
            switch (q["type"].Str())
            {
                case "choice": if (criteria is not JsonObject { Count: > 0 } o || o.Any(p => p.Value.Str() is null)) throw Fail($"{at} is a \"choice\" question, so criteria must map each label to its meaning"); break;
                case "score": if (criteria is not JsonArray { Count: > 0 } a || a.Any(v => v.Str() is null)) throw Fail($"{at} is a \"score\" question, so criteria must list the levels as strings, lowest first"); break;
                case "bool": if (criteria.Get("true").Str() is null || criteria.Get("false").Str() is null) throw Fail($"{at} is a \"bool\" question, so criteria must be {{ true: string, false: string }}"); break;
                default: throw Fail($"{at}.type must be \"choice\", \"score\", or \"bool\", got {Js.Stringify(q["type"])}");
            }
        }
    }

    static void CheckImages(JsonNode? context)
    {
        Exception Fail(string problem) => new ArgumentException($"models.generateImages() {problem}. Expected context: {{ input: [{{ type: \"text\", text: <prompt> }}, ...optional {{ type: \"image\", data: <base64>, mimeType }} references] }}. See \"Generate images\" in {CodemodeExtension.DocsPath}.");
        if (context is not JsonObject c) throw Fail($"expects a context object as its second argument, got {Describe(context)}");
        if (c["input"] is not JsonArray { Count: > 0 } input) throw Fail($"context.input must be a non-empty array of blocks, got {Describe(c["input"])}");
        for (var i = 0; i < input.Count; i++)
            if (!IsImage(input[i]) && !(input[i].Get("type").Str() == "text" && input[i].Get("text").Str() is not null)) throw Fail($"context.input[{i}] must be a text or image block, got {Describe(input[i])}");
    }

    /// <summary>Unknown keys are refused, so that typos never pass silently.</summary>
    static void CheckImageOptions(JsonNode? options)
    {
        Exception Fail(string problem) => new ArgumentException($"models.generateImages() {problem}. Expected options: {{ aspectRatio?, size? }}. See \"Generate images\" in {CodemodeExtension.DocsPath}.");
        if (options is null) return;
        if (options is not JsonObject o) throw Fail($"expects an options object as its third argument, got {Describe(options)}");
        foreach (var (key, value) in o)
        {
            if (key is not ("aspectRatio" or "size")) throw Fail($"does not accept options.{key}");
            if (string.IsNullOrWhiteSpace(value.Str())) throw Fail($"options.{key} must be a non-empty string, got {Describe(value)}");
        }
    }
}
