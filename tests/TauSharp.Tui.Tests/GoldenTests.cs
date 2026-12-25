using System.Text.Json;
using System.Text.Json.Nodes;

namespace TauSharp.Tui.Tests;

/// <summary>
/// Compares functions with the output of pi's own code. Golden/generate.mjs creates the cases. TAUSHARP_GOLDEN can name another file with cases.
/// </summary>
[Collection("Static state")] // Capabilities and key bindings are static, so these run one after the other
public sealed class GoldenTests
{
    private static readonly Lazy<ILookup<string, JsonArray>> Cases = new(() =>
    {
        using var stream = Environment.GetEnvironmentVariable("TAUSHARP_GOLDEN") is { Length: > 0 } path
            ? File.OpenRead(path)
            : typeof(GoldenTests).Assembly.GetManifestResourceStream("text.json")!;
        return JsonNode.Parse(stream)!.AsArray().Select(node => node!.AsArray()).ToLookup(item => item[0]!.GetValue<string>());
    });

    private static string S(JsonNode? node) => node!.GetValue<string>();
    private static int I(JsonNode? node) => node!.GetValue<int>();
    private static bool B(JsonNode? node) => node!.GetValue<bool>();

    private static readonly string[] KeyIds =
    [
        "a", "ctrl+a", "enter", "escape", "tab", "shift+tab", "alt+enter", "ctrl+c", "up", "ctrl+left", "alt+b", "f5", "space", "ctrl+space", "backspace", "alt+backspace", "delete",
        "shift+enter", "ctrl+shift+p", "super+k", "ctrl+-", "ctrl+/", "ctrl+alt+x", "ctrl+backspace", "A", "shift+a", "ctrl+[", "1", "ctrl+1", "/", "home", "pageUp", "clear", "insert",
    ];

    private static object? Run(string function, JsonArray a, string? expected = null)
    {
        switch (function)
        {
            case "width": return AnsiText.VisibleWidth(S(a[0]));
            case "wrap": return AnsiText.Wrap(S(a[0]), I(a[1]));
            case "truncate": return AnsiText.Truncate(S(a[0]), I(a[1]), S(a[2]), B(a[3]));
            case "slice":
                var slice = AnsiText.SliceWithWidth(S(a[0]), I(a[1]), I(a[2]), B(a[3]));
                return new object[] { slice.Text, slice.Width };
            case "segments":
                var segments = AnsiText.ExtractSegments(S(a[0]), I(a[1]), I(a[2]), I(a[3]), B(a[4]));
                return new object[] { segments.Before, segments.BeforeWidth, segments.After, segments.AfterWidth };
            case "strip": return AnsiText.Strip(S(a[0]));
            case "normalize": return AnsiText.NormalizeOutput(S(a[0]));
            case "cells": return AnsiText.GraphemeCellsAt(S(a[0]), I(a[1])) is { } cells ? new[] { cells.Start, cells.End } : null;
            case "link": return AnsiText.HyperlinkAt(S(a[0]), I(a[1]));
            case "background": return AnsiText.ActiveBackground(S(a[0]));
            case "wordBack": return WordNavigation.FindBackward(S(a[0]), I(a[1]));
            case "wordForward": return WordNavigation.FindForward(S(a[0]), I(a[1]));
            case "fuzzy":
                var match = FuzzyMatcher.Match(S(a[0]), S(a[1]));
                return new object[] { match.Matches, match.Score };
            case "fuzzyFilter": return FuzzyMatcher.Filter([.. a[1]!.AsArray().Select(S)], S(a[0]), item => item);
            case "key":
                Keys.KittyProtocolActive = B(a[1]);
                // Some keys send the same bytes, such as alt+b and alt+left. Here such a key has the name that comes from the bytes, and matches both.
                return Keys.Decode(S(a[0])) is { } key ? key.Matches(expected!) ? expected : key.Key : null;
            case "keyMatches":
                Keys.KittyProtocolActive = B(a[1]);
                return Keys.Decode(S(a[0])) is { } matched ? KeyIds.Where(id => matched.Matches(id)).ToArray() : [];
            case "keyPhase":
                return Keys.Decode(S(a[0])) is { } phase ? phase.Phase.ToString() : "Press";
            case "printable": return Keys.Decode(S(a[0]))?.Text;
            case "latex": return Latex.Render(S(a[0]), B(a[1]));
            case "color":
                string[] others = ["0", "7", "15", "16", "100", "231", "232", "255", "#ff8800", "#0af", "#123456", "#ffffff", "#000000", "#7f3f00"];
                Color color;
                try { color = Color.Parse(S(a[0])); }
                catch (Exception e) when (e is FormatException or ArgumentOutOfRangeException) { return null; }
                return new
                {
                    hex = color.ToHex(),
                    fg = color.ToForeground(TerminalColorMode.Indexed256),
                    tc = color.ToBackground(TerminalColorMode.TrueColor),
                    mix = others.Select(other => new[] { Color.Mix(color, Color.Parse(other), .3).ToHex(), Color.Mix(color, Color.Parse(other), .6, ColorMixSpace.Srgb).ToHex() }),
                };
            case "markdown": return RenderMarkdown(S(a[0]), I(a[1]), a[2]!.AsObject());
            default: throw new NotSupportedException(function);
        }
    }

