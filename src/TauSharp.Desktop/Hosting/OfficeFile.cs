using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace TauSharp.Desktop.Hosting;

public sealed record Span(string Text, bool Bold = false, bool Italic = false);
public abstract record Part;
public sealed record HeadingPart(int Level, IReadOnlyList<Span> Spans) : Part;
public sealed record TextPart(IReadOnlyList<Span> Spans, string? Marker = null, int Level = 0) : Part;
public sealed record PicturePart(byte[] Data) : Part;
public sealed record TablePart(IReadOnlyList<IReadOnlyList<IReadOnlyList<Part>>> Rows) : Part;
/// <summary>Where a slide starts.</summary>
public sealed record SlidePart(int Number) : Part;
public sealed record SheetTable(string Name, IReadOnlyList<string[]> Rows, bool IsCut);

/// <summary>Reads the contents of Word, Excel and PowerPoint files, without their layout.</summary>
public sealed class OfficeFile : IDisposable
{
    public const int MaxParts = 3000, MaxRows = 20_000, MaxColumns = 200;
    /// <summary>A part of a file that unpacks to more than this is not a document that someone reads.</summary>
    private const long MaxEntry = 200_000_000;

    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main", A = "http://schemas.openxmlformats.org/drawingml/2006/main",
        R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships", S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main", P = "http://schemas.openxmlformats.org/presentationml/2006/main",
        Rel = "http://schemas.openxmlformats.org/package/2006/relationships";

    private readonly ZipArchive _zip;
    private int _count;

    private OfficeFile(Stream stream) => _zip = new(stream, ZipArchiveMode.Read);
    public void Dispose() => _zip.Dispose();

    /// <summary>Reads a Word or PowerPoint file.</summary>
    public static IReadOnlyList<Part> ReadParts(Stream stream, FileKind kind) { using var f = new OfficeFile(stream); return kind == FileKind.Slides ? f.Slides() : f.Document(); }
    public static IReadOnlyList<SheetTable> ReadSheets(Stream stream) { using var f = new OfficeFile(stream); return f.Sheets(); }

    private byte[]? Bytes(string path)
    {
        if (_zip.GetEntry(path.TrimStart('/')) is not { } entry) return null;
        if (entry.Length > MaxEntry) throw new InvalidDataException("This file is too large to show here.");
        using var s = entry.Open();
        using var copy = new MemoryStream();
        s.CopyTo(copy);
        return copy.ToArray();
    }

