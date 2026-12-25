using System.Globalization;

namespace TauSharp.Tui.Diagrams;

/// <summary><c>pie</c>, drawn as bars.</summary>
internal static class PieDiagram
{
    private const int BarWidth = 20;
    private const int MaxLabel = 24;
    private const string Eighths = "▏▎▍▌▋▊▉";

    public static Drawing? Draw(string source)
    {
        var statements = Statements.Of(source);
        var header = Statements.Words(statements[0]);
        var showsData = header.Contains("showData", StringComparer.OrdinalIgnoreCase);
        var titleAt = Array.FindIndex(header, word => word.Equals("title", StringComparison.OrdinalIgnoreCase));
        var title = titleAt < 0 ? null : Statements.NullIfEmpty(string.Join(' ', header.Skip(titleAt + 1)));

        var slices = new List<(string Label, double Value)>();
        var warnings = new List<string>();
        foreach (var statement in statements.Skip(1))
        {
            var keyword = Statements.FirstWord(statement);
            if (keyword.Equals("title", StringComparison.OrdinalIgnoreCase)) title = Statements.NullIfEmpty(statement[keyword.Length..].Trim());
            else if (ReadSlice(statement) is not { } slice) warnings.Add(Statements.Unreadable(statement));
            else if (slices.Count < Graph.MaxNodes) slices.Add(slice);
            else
            {
                warnings.Add($"diagram truncated: slice cap ({Graph.MaxNodes}) reached");
                break;
            }
        }
        if (slices.Count == 0) return null;

        var barStart = slices.Max(slice => Labels.Width(slice.Label)) + 2;
        var total = slices.Sum(slice => slice.Value);
        var rows = slices.Select(slice =>
        {
            var share = total == 0 ? 0 : slice.Value / total;
            var suffix = $"{Math.Floor(share * 100 + 0.5),3}%" + (showsData ? $"  ({Format(slice.Value)})" : "");
            return (slice.Label, slice.Value, Share: share, Suffix: suffix);
        }).ToList();

        var suffixStart = barStart + BarWidth + 1;
        var width = suffixStart + rows.Max(row => row.Suffix.Length);
        var y = 0;
        var canvas = new Canvas(width, rows.Count + (title is null ? 0 : 1));
        if (title is not null) canvas.Text(title, Math.Max(0, width - Labels.Width(title)) / 2, y++, MermaidRole.Title);
        foreach (var (label, value, share, suffix) in rows)
        {
            var eighths = (int)Math.Floor(share * BarWidth * 8 + 0.5);
            // Every value shows at least a bit.
            if (eighths == 0 && value > 0) eighths = 1;
            var bar = new string('█', eighths / 8) + (eighths % 8 == 0 ? "" : Eighths[eighths % 8 - 1]);
            canvas.Text(label, 0, y, MermaidRole.Text);
            canvas.Text(bar, barStart, y, MermaidRole.Edge);
            canvas.Text(new string('░', BarWidth - bar.Length), barStart + bar.Length, y, MermaidRole.Border);
            canvas.Text(suffix, suffixStart, y++, MermaidRole.EdgeLabel);
        }
        return new(canvas, warnings);
    }

    /// <summary>Reads <c>"Label" : 42.5</c>.</summary>
    private static (string Label, double Value)? ReadSlice(string statement)
    {
        var isQuoted = Statements.QuoteMask(statement);
        var colon = Enumerable.Range(0, statement.Length).FirstOrDefault(i => statement[i] == ':' && !isQuoted[i], -1);
        if (colon < 0) return null;
        var label = Labels.Fit(Labels.Clean(statement[..colon]), MaxLabel);
        var number = statement[(colon + 1)..].Trim();
        // A diagram that is still being written may end before the number.
        var value = 0.0;
        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
        if (number != "" && !double.TryParse(number, style, CultureInfo.InvariantCulture, out value)) return null;
        return label != "" && double.IsFinite(value) && value >= 0 ? (label, value) : null;
    }

    /// <summary>Without an exponent, except for extreme numbers, as JavaScript does it.</summary>
    private static string Format(double value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        return value is 0 or >= 1e-6 and < 1e21 ? decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture) : text.Replace("E-0", "e-").Replace('E', 'e');
    }
}
