using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Ai;
using TauSharp.Extensibility;

namespace TauSharp.CodingAgent;

/// <summary>A color as sRGB, a palette index, or the terminal's default.</summary>
public readonly record struct ThemeColor(byte R, byte G, byte B, int? Index = null, bool IsDefault = false)
{
    static readonly int[] Steps = [0, 95, 135, 175, 215, 255];
    public string Hex => $"#{R:x2}{G:x2}{B:x2}";
    public double Luminance => (0.2126 * R + 0.7152 * G + 0.0722 * B) / 255;

    /// <summary>The SGR parameters, without the escape characters.</summary>
    public string Sgr(bool background, bool trueColor)
    {
        var b = background ? 48 : 38;
        if (IsDefault) return background ? "49" : "39";
        if (Index is { } i) return $"{b};5;{i}";
        return trueColor ? $"{b};2;{R};{G};{B}" : $"{b};5;{To256()}";
    }

    int To256()
    {
        var (r, g, b) = (R, G, B);
        static int Near(int v) => Enumerable.Range(0, 6).MinBy(i => Math.Abs(Steps[i] - v));
        int cr = Near(r), cg = Near(g), cb = Near(b);
        var gray = Math.Clamp((int)Math.Round(((r + g + b) / 3.0 - 8) / 10), 0, 23); var gv = 8 + gray * 10;
        int Dist(int x, int y, int z) => (x - r) * (x - r) + (y - g) * (y - g) + (z - b) * (z - b);
        // Use the gray ramp only for colors without a visible tint.
        return Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) < 10 && Dist(gv, gv, gv) < Dist(Steps[cr], Steps[cg], Steps[cb]) ? 232 + gray : 16 + 36 * cr + 6 * cg + cb;
    }

    public static ThemeColor FromIndex(int i)
    {
        int[] basic = [0x000000, 0x800000, 0x008000, 0x808000, 0x000080, 0x800080, 0x008080, 0xc0c0c0, 0x808080, 0xff0000, 0x00ff00, 0xffff00, 0x0000ff, 0xff00ff, 0x00ffff, 0xffffff];
        if (i < 16) return new((byte)(basic[i] >> 16), (byte)(basic[i] >> 8), (byte)basic[i], i);
        if (i >= 232) { var v = (byte)(8 + (i - 232) * 10); return new(v, v, v, i); }
        i -= 16; return new((byte)Steps[i / 36], (byte)Steps[i / 6 % 6], (byte)Steps[i % 6], i + 16);
    }

    static readonly Regex Function = new(@"^(okhsl|oklch)\(\s*([\d.]+)(%?)(?:deg)?\s+([\d.]+)(%?)\s+([\d.]+)(%?)(?:deg)?\s*\)$", RegexOptions.IgnoreCase);

    /// <summary>Parses <c>#rgb</c>, <c>#rrggbb</c>, <c>oklch(...)</c> or <c>okhsl(...)</c>. Null when the text is something else.</summary>
    public static ThemeColor? Parse(string s)
    {
        if (s.Length == 0) return new(0, 0, 0, null, true);
        if (s[0] == '#')
        {
            if (s.Length == 4) s = $"#{s[1]}{s[1]}{s[2]}{s[2]}{s[3]}{s[3]}";
            return s.Length == 7 && int.TryParse(s.AsSpan(1), NumberStyles.HexNumber, null, out var n) ? new((byte)(n >> 16), (byte)(n >> 8), (byte)n) : null;
        }
        if (Function.Match(s) is not { Success: true } m) return null;
        double V(int g) => double.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture) / (m.Groups[g + 1].Value == "%" ? 100 : 1);
        return m.Groups[1].Value.ToLowerInvariant() == "okhsl" ? OkColor.FromOkhsl(V(2), V(4), V(6)) : OkColor.FromOklch(V(2), m.Groups[5].Value == "%" ? V(4) * 0.4 : V(4), V(6));
    }
}