    private static Func<string, string> Sgr(string open, int close) => text => $"\x1b[{open}m{text}\x1b[{close}m";

    private static readonly MarkdownTheme Theme = new()
    {
        Heading = Sgr("38;5;1", 39), Link = Sgr("38;5;2", 39), LinkUrl = Sgr("38;5;3", 39), Code = Sgr("38;5;4", 39), CodeBlock = Sgr("38;5;5", 39), CodeBlockBorder = Sgr("38;5;6", 39),
        Quote = Sgr("38;5;7", 39), QuoteBorder = Sgr("38;5;8", 39), Hr = Sgr("38;5;9", 39), ListBullet = Sgr("38;5;10", 39),
    };

    private static IReadOnlyList<string> RenderMarkdown(string text, int width, JsonObject options)
    {
        int Option(string name) => options[name]?.GetValue<int>() ?? 0;
        TerminalCapabilities.SetOverrides(ImageProtocol.None, true, Option("links") == 1);
        try
        {
            var style = Option("style") == 0 ? null : new MarkdownTextStyle
            {
                Color = Sgr("38;5;11", 39), Background = Option("style") == 2 ? Sgr("48;5;1", 49) : null, Italic = Option("style") == 2,
            };
            var keep = Option("keep") == 1;
            var expected = new Markdown(text, Option("px"), Option("py"), Theme, style, new() { PreserveListMarkers = keep, PreserveBackslashEscapes = keep }).Render(width);

            // Text that arrives in pieces must look the same in the end.
            var streamed = new Markdown("", Option("px"), Option("py"), Theme, style, new() { PreserveListMarkers = keep, PreserveBackslashEscapes = keep });
            for (var length = 1; length < text.Length; length += Math.Max(1, text.Length / 4))
            {
                streamed.SetText(text[..length]);
                streamed.Render(width);
            }
            streamed.SetText(text);
            Assert.Equal(expected, streamed.Render(width));
            return expected;
        }
        finally
        {
            TerminalCapabilities.SetOverrides();
        }
    }

    private static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [Theory]
    [InlineData("width"), InlineData("wrap"), InlineData("truncate"), InlineData("slice"), InlineData("segments"), InlineData("strip"), InlineData("normalize"), InlineData("cells"), InlineData("link")]
    [InlineData("background"), InlineData("wordBack"), InlineData("wordForward"), InlineData("fuzzy"), InlineData("fuzzyFilter"), InlineData("key"), InlineData("keyMatches"), InlineData("keyPhase")]
    [InlineData("printable"), InlineData("latex"), InlineData("color"), InlineData("markdown")]
    public void Matches_pi(string function)
    {
        var failures = new List<string>();
        var count = 0;
        try
        {
            foreach (var item in Cases.Value[function])
            {
                count++;
                var expected = JsonSerializer.Serialize(item[2], Json);
                string actual;
                try { actual = JsonSerializer.Serialize(Run(function, item[1]!.AsArray(), item[2] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null), Json); }
                catch (Exception e) when (e is not NotSupportedException) { actual = e.ToString(); }
                if (expected != actual) failures.Add($"{JsonSerializer.Serialize(item[1], Json)}\n  pi:   {expected}\n  here: {actual}");
            }
        }
        finally
        {
            Keys.KittyProtocolActive = false;
        }
        Assert.NotEqual(0, count);
        Assert.True(failures.Count == 0, $"{failures.Count} of {count} differ\n{string.Join('\n', failures.OrderBy(failure => failure.Length).Take(int.Parse(Environment.GetEnvironmentVariable("TAUSHARP_GOLDEN_SHOW") ?? "10")))}");
    }
}
