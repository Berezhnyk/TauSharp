using static TauSharp.Tui.Diagrams.SequenceItem;

namespace TauSharp.Tui.Diagrams;

/// <summary>
/// Draws participants as columns with a box at the top and at the bottom and a lifeline between them. The columns are as
/// far apart as the widest text between them needs.
/// </summary>
internal sealed class SequenceLayout
{
    private const int MinGap = 5;
    private const int BoxHeight = 3;

    private readonly SequenceDiagram _diagram;
    private readonly string[] _labels;
    private readonly int[] _boxWidths;
    /// <summary>The column of each lifeline.</summary>
    private readonly int[] _lifelines;
    /// <summary>The first row of each item.</summary>
    private readonly int[] _rows;
    /// <summary>The first row of the boxes at the bottom.</summary>
    private readonly int _bottom;

    private SequenceLayout(SequenceDiagram diagram)
    {
        _diagram = diagram;
        _labels = [.. diagram.Participants.Select(label => Labels.Fit(label, Labels.WrapWidth))];
        _boxWidths = [.. _labels.Select(BoxWidth)];
        _lifelines = PlaceLifelines();
        _rows = new int[diagram.Items.Count];
        _bottom = BoxHeight + 1;
        for (var i = 0; i < _rows.Length; i++)
        {
            _rows[i] = _bottom;
            _bottom += diagram.Items[i] switch
            {
                Note or Message { IsToSelf: true } => 4,
                Message { Text: not null } => 3,
                _ => 2,
            };
        }
    }

    private static int BoxWidth(string text) => Math.Max(1, Labels.Width(text)) + BoxDrawing.Frame;
    private static int TextWidth(string? text) => text is null ? 0 : Labels.Width(text);
    private static int HalfUp(int number) => (number + 1) / 2;

    public static Canvas? Draw(SequenceDiagram diagram) => new SequenceLayout(diagram).Draw();

    private int[] PlaceLifelines()
    {
        var gaps = new int[_labels.Length - 1];
        for (var i = 0; i < gaps.Length; i++) gaps[i] = Math.Max(MinGap, HalfUp(_boxWidths[i]) + HalfUp(_boxWidths[i + 1]) + 1);

        // Narrow items first: what they need helps the wide ones too.
        foreach (var (first, last, width) in _diagram.Items.SelectMany(NeededWidths).OrderBy(need => need.Last - need.First))
        {
            if (first < 0 || last >= _labels.Length) continue;
            var current = gaps.AsSpan(first..last).ToArray().Sum();
            if (current < width) gaps[last - 1] += width - current;
        }

        var lifelines = new int[_labels.Length];
        lifelines[0] = _boxWidths[0] / 2;
        // Notes left of the first participant move everything to the right.
        foreach (var item in _diagram.Items)
            if (item is Note { Side: NoteSide.Left, From: 0 } note) lifelines[0] = Math.Max(lifelines[0], Labels.Width(note.Text) + BoxDrawing.Frame + 1);
        for (var i = 1; i < lifelines.Length; i++) lifelines[i] = lifelines[i - 1] + gaps[i - 1];
        return lifelines;
    }

    /// <summary>The distance that an item needs between two participants. The other one may not exist.</summary>
    private static IEnumerable<(int First, int Last, int Width)> NeededWidths(SequenceItem item) => item switch
    {
        Message { IsToSelf: true } message => [(message.From, message.From + 1, TextWidth(message.Text) + 7)],
        Message message => [(Math.Min(message.From, message.To), Math.Max(message.From, message.To), Math.Max(TextWidth(message.Text) + 2, 4))],
        Note { Side: NoteSide.Left } note => [(note.From - 1, note.From, Labels.Width(note.Text) + 7)],
        Note { Side: NoteSide.Right } note => [(note.From, note.From + 1, Labels.Width(note.Text) + 7)],
        Note note when note.From < note.To => [(note.From, note.To, Labels.Width(note.Text) - 1)],
        Note note => [(note.From - 1, note.From, HalfUp(Labels.Width(note.Text) + 4) + 2), (note.From, note.From + 1, HalfUp(Labels.Width(note.Text) + 4) + 2)],
        _ => [],
    };

    private Box NoteBox(Note note, int row)
    {
        var width = Labels.Width(note.Text) + BoxDrawing.Frame;
        var (first, last) = (_lifelines[note.From], _lifelines[note.To]);
        if (note.Side == NoteSide.Right) return new(first + 2, row, width, 3);
        if (note.Side == NoteSide.Left) return new(Math.Max(0, first - 1 - width), row, width, 3);
        width = Math.Max(last - first + 5, width);
        return new(Math.Max(0, (first + last) / 2 - width / 2), row, width, 3);
    }