/// <summary>Conversions from Björn Ottosson's Oklab-based color spaces (public domain formulas).</summary>
static class OkColor
{
    static (double R, double G, double B) ToLinear(double L, double a, double b)
    {
        double l = L + 0.3963377774 * a + 0.2158037573 * b, m = L - 0.1055613458 * a - 0.0638541728 * b, s = L - 0.0894841775 * a - 1.2914855480 * b;
        (l, m, s) = (l * l * l, m * m * m, s * s * s);
        return (4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s, -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s, -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s);
    }
    static byte Encode(double x) => (byte)Math.Round(255 * Math.Clamp(x <= 0.0031308 ? 12.92 * x : 1.055 * Math.Pow(x, 1 / 2.4) - 0.055, 0, 1));
    static ThemeColor Rgb(double L, double a, double b) { var (r, g, bl) = ToLinear(L, a, b); return new(Encode(r), Encode(g), Encode(bl)); }

    public static ThemeColor FromOklch(double L, double c, double h)
    {
        var (a, b) = (Math.Cos(h * Math.PI / 180), Math.Sin(h * Math.PI / 180));
        bool Fits(double x) { var (r, g, bl) = ToLinear(L, a * x, b * x); return Math.Min(r, Math.Min(g, bl)) >= -1e-4 && Math.Max(r, Math.Max(g, bl)) <= 1.0001; }
        if (!Fits(c)) { double lo = 0, hi = c; for (var i = 0; i < 24; i++) { var mid = (lo + hi) / 2; if (Fits(mid)) lo = mid; else hi = mid; } c = lo; }
        return Rgb(L, a * c, b * c);
    }

    const double K1 = 0.206, K2 = 0.03, K3 = (1 + K1) / (1 + K2);
    static double ToeInv(double x) => (x * x + K1 * x) / (K3 * (x + K2));

    static double MaxSaturation(double a, double b)
    {
        double k0, k1, k2, k3, k4, wl, wm, ws;
        if (-1.88170328 * a - 0.80936493 * b > 1) (k0, k1, k2, k3, k4, wl, wm, ws) = (1.19086277, 1.76576728, 0.59662641, 0.75515197, 0.56771245, 4.0767416621, -3.3077115913, 0.2309699292);
        else if (1.81444104 * a - 1.19445276 * b > 1) (k0, k1, k2, k3, k4, wl, wm, ws) = (0.73956515, -0.45954404, 0.08285427, 0.12541070, 0.14503204, -1.2684380046, 2.6097574011, -0.3413193965);
        else (k0, k1, k2, k3, k4, wl, wm, ws) = (1.35733652, -0.00915799, -1.15130210, -0.50559606, 0.00692167, -0.0041960863, -0.7034186147, 1.7076147010);
        var S = k0 + k1 * a + k2 * b + k3 * a * a + k4 * a * b;
        double kl = 0.3963377774 * a + 0.2158037573 * b, km = -0.1055613458 * a - 0.0638541728 * b, ks = -0.0894841775 * a - 1.2914855480 * b;
        double l_ = 1 + S * kl, m_ = 1 + S * km, s_ = 1 + S * ks;
        double f = wl * l_ * l_ * l_ + wm * m_ * m_ * m_ + ws * s_ * s_ * s_;
        double f1 = wl * 3 * kl * l_ * l_ + wm * 3 * km * m_ * m_ + ws * 3 * ks * s_ * s_, f2 = wl * 6 * kl * kl * l_ + wm * 6 * km * km * m_ + ws * 6 * ks * ks * s_;
        return S - f * f1 / (f1 * f1 - 0.5 * f * f2);
    }

