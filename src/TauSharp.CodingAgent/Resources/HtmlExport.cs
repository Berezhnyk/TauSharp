using System.Text.Json.Nodes;
using TauSharp.Ai;

namespace TauSharp.CodingAgent;

/// <summary>Writes a session as one HTML file that needs nothing else, with the viewer page of pi.</summary>
public static class HtmlExport
{
    static string File(string name)
    {
        using var r = new StreamReader(typeof(HtmlExport).Assembly.GetManifestResourceStream("export." + name)!);
        return r.ReadToEnd();
    }

    /// <summary>The page of an open session, which also knows its prompt, tools and theme.</summary>
    public static string Render(AgentSession s)
    {
        var tools = s.AllTools.Where(t => t.Active).Select(t => (JsonNode?)new JsonObject { ["name"] = t.Definition.Name, ["description"] = t.Definition.Description, ["parameters"] = t.Definition.Parameters.DeepClone() });
        var theme = s.Resources.Themes.FirstOrDefault(t => t.Name == s.Settings.Str("theme")) ?? Theme.Dark;
        return Render(s.Store, theme, s.SystemPromptText, new([.. tools]));
    }

    public static string Render(SessionStore store, Theme theme, string? systemPrompt, JsonArray? tools)
    {
        var data = new JsonObject { ["header"] = store.HeaderRecord, ["entries"] = new JsonArray([.. store.Entries.Select(e => e.Raw.DeepClone())]), ["leafId"] = store.LeafId };
        if (systemPrompt is not null) data["systemPrompt"] = systemPrompt;
        if (tools is not null) data["tools"] = tools;

        string Css(ThemeColor c) => c.IsDefault ? theme.IsDark ? "#e5e5e7" : "#000000" : c.Hex;
        var b = theme["userMessageBg"] is { IsDefault: false } u ? u : ThemeColor.Parse("#343541")!.Value;
        string Scale(double f) => $"rgb({Clamp(b.R * f)}, {Clamp(b.G * f)}, {Clamp(b.B * f)})";
        string Shift(int r, int g, int bl) => $"rgb({Clamp(b.R + r)}, {Clamp(b.G + g)}, {Clamp(b.B + bl)})";
        var light = b.Luminance > 0.5;
        string Export(string k, string fallback) => theme.Export.TryGetValue(k, out var c) ? c.Hex : fallback;
        var page = Export("pageBg", Scale(light ? 0.96 : 0.7)); var card = Export("cardBg", light ? b.Hex : Scale(0.85)); var info = Export("infoBg", light ? Shift(10, 5, -20) : Shift(20, 15, 0));
        var vars = theme.Colors.Select(c => $"--{c.Key}: {Css(c.Value)};").Concat([$"--exportPageBg: {page};", $"--exportCardBg: {card};", $"--exportInfoBg: {info};"]);
        var css = File("template.css").Replace("{{THEME_VARS}}", string.Join("\n      ", vars)).Replace("{{BODY_BG}}", page).Replace("{{CONTAINER_BG}}", card).Replace("{{INFO_BG}}", info);
        return File("template.html").Replace("{{CSS}}", css).Replace("{{JS}}", File("template.js"))
            .Replace("{{SESSION_DATA}}", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(data.ToJsonString(Json.Options))))
            .Replace("{{MARKED_JS}}", File("marked.min.js")).Replace("{{MARKED_CJK_FRIENDLY_JS}}", File("marked-cjk-friendly.min.js")).Replace("{{HIGHLIGHT_JS}}", File("highlight.min.js"));
        static int Clamp(double v) => (int)Math.Clamp(Math.Round(v), 0, 255);
    }
}
