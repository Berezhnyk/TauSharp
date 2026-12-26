using System.Text.Json.Nodes;
using System.Xml.Linq;
using TauSharp.Ai;

namespace TauSharp.CodingAgent;

/// <summary>A package that can be installed.</summary>
/// <param name="Source">What <see cref="PackageSource.Parse"/> takes.</param>
/// <param name="Owner">Who published it. nuget.org vouches for the account, unlike for the author that a package names itself.</param>
/// <param name="Warning">A known problem, in words for the user.</param>
public sealed record CatalogPackage(string Source, string Name, string Description, string? Version = null, string? Owner = null, long? Downloads = null, string? Website = null, string? Warning = null);

public sealed record CatalogPage(IReadOnlyList<CatalogPackage> Packages, int Total);

/// <summary>Finds packages for TauSharp on nuget.org, which knows them by their package type, and on the list that TauSharp recommends.</summary>
public sealed class PackageCatalog(HttpClient? http = null)
{
    /// <summary>The value of <c>PackageType</c> in the project of an extension.</summary>
    public const string PackageType = "TauSharpExtension";
    const string Index = "https://api.nuget.org/v3/index.json";
    const string RecommendedList = $"https://raw.githubusercontent.com/{Updates.Repository}/main/docs/recommended.json";
    // Looked up each time, because the settings can change the proxy.
    HttpClient Http => http ?? ProviderHttp.Client();
    List<string>? _endpoints;

    public async Task<CatalogPage> SearchAsync(string text, int skip = 0, int take = 20, CancellationToken ct = default)
    {
        // The addresses may change, so nuget.org wants them looked up.
        _endpoints ??= ((await JsonAsync(Index, ct))["resources"] as JsonArray ?? []).Where(r => r.Get("@type").Str() == "SearchQueryService/3.5.0").Select(r => r.Get("@id").Str()).OfType<string>().ToList();
        if (_endpoints.Count == 0) { _endpoints = null; throw new InvalidDataException("nuget.org offers no search"); }
        var query = $"?q={Uri.EscapeDataString(text.Trim())}&skip={skip}&take={take}&prerelease=false&semVerLevel=2.0.0&packageType={PackageType}";
        for (var i = 0; ; i++)
            try { return Read(await JsonAsync(_endpoints[i] + query, ct)); }
            // The next one is a copy in another place.
            catch (Exception e) when (e is HttpRequestException or TimeoutException && i + 1 < _endpoints.Count) { }
    }

    static CatalogPage Read(JsonObject answer) => new([.. (answer["data"] as JsonArray ?? []).Where(p => p.Get("id").Str() is not null).Select(p =>
    {
        var id = p.Get("id").Str()!;
        return new CatalogPackage("nuget:" + id, p.Get("title").Str() is { Length: > 0 } t ? t : id, p.Get("description").Str() ?? "", p.Get("version").Str()?.Split('+')[0],
            Names(p.Get("owners")), p.Get("totalDownloads").Long(), Web(p.Get("projectUrl").Str()),
            p.Get("vulnerabilities") is JsonArray { Count: > 0 } ? "This version has a known security problem." : p.Get("deprecation") is JsonObject d ? $"Its author advises against it{(d["message"].Str() is { Length: > 0 } m ? ": " + m : ".")}" : null);
    })], (int)answer["totalHits"].Long());

    static string? Names(JsonNode? n) => n is JsonArray a ? string.Join(", ", a.Select(x => x.Str()).OfType<string>()) is { Length: > 0 } s ? s : null : n.Str();
    static string? Web(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" ? url : null;

    /// <summary>The list in TauSharp's repository. It can change without a new version of TauSharp.</summary>
    public async Task<IReadOnlyList<CatalogPackage>> RecommendedAsync(CancellationToken ct = default) =>
        [.. ((await JsonAsync(RecommendedList, ct))["packages"] as JsonArray ?? []).Where(p => p.Get("source").Str() is not null)
            .Select(p => new CatalogPackage(p.Get("source").Str()!, p.Get("name").Str() ?? p.Get("source").Str()!, p.Get("description").Str() ?? "", Owner: p.Get("by").Str(), Website: Web(p.Get("url").Str())))];

    /// <summary>The page of a package on nuget.org, or null for one from elsewhere.</summary>
    public static string? PageOf(PackageSource source) => source.Kind == PackageKind.NuGet ? $"https://www.nuget.org/packages/{source.Location}" : null;

    /// <summary>Where a version says that its source code is.</summary>
    public async Task<string?> RepositoryAsync(string id, string version, CancellationToken ct = default)
    {
        var i = id.ToLowerInvariant();
        var spec = XDocument.Parse(await TextAsync($"{PackageManager.NuGetBase}/{i}/{version.ToLowerInvariant()}/{i}.nuspec", ct));
        return Web(spec.Descendants().FirstOrDefault(x => x.Name.LocalName == "repository")?.Attribute("url")?.Value);
    }

    async Task<JsonObject> JsonAsync(string url, CancellationToken ct) => Json.ParseObject(await TextAsync(url, ct)) ?? throw new InvalidDataException($"Unexpected answer from {new Uri(url).Host}");

    async Task<string> TextAsync(string url, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var r = await Http.GetAsync(url, limit.Token);
            if (!r.IsSuccessStatusCode) throw new HttpRequestException($"{new Uri(url).Host} answered {(int)r.StatusCode}", null, r.StatusCode);
            return await r.Content.ReadAsStringAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"{new Uri(url).Host} did not answer in time"); }
    }
}