    public static ThemeColor FromOkhsl(double h, double s, double l)
    {
        if (l >= 1) return new(255, 255, 255);
        if (l <= 0) return new(0, 0, 0);
        double a = Math.Cos(h * Math.PI / 180), b = Math.Sin(h * Math.PI / 180), L = ToeInv(l);
        var sCusp = MaxSaturation(a, b);
        var (r, g, bl) = ToLinear(1, sCusp * a, sCusp * b);
        double lCusp = Math.Cbrt(1 / Math.Max(Math.Max(r, g), bl)), cCusp = lCusp * sCusp;
        // Largest chroma in gamut at this lightness, found by bisection instead of the closed-form approximation.
        double lo = 0, hi = 0.5;
        for (var i = 0; i < 40; i++) { var mid = (lo + hi) / 2; var (x, y, z) = ToLinear(L, mid * a, mid * b); if (Math.Min(x, Math.Min(y, z)) >= 0 && Math.Max(x, Math.Max(y, z)) <= 1) lo = mid; else hi = mid; }
        double cMax = lo, sMax = cCusp / lCusp, tMax = cCusp / (1 - lCusp);
        var k = cMax / Math.Min(L * sMax, (1 - L) * tMax);
        var sMid = 0.11516993 + 1 / (7.44778970 + 4.15901240 * b + a * (-2.19557347 + 1.75198401 * b + a * (-2.13704948 - 10.02301043 * b + a * (-4.24894561 + 5.38770819 * b + 4.69891013 * a))));
        var tMid = 0.11239642 + 1 / (1.61320320 - 0.68124379 * b + a * (0.40370612 + 0.90148123 * b + a * (-0.27087943 + 0.61223990 * b + a * (0.00299215 - 0.45399568 * b - 0.14661872 * a))));
        double ca = L * sMid, cb = (1 - L) * tMid;
        var cMid = 0.9 * k * Math.Sqrt(Math.Sqrt(1 / (1 / (ca * ca * ca * ca) + 1 / (cb * cb * cb * cb))));
        ca = L * 0.4; cb = (1 - L) * 0.8;
        var c0 = Math.Sqrt(1 / (1 / (ca * ca) + 1 / (cb * cb)));
        double c;
        if (s < 0.8) { var t = 1.25 * s; double x1 = 0.8 * c0, x2 = 1 - x1 / cMid; c = t * x1 / (1 - x2 * t); }
        else { var t = (s - 0.8) / 0.2; double x0 = cMid, x1 = 0.2 * cMid * cMid * 1.5625 / c0, x2 = 1 - x1 / (cMax - cMid); c = x0 + t * x1 / (1 - x2 * t); }
        return Rgb(L, c * a, c * b);
    }
}

/// <summary>A color theme from a JSON file, in the format of pi's themes.</summary>
public sealed class Theme : ITheme
{
    readonly Dictionary<string, ThemeColor> _colors = [];
    static readonly Dictionary<string, string> Fallbacks = new() { ["scrollbarTrack"] = "muted", ["scrollbarThumb"] = "text", ["searchMatchBg"] = "selectedBg", ["searchMatchText"] = "text", ["thinkingMax"] = "thinkingXhigh" };

    public string Name { get; private init; } = "";
    public bool IsDark { get; private init; }
    public string? FilePath { get; init; }
    public bool TrueColor { get; set; } = SupportsTrueColor;
    /// <summary>False removes all styling, for <c>NO_COLOR</c> and redirected output.</summary>
    public bool Enabled { get; set; } = true;
    public IReadOnlyDictionary<string, ThemeColor> Colors => _colors;
    public IReadOnlyDictionary<string, ThemeColor> Export { get; private init; } = new Dictionary<string, ThemeColor>();

    public static bool SupportsTrueColor { get; } = OperatingSystem.IsWindows()
        || Environment.GetEnvironmentVariable("COLORTERM") is "truecolor" or "24bit" || Environment.GetEnvironmentVariable("TERM")?.EndsWith("-direct") == true
        || Environment.GetEnvironmentVariable("TERM_PROGRAM") is "iTerm.app" or "WezTerm" or "ghostty" or "vscode" || Environment.GetEnvironmentVariable("TERM") is "xterm-kitty" or "xterm-ghostty";

    public static readonly Theme Dark = BuiltIn("dark"), Light = BuiltIn("light");
    static Theme BuiltIn(string name)
    {
        using var r = new StreamReader(typeof(Theme).Assembly.GetManifestResourceStream($"themes.{name}.json")!);
        return Parse(r.ReadToEnd());
    }

