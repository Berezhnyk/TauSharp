namespace TauSharp.Tui.Diagrams;

/// <summary>What is on the lifelines, from top to bottom.</summary>
internal abstract record SequenceItem
{
    public sealed record Message(int From, int To, string? Text, bool IsDashed, bool IsLost) : SequenceItem
    {
        public bool IsToSelf => From == To;
    }

    /// <summary>A note over participants, or beside one.</summary>
    public sealed record Note(NoteSide Side, int From, int To, string Text) : SequenceItem;

    /// <summary>The start of a block such as a loop, one of its parts, or its end.</summary>
    public sealed record Divider(string Text) : SequenceItem;
}

internal enum NoteSide { Over, Left, Right }

/// <summary>The part of a lifeline where a participant is active: from one item to another, or to the end.</summary>
internal sealed class Activation(int participant, int first)
{
    public int Participant => participant;
    public int First => first;
    public int? Last { get; set; }
}

/// <summary><c>sequenceDiagram</c>: participants, messages, notes and blocks.</summary>
internal sealed class SequenceDiagram
{
    // Longer operators first. "x" at the end is a lost message.
    private static readonly string[] Operators = ["-->>", "->>", "--x", "-x", "--)", "-)", "-->", "->"];

    private readonly Dictionary<string, int> _index = [];
    private readonly List<string> _warnings = [];
    /// <summary>The open blocks, and whether they are drawn.</summary>
    private readonly Stack<bool> _blocks = [];
    private string? _limit;
    /// <summary>The number of the last message, if they are numbered.</summary>
    private int? _number;

    public List<string> Participants { get; } = [];
    public List<SequenceItem> Items { get; } = [];
    public List<Activation> Activations { get; } = [];

    public static Drawing? Draw(string source)
    {
        var diagram = new SequenceDiagram();
        foreach (var statement in Statements.Of(source).Skip(1))
        {
            var isRead = diagram.Read(statement);
            if (diagram._limit is not null)
            {
                diagram._warnings.Add($"diagram truncated: {diagram._limit}");
                break;
            }
            if (!isRead) diagram._warnings.Add(Statements.Unreadable(statement));
        }
        return diagram.Participants.Count > 0 && SequenceLayout.Draw(diagram) is { } canvas ? new(canvas, diagram._warnings) : null;
    }

    private bool Read(string statement)
    {
        var keyword = Statements.FirstWord(statement);
        var rest = statement[keyword.Length..].Trim();
        keyword = keyword.ToLowerInvariant();
        switch (keyword)
        {
            case "participant" or "actor":
                if (rest == "") return false;
                if (Statements.SplitOnce(rest, " as ") is var (id, label)) AddParticipant(id.Trim(), Labels.Clean(label));
                else AddParticipant(rest);
                return true;
            case "autonumber":
                _number ??= 0;
                return true;
            case "activate" or "deactivate":
                // It belongs to the message before.
                if (Items.Count > 0 && _index.TryGetValue(rest, out var participant))
                {
                    if (keyword == "activate") Activations.Add(new(participant, Items.Count - 1));
                    else Deactivate(participant);
                }
                return true;
            case "create" or "destroy" or "title" or "acctitle" or "accdescr" or "links" or "link" or "properties":
                return true;
            case "note":
                return ReadNote(rest);
            case "loop" or "alt" or "opt" or "par" or "critical" or "break":
                _blocks.Push(true);
                AddItem(new SequenceItem.Divider(Labels.DecodeEntities(statement)));
                return true;
            case "else" or "and" or "option":
                if (_blocks.TryPeek(out var isDrawn) && isDrawn) AddItem(new SequenceItem.Divider(Labels.DecodeEntities(statement)));
                return true;
            case "rect" or "box":
                _blocks.Push(false);
                return true;
            case "end":
                if (_blocks.TryPop(out isDrawn) && isDrawn) AddItem(new SequenceItem.Divider("end"));
                return true;
            default:
                return ReadMessage(statement);
        }
    }

    private int? AddParticipant(string id, string? label = null)
    {
        if (_index.TryGetValue(id, out var existing))
        {
            if (label is not null) Participants[existing] = label;
            return existing;
        }
        if (Participants.Count >= Graph.MaxNodes)
        {
            _limit ??= $"participant cap ({Graph.MaxNodes}) reached";
            return null;
        }
        _index[id] = Participants.Count;
        Participants.Add(label ?? id);
        return Participants.Count - 1;
    }

    private bool AddItem(SequenceItem item)
    {
        if (Items.Count >= Graph.MaxEdges)
        {
            _limit ??= $"item cap ({Graph.MaxEdges}) reached";
            return false;
        }
        Items.Add(item);
        return true;
    }

    private void Deactivate(int participant)
    {
        if (Activations.FindLast(activation => activation.Participant == participant && activation.Last is null) is { } open) open.Last = Items.Count - 1;
    }

    /// <summary>Reads <c>over A,B: text</c>, <c>left of A: text</c> or <c>right of A: text</c>.</summary>
    private bool ReadNote(string text)
    {
        foreach (var (prefix, side) in ((string, NoteSide)[])[("over ", NoteSide.Over), ("left of ", NoteSide.Left), ("right of ", NoteSide.Right)])
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (Statements.SplitOnce(text[prefix.Length..], ":") is not var (names, note)) return false;
            var ids = names.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (ids.Length == 0 || AddParticipant(ids[0]) is not { } first) return false;
            var second = first;
            if (side == NoteSide.Over && ids.Length > 1)
            {
                if (AddParticipant(ids[1]) is not { } last) return false;
                second = last;
            }
            AddItem(new SequenceItem.Note(side, Math.Min(first, second), Math.Max(first, second), Labels.DecodeEntities(note.Trim())));
            return true;
        }
        return false;
    }

    /// <summary>Reads <c>A->>B: text</c>. <c>+</c> before the target activates it, and <c>-</c> deactivates the source.</summary>
    private bool ReadMessage(string statement)
    {
        if (FindOperator(statement) is not var (at, arrow)) return false;
        var from = statement[..at].Trim();
        var rest = statement[(at + arrow.Length)..].TrimStart();
        var target = rest.TrimStart('+', '-');
        var marks = rest[..^target.Length];
        var split = Statements.SplitOnce(target, ":");
        var to = (split?.Head ?? target).Trim();
        if (from == "" || to == "" || AddParticipant(from) is not { } source || AddParticipant(to) is not { } receiver) return false;

        var text = split is var (_, label) ? Statements.NullIfEmpty(Labels.DecodeEntities(label.Trim())) : null;
        if (_number is not null) text = $"{++_number}." + (text is null ? "" : " " + text);
        if (!AddItem(new SequenceItem.Message(source, receiver, text, arrow.StartsWith("--", StringComparison.Ordinal), arrow.EndsWith('x')))) return true;
        if (marks.Contains('+')) Activations.Add(new(receiver, Items.Count - 1));
        if (marks.Contains('-')) Deactivate(source);
        return true;
    }

    private static (int At, string Arrow)? FindOperator(string statement)
    {
        for (var at = statement.IndexOf('-'); at >= 0; at = statement.IndexOf('-', at + 1))
        {
            foreach (var arrow in Operators)
            {
                if (string.CompareOrdinal(statement, at, arrow, 0, arrow.Length) != 0) continue;
                // In "pre-x->>B" the first dash is a part of the name.
                var end = at + arrow.Length;
                if (arrow[^1] is 'x' or ')' && end < statement.Length && (statement[end] is '-' or '>')) continue;
                return (at, arrow);
            }
            if (at + 1 >= statement.Length) break;
        }
        return null;
    }
}
