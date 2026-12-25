namespace TauSharp.Tui.Diagrams;

/// <summary>The characters of lines and boxes.</summary>
internal static class Glyphs
{
    // Indexed by the sides: up 1, down 2, left 4, right 8.
    private static readonly string[] Solid = [" ", "│", "│", "│", "─", "┘", "┐", "┤", "─", "└", "┌", "├", "─", "┴", "┬", "┼"];
    private static readonly string[] Thick = [" ", "┃", "┃", "┃", "━", "┛", "┓", "┫", "━", "┗", "┏", "┣", "━", "┻", "┳", "╋"];

    private static readonly Dictionary<string, string> Vertical = Pairs("╔╚ ╗╝ ╤╧ ┌└ ┐┘ ┏┗ ┓┛ ╭╰ ╮╯ ┬┴ ┳┻ ▼▲ ▽△");
    private static readonly Dictionary<string, string> Horizontal = Pairs("╔╗ ╚╝ ╟╢ ┌┐ └┘ ┏┓ ┗┛ ╭╮ ╰╯ ├┤ ┣┫ ▶◄ ▷◁");

    private static Dictionary<string, string> Pairs(string pairs)
    {
        var result = new Dictionary<string, string>();
        foreach (var pair in pairs.Split(' '))
        {
            var (first, second) = (pair[..1], pair[1..]);
            result[first] = second;
            result[second] = first;
        }
        return result;
    }

    /// <summary>The character of a line. Where kinds of lines meet, it is solid.</summary>
    public static string Line(Sides sides, Strokes strokes) => (strokes, sides) switch
    {
        (Strokes.Thick, _) => Thick[(int)sides],
        (Strokes.Dotted, <= Sides.Vertical) => "╎",
        (Strokes.Dotted, Sides.Left or Sides.Right or Sides.Horizontal) => "╌",
        _ => Solid[(int)sides],
    };

    /// <summary>A line that meets a double line.</summary>
    public static string JoinDouble(string line, Sides sides) => line == "═"
        ? (sides & Sides.Vertical) switch { Sides.Vertical => "╪", Sides.Down => "╤", Sides.Up => "╧", _ => line }
        : (sides & Sides.Horizontal) switch { Sides.Horizontal => "╫", Sides.Right => "╟", Sides.Left => "╢", _ => line };

    public static string FlipVertically(string glyph) => Vertical.GetValueOrDefault(glyph, glyph);
    public static string FlipHorizontally(string glyph) => Horizontal.GetValueOrDefault(glyph, glyph);

    /// <summary>The end of an edge that points in the direction of an arrow.</summary>
    public static string Head(Head head, string arrow) => head switch
    {
        Diagrams.Head.Circle => "o",
        Diagrams.Head.Cross => "×",
        Diagrams.Head.FilledDiamond => "◆",
        Diagrams.Head.OpenDiamond => "◇",
        Diagrams.Head.Triangle => arrow switch { "▼" => "▽", "▲" => "△", "◄" => "◁", _ => "▷" },
        _ => arrow,
    };
}