    /// <summary>Throws <see cref="FormatException"/> with the reason when the theme is invalid.</summary>
    public static Theme Parse(string json, string? file = null)
    {
        JsonObject o;
        try { o = Json.ParseObject(json) ?? throw new FormatException("expected a JSON object"); } catch (System.Text.Json.JsonException e) { throw new FormatException(e.Message, e); }
        var name = o["name"].Str() ?? throw new FormatException("\"name\" is missing");
        if (name == "system" || name.Contains('/')) throw new FormatException($"invalid theme name \"{name}\"");
        if (o["colors"] is not JsonObject colors) throw new FormatException("\"colors\" is missing");
        ThemeColor Resolve(JsonNode? v, int depth = 0)
        {
            if (v.Int() is { } i) return i is >= 0 and <= 255 ? ThemeColor.FromIndex(i) : throw new FormatException($"palette index {i} is out of range");
            var s = v.Str() ?? throw new FormatException("colors must be strings or numbers");
            if (ThemeColor.Parse(s) is { } c) return c;
            if (depth > 20) throw new FormatException($"circular reference \"{s}\"");
            return o["vars"].Get(s) is { } r ? Resolve(r, depth + 1) : throw new FormatException($"unknown color \"{s}\"");
        }
        Dictionary<string, ThemeColor> All(JsonObject? from) => from?.ToDictionary(x => x.Key, x => Resolve(x.Value)) ?? [];
        var all = All(colors);
        var probe = all.TryGetValue("userMessageBg", out var bg) && !bg.IsDefault ? bg.Luminance < 0.5 : !all.TryGetValue("text", out var tx) || tx.IsDefault || tx.Luminance > 0.5;
        var t = new Theme { Name = name, FilePath = file, IsDark = o["appearance"].Str() is { } a ? a == "dark" : probe, Export = All(o["export"] as JsonObject) };
        foreach (var (k, v) in all) t._colors[k] = v;
        foreach (var (k, f) in Fallbacks) if (!all.ContainsKey(k) && all.TryGetValue(f, out var v)) t._colors[k] = v;
        // Compare with the built-in theme, which is complete, except while that one is loading.
        if (Dark is not null && Dark._colors.Keys.Except(t._colors.Keys).ToList() is { Count: > 0 } missing) throw new FormatException("missing colors: " + string.Join(", ", missing));
        return t;
    }

    public static Theme Copy(Theme t) { var c = new Theme { Name = t.Name, IsDark = t.IsDark, FilePath = t.FilePath, Export = t.Export, TrueColor = t.TrueColor, Enabled = t.Enabled }; foreach (var (k, v) in t._colors) c._colors[k] = v; return c; }

    /// <summary>A copy under another name with some colors changed.</summary>
    public static Theme With(Theme t, string name, IReadOnlyDictionary<string, ThemeColor> changes) { var c = new Theme { Name = name, IsDark = t.IsDark, Export = t.Export, TrueColor = t.TrueColor, Enabled = t.Enabled }; foreach (var (k, v) in t._colors) c._colors[k] = changes.GetValueOrDefault(k, v); return c; }

    public ThemeColor this[string color] => _colors.TryGetValue(color, out var c) ? c : new(0, 0, 0, null, true);
    public string Fg(string color, string text) => Enabled ? string.Concat(Start(color, false), text, "\u001b[39m") : text;
    public string Bg(string color, string text) => Enabled ? string.Concat(Start(color, true), text, "\u001b[49m") : text;
    // A long transcript asks for the same few sequences tens of thousands of times.
    readonly System.Collections.Concurrent.ConcurrentDictionary<(string Color, bool Background, bool TrueColor), string> _starts = [];
    string Start(string color, bool background) => _starts.TryGetValue((color, background, TrueColor), out var s) ? s
        : _starts[(color, background, TrueColor)] = $"\u001b[{this[color].Sgr(background, TrueColor)}m";
    public string Bold(string text) => Enabled ? $"\u001b[1m{text}\u001b[22m" : text;
    public string Italic(string text) => Enabled ? $"\u001b[3m{text}\u001b[23m" : text;

    public static void Load(string path, List<Theme> into, List<Diagnostic> problems)
    {
        var files = File.Exists(path) ? [path] : Directory.Exists(path) ? Directory.GetFiles(path, "*.json").Order(StringComparer.Ordinal).ToArray() : [];
        foreach (var f in files)
            try
            {
                var t = Parse(File.ReadAllText(f), f);
                if (into.Any(x => x.Name == t.Name)) problems.Add(new($"theme \"{t.Name}\" is already defined", f)); else into.Add(t);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException) { problems.Add(new("Invalid theme: " + e.Message, f)); }
    }
}