    private int CanvasWidth()
    {
        var width = _lifelines[^1] + HalfUp(_boxWidths[^1]) + 1;
        foreach (var item in _diagram.Items)
        {
            width = Math.Max(width, item switch
            {
                Message { IsToSelf: true } message => _lifelines[message.From] + 5 + TextWidth(message.Text) + 1,
                Note note => NoteBox(note, 0).Right + 2,
                Divider divider => Labels.Width(divider.Text) + 4,
                _ => 0,
            });
        }
        return width;
    }

    private Canvas? Draw()
    {
        var width = CanvasWidth();
        if ((long)width * (_bottom + BoxHeight) > Canvas.MaxCells) return null;
        var canvas = new Canvas(width, _bottom + BoxHeight);

        for (var i = 0; i < _labels.Length; i++)
            foreach (var row in (int[])[0, _bottom])
                BoxDrawing.Draw(canvas, new(Math.Max(0, _lifelines[i] - _boxWidths[i] / 2), row, _boxWidths[i], BoxHeight), [_labels[i]], Shape.Rectangle);
        foreach (var (i, item) in _diagram.Items.Index()) if (item is Note note) BoxDrawing.Draw(canvas, NoteBox(note, _rows[i]), [note.Text], Shape.Rectangle);
        foreach (var x in _lifelines)
        {
            canvas.Join(x, BoxHeight - 1, Sides.Down);
            canvas.VerticalLine(x, BoxHeight, _bottom - 1);
            canvas.Join(x, _bottom, Sides.Up);
        }
        foreach (var (i, item) in _diagram.Items.Index())
        {
            if (item is Message message) DrawMessage(canvas, message, _rows[i]);
            else if (item is Divider divider)
            {
                for (var x = 0; x < width; x++) canvas.Set(x, _rows[i], "─", MermaidRole.Edge);
                canvas.TextOverLines($" {Labels.Fit(divider.Text, width - 4)} ", 2, _rows[i], MermaidRole.EdgeLabel);
            }
        }
        foreach (var activation in _diagram.Activations)
            canvas.DoubleLine(_lifelines[activation.Participant], ArrowRow(activation.First), activation.Last is { } last ? LastRow(last) : _bottom - 1);

        canvas.ResolveLines();
        return canvas;
    }

    /// <summary>The row of an arrow is below its text.</summary>
    private int ArrowRow(int item) => _rows[item] + (_diagram.Items[item] is Message { IsToSelf: false, Text: not null } ? 1 : 0);
    private int LastRow(int item) => _diagram.Items[item] is Message { IsToSelf: true } ? _rows[item] + 2 : ArrowRow(item);

    private void DrawMessage(Canvas canvas, Message message, int row)
    {
        var line = message.IsDashed ? "╌" : "─";
        var start = _lifelines[message.From];
        if (message.IsToSelf)
        {
            canvas.Join(start, row, Sides.Right);
            Edge(start + 1, row, line);
            Edge(start + 2, row, line);
            Edge(start + 3, row, "╮");
            Edge(start + 3, row + 1, "│");
            Edge(start + 1, row + 2, message.IsLost ? "×" : "◄");
            Edge(start + 2, row + 2, line);
            Edge(start + 3, row + 2, "╯");
            if (message.Text is not null) canvas.TextOverLines(message.Text, start + 5, row + 1, MermaidRole.Text);
            return;
        }

        var end = _lifelines[message.To];
        var isRight = end > start;
        var (first, last) = (Math.Min(start, end), Math.Max(start, end));
        var arrowRow = message.Text is null ? row : row + 1;
        canvas.Join(start, arrowRow, isRight ? Sides.Right : Sides.Left);
        for (var x = first + 1; x < last; x++) Edge(x, arrowRow, line);
        Edge(isRight ? end - 1 : end + 1, arrowRow, message.IsLost ? "×" : isRight ? "▶" : "◄");
        if (message.Text is null) return;
        var space = last - first - 1;
        var text = Labels.Fit(message.Text, Math.Max(1, space));
        canvas.TextOverLines(text, first + 1 + Math.Max(0, space - Labels.Width(text)) / 2, row, MermaidRole.Text);

        void Edge(int x, int y, string glyph) => canvas.Set(x, y, glyph, MermaidRole.Edge);
    }
}