    private XElement? Xml(string path)
    {
        if (Bytes(path) is not { } data) return null;
        using var reader = XmlReader.Create(new MemoryStream(data), new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root;
    }

    /// <summary>The files that a part of the package refers to, by their id.</summary>
    private Dictionary<string, string> Links(string path)
    {
        var folder = path[..(path.LastIndexOf('/') + 1)];
        var links = new Dictionary<string, string>();
        foreach (var r in Xml($"{folder}_rels/{path[folder.Length..]}.rels")?.Elements(Rel + "Relationship") ?? [])
            if ((string?)r.Attribute("TargetMode") != "External" && (string?)r.Attribute("Id") is { } id && (string?)r.Attribute("Target") is { } target)
                links[id] = new Uri(new Uri("http://x/" + folder), target).AbsolutePath.TrimStart('/');
        return links;
    }

    private Part? Picture(XElement blip, Dictionary<string, string> links) =>
        (string?)blip.Attribute(R + "embed") is { } id && links.TryGetValue(id, out var path) && Bytes(path) is { } data ? new PicturePart(data) : null;

    // ---- Word ----

    private Dictionary<string, string> _styles = [];
    private Dictionary<(string Num, int Level), string> _formats = [];
    private readonly Dictionary<(string Num, int Level), int> _numbers = [];

    private List<Part> Document()
    {
        const string main = "word/document.xml";
        var body = Xml(main)?.Element(W + "body") ?? throw new InvalidDataException("This is not a Word document.");
        // The ids of styles are translated, and their names are not.
        _styles = (Xml("word/styles.xml")?.Elements(W + "style") ?? []).Where(s => s.Attribute(W + "styleId") is not null)
            .GroupBy(s => (string)s.Attribute(W + "styleId")!).ToDictionary(g => g.Key, g => ((string?)g.First().Element(W + "name")?.Attribute(W + "val") ?? g.Key).ToLowerInvariant());
        if (Xml("word/numbering.xml") is { } numbering)
        {
            var kinds = numbering.Elements(W + "abstractNum").ToLookup(a => (string?)a.Attribute(W + "abstractNumId"));
            foreach (var num in numbering.Elements(W + "num"))
                foreach (var level in kinds[Val(num.Element(W + "abstractNumId"))].Elements(W + "lvl"))
                    _formats[((string?)num.Attribute(W + "numId") ?? "", (int?)level.Attribute(W + "ilvl") ?? 0)] = Val(level.Element(W + "numFmt")) ?? "";
        }
        var parts = new List<Part>();
        Blocks(body, Links(main), parts);
        return parts;
    }

    private static string? Val(XElement? e) => (string?)e?.Attribute(W + "val");
    private static bool IsOn(XElement? e) => e is not null && Val(e) is not ("0" or "false" or "none");

    private void Blocks(XElement parent, Dictionary<string, string> links, List<Part> target)
    {
        foreach (var e in parent.Elements())
        {
            if (_count >= MaxParts) return;
            if (e.Name == W + "p") Paragraph(e, links, target);
            else if (e.Name == W + "tbl")
                Add(target, new TablePart([.. e.Elements(W + "tr").Select(r => (IReadOnlyList<IReadOnlyList<Part>>)[.. r.Elements(W + "tc").Select(c => { var cell = new List<Part>(); Blocks(c, links, cell); return cell; })])]));
            else if (e.Name == W + "sdt" && e.Element(W + "sdtContent") is { } content) Blocks(content, links, target);
        }
    }

    private void Add(List<Part> target, Part part) { target.Add(part); _count++; }

    private void Paragraph(XElement p, Dictionary<string, string> links, List<Part> target)
    {
        var spans = new List<Span>();
        // Text boxes repeat their contents for old versions of Word, and deleted text is still in the file.
        foreach (var run in p.Descendants(W + "r").Where(r => r.Ancestors().TakeWhile(a => a != p).All(a => a.Name != W + "del" && a.Name.LocalName != "Fallback")))
        {
            var look = run.Element(W + "rPr");
            var text = string.Concat(run.Elements().Select(e => e.Name.LocalName switch { "t" => e.Value, "tab" => "\t", "br" or "cr" => "\n", "noBreakHyphen" => "-", _ => "" }));
            if (text.Length > 0) Join(spans, new(text, IsOn(look?.Element(W + "b")), IsOn(look?.Element(W + "i"))));
        }
        var style = Val(p.Element(W + "pPr")?.Element(W + "pStyle")) is { } id ? _styles.GetValueOrDefault(id, id.ToLowerInvariant()) : "";
        if (spans.Any(s => !string.IsNullOrWhiteSpace(s.Text)))
        {
            var list = p.Element(W + "pPr")?.Element(W + "numPr");
            if (style == "title") Add(target, new HeadingPart(0, spans));
            else if (style.StartsWith("heading ") && int.TryParse(style[8..], out var level)) Add(target, new HeadingPart(level, spans));
            else if (Val(list?.Element(W + "numId")) is { } num && num != "0")
            {
                var depth = int.TryParse(Val(list!.Element(W + "ilvl")), out var d) ? d : 0;
                Add(target, new TextPart(spans, Marker(num, depth), depth));
            }
            else if (style.StartsWith("list bullet") || style.StartsWith("list number"))
                Add(target, new TextPart(spans, style.StartsWith("list bullet") ? "•" : Marker(style, 0, "decimal"), style[^1] is >= '2' and <= '9' ? style[^1] - '1' : 0));
            else Add(target, new TextPart(spans));
        }
        foreach (var blip in p.Descendants(A + "blip")) if (Picture(blip, links) is { } picture) Add(target, picture);
    }

    private string Marker(string num, int level, string? format = null)
    {
        format ??= _formats.GetValueOrDefault((num, level), "bullet");
        if (format is "bullet" or "none") return "•";
        foreach (var deeper in _numbers.Keys.Where(k => k.Num == num && k.Level > level).ToList()) _numbers.Remove(deeper);
        var n = _numbers[(num, level)] = _numbers.GetValueOrDefault((num, level)) + 1;
        return format switch { "lowerLetter" => Letters(n).ToLowerInvariant(), "upperLetter" => Letters(n), _ => n.ToString(CultureInfo.InvariantCulture) } + ".";
    }

    private static string Letters(int n) { var s = ""; for (; n > 0; n = (n - 1) / 26) s = (char)('A' + (n - 1) % 26) + s; return s; }

    private static void Join(List<Span> spans, Span next)
    {
        if (spans is [.., var last] && last.Bold == next.Bold && last.Italic == next.Italic) spans[^1] = last with { Text = last.Text + next.Text };
        else spans.Add(next);
    }

    // ---- PowerPoint ----

    private List<Part> Slides()
    {
        const string main = "ppt/presentation.xml";
        var show = Xml(main) ?? throw new InvalidDataException("This is not a PowerPoint file.");
        var (links, parts, number) = (Links(main), new List<Part>(), 0);
        foreach (var id in show.Element(P + "sldIdLst")?.Elements(P + "sldId") ?? [])
        {
            if (_count >= MaxParts) break;
            if ((string?)id.Attribute(R + "id") is not { } key || !links.TryGetValue(key, out var path) || Xml(path) is not { } slide) continue;
            var own = Links(path);
            Add(parts, new SlidePart(++number));
            var shapes = slide.Descendants().Where(e => (e.Name == P + "sp" || e.Name == P + "pic" || e.Name == P + "graphicFrame") && e.Ancestors().All(a => a.Name.LocalName != "Fallback")).ToList();
            // The title comes first, wherever it is in the file.
            foreach (var shape in shapes.OrderBy(s => IsTitle(s) ? 0 : 1))
            {
                if (shape.Name == P + "pic") { foreach (var blip in shape.Descendants(A + "blip")) if (Picture(blip, own) is { } picture) Add(parts, picture); }
                else if (shape.Descendants(A + "tbl").FirstOrDefault() is { } table)
                    Add(parts, new TablePart([.. table.Elements(A + "tr").Select(r => (IReadOnlyList<IReadOnlyList<Part>>)[.. r.Elements(A + "tc").Select(c => c.Descendants(A + "p").Select(Text).Where(s => s.Count > 0).Select(s => (Part)new TextPart(s)).ToList())])]));
                else
                    foreach (var p in shape.Descendants(A + "p"))
                        if (Text(p) is { Count: > 0 } spans) Add(parts, IsTitle(shape) ? new HeadingPart(1, spans) : new TextPart(spans, null, (int?)p.Element(A + "pPr")?.Attribute("lvl") ?? 0));
            }
        }
        return parts;

        static bool IsTitle(XElement shape) => (string?)shape.Descendants(P + "ph").FirstOrDefault()?.Attribute("type") is "title" or "ctrTitle";
        static List<Span> Text(XElement p)
        {
            var spans = new List<Span>();
            foreach (var r in p.Elements())
                if (r.Name == A + "br") Join(spans, new("\n"));
                else if (r.Element(A + "t")?.Value is { Length: > 0 } text) Join(spans, new(text, (string?)r.Element(A + "rPr")?.Attribute("b") is "1" or "true", (string?)r.Element(A + "rPr")?.Attribute("i") is "1" or "true"));
            return spans.All(s => string.IsNullOrWhiteSpace(s.Text)) ? [] : spans;
        }
    }

    // ---- Excel ----

    private enum CellLook { Plain, Date, DateTime, Time, Percent }

    private List<SheetTable> Sheets()
    {
        const string main = "xl/workbook.xml";
        var book = Xml(main) ?? throw new InvalidDataException("This is not an Excel workbook.");
        var links = Links(main);
        string[] shared = [.. (Xml("xl/sharedStrings.xml")?.Elements(S + "si") ?? []).Select(Rich)];
        var looks = Looks();
        var from1904 = (string?)book.Element(S + "workbookPr")?.Attribute("date1904") is "1" or "true";
        var tables = new List<SheetTable>();
        foreach (var sheet in book.Element(S + "sheets")?.Elements(S + "sheet") ?? [])
        {
            if ((string?)sheet.Attribute("state") is "hidden" or "veryHidden") continue;
            if ((string?)sheet.Attribute(R + "id") is not { } id || !links.TryGetValue(id, out var path) || Xml(path)?.Element(S + "sheetData") is not { } data) continue;
            var (rows, isCut, next) = (new List<string[]>(), false, 1);
            foreach (var row in data.Elements(S + "row"))
            {
                var number = (int?)row.Attribute("r") ?? next;
                if (number > MaxRows) { isCut = true; break; }
                while (rows.Count < number - 1) rows.Add([]);
                next = number + 1;
                var cells = new List<string>();
                foreach (var c in row.Elements(S + "c"))
                {
                    var column = (string?)c.Attribute("r") is { } name ? Column(name) : cells.Count;
                    if (column >= MaxColumns) { isCut = true; break; }
                    while (cells.Count < column) cells.Add("");
                    cells.Add(Show(c, shared, looks, from1904));
                }
                rows.Add([.. cells]);
            }
            while (rows is [.., var last] && last.All(string.IsNullOrEmpty)) rows.RemoveAt(rows.Count - 1);
            tables.Add(new((string?)sheet.Attribute("name") ?? "Sheet", rows, isCut));
        }
        return tables;
    }

    private static string Rich(XElement e) => string.Concat(e.Descendants(S + "t").Where(t => t.Parent!.Name != S + "rPh").Select(t => t.Value));
    private static int Column(string cell) => cell.TakeWhile(char.IsAsciiLetter).Aggregate(0, (n, ch) => n * 26 + char.ToUpperInvariant(ch) - 'A' + 1) - 1;

    private CellLook[] Looks()
    {
        if (Xml("xl/styles.xml") is not { } styles) return [];
        var own = (styles.Element(S + "numFmts")?.Elements(S + "numFmt") ?? []).GroupBy(f => (int?)f.Attribute("numFmtId") ?? 0).ToDictionary(g => g.Key, g => (string?)g.First().Attribute("formatCode") ?? "");
        return [.. (styles.Element(S + "cellXfs")?.Elements(S + "xf") ?? []).Select(x => (int?)x.Attribute("numFmtId") ?? 0).Select(id => id switch
        {
            9 or 10 => CellLook.Percent,
            >= 14 and <= 17 => CellLook.Date,
            >= 18 and <= 21 or >= 45 and <= 47 => CellLook.Time,
            22 => CellLook.DateTime,
            _ => own.TryGetValue(id, out var code) ? LookOf(code) : CellLook.Plain,
        })];
    }

    private static CellLook LookOf(string code)
    {
        // What stands in quotes or brackets, or after a backslash, is text or a color. [h] counts hours beyond a day.
        var bare = System.Text.RegularExpressions.Regex.Replace(code.Split(';')[0], """\"[^\"]*\"|\\.|\[[^\]]*\]|General""", "").ToLowerInvariant();
        if (bare.Contains('%')) return CellLook.Percent;
        var (date, time) = (bare.Contains('y') || bare.Contains('d'), bare.Contains('h') || bare.Contains('s'));
        return date && time ? CellLook.DateTime : date || bare.Contains('m') && !time ? CellLook.Date : time ? CellLook.Time : CellLook.Plain;
    }

    private static string Show(XElement c, string[] shared, CellLook[] looks, bool from1904)
    {
        var value = c.Element(S + "v")?.Value;
        switch ((string?)c.Attribute("t"))
        {
            case "s": return int.TryParse(value, out var i) && i >= 0 && i < shared.Length ? shared[i] : "";
            case "inlineStr": return c.Element(S + "is") is { } text ? Rich(text) : "";
            case "b": return value == "1" ? "TRUE" : "FALSE";
            case "str" or "e" or "d": return value ?? "";
        }
        // Programs that write a formula without calculating it leave no value.
        if (string.IsNullOrEmpty(value)) return c.Element(S + "f")?.Value is { Length: > 0 } formula ? "=" + formula : "";
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return value;
        var look = looks.ElementAtOrDefault((int?)c.Attribute("s") ?? 0);
        if (look == CellLook.Percent) return (n * 100).ToString("0.##", CultureInfo.CurrentCulture) + "%";
        if (look != CellLook.Plain && n is >= 0 and < 2_958_466 && DateTime.FromOADate(from1904 ? n + 1462 : n) is var at)
            return look switch { CellLook.Date => at.ToString("d", CultureInfo.CurrentCulture), CellLook.Time => at.ToString("T", CultureInfo.CurrentCulture), _ => at.ToString("g", CultureInfo.CurrentCulture) };
        // Fifteen digits are what Excel keeps, which hides the noise of binary fractions.
        return n.ToString("G15", CultureInfo.CurrentCulture);
    }

    // ---- CSV ----

    public static SheetTable ReadCsv(TextReader reader, char? separator = null)
    {
        var (rows, row, cell, quoted) = (new List<string[]>(), new List<string>(), new StringBuilder(), false);
        var first = separator is null ? reader.ReadLine() ?? "" : "";
        // Excel writes semicolons where the comma is the decimal sign.
        var by = separator ?? new[] { ',', ';', '\t', '|' }.MaxBy(s => first.Count(ch => ch == s));
        using var all = new Joined(first, reader, separator is null);
        void EndCell() { if (row.Count < MaxColumns) row.Add(cell.ToString()); cell.Clear(); }
        for (int next; (next = all.Read()) >= 0;)
        {
            var ch = (char)next;
            if (quoted) { if (ch != '"') cell.Append(ch); else if (all.Peek() == '"') { cell.Append('"'); all.Read(); } else quoted = false; }
            else if (ch == '"' && cell.Length == 0) quoted = true;
            else if (ch == by) EndCell();
            else if (ch == '\n')
            {
                EndCell();
                rows.Add([.. row]);
                row.Clear();
                if (rows.Count >= MaxRows) return new("", rows, all.Peek() >= 0);
            }
            else if (ch != '\r') cell.Append(ch);
        }
        if (cell.Length > 0 || row.Count > 0) { EndCell(); rows.Add([.. row]); }
        return new("", rows, false);
    }

    /// <summary>Puts the line that was read ahead back in front.</summary>
    private sealed class Joined(string first, TextReader rest, bool hasFirst) : TextReader
    {
        private readonly string _first = hasFirst ? first + "\n" : "";
        private int _at;
        public override int Peek() => _at < _first.Length ? _first[_at] : rest.Peek();
        public override int Read() => _at < _first.Length ? _first[_at++] : rest.Read();
    }
}
