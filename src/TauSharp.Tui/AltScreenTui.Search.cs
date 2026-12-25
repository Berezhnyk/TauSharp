using System.Text;

namespace TauSharp.Tui;

public sealed partial class AltScreenTui
{
    private enum SearchMove { Stay, NearestToAnchor, Next, Previous }

    private sealed class ActiveSearch(SearchBox box)
    {
        public SearchBox Box => box;
        public TranscriptSearch Index { get; } = new();
        public OverlayHandle? Overlay { get; set; }
        public string Query { get; set; } = "";
        public IReadOnlyList<SearchMatch> Matches { get; set; } = [];
        public int Selected { get; set; } = -1;
        public SearchMatch? SelectedMatch { get; set; }
        /// <summary>A new query selects the first match from this row on.</summary>
        public int AnchorRow { get; set; }
        public SearchMove Move { get; set; }

        public void Select(int index)
        {
            Selected = index;
            SelectedMatch = index >= 0 ? Matches[index] : null;
            Move = SearchMove.Stay;
            (box.ResultIndex, box.ResultCount) = (index, Matches.Count);
        }
    }

    private ActiveSearch? _search;

    public bool IsSearching => _search is not null;

    /// <summary>Opens or closes the search box.</summary>
    public void ToggleSearch()
    {
        if (_search is not null) { CloseSearch(); return; }
        var box = new SearchBox(SetSearchQuery, _options.SearchButtonStyle);
        _search = new(box) { AnchorRow = PrimaryView.ScrollTop, Move = SearchMove.NearestToAnchor };
        _search.Overlay = ShowOverlay(box, new() { Anchor = OverlayAnchor.TopRight, Width = "40%", MinWidth = 32, Margin = 1 });
    }

    private void CloseSearch()
    {
        if (_search is not { } search) return;
        _search = null;
        search.Overlay?.Hide();
        RequestRender();
    }

    private void SetSearchQuery(string query)
    {
        if (_search is not { } search || query == search.Query) return;
        search.AnchorRow = search.SelectedMatch?.FirstRow ?? PrimaryView.ScrollTop;
        search.Query = query;
        search.Move = SearchMove.NearestToAnchor;
        RequestRender();
    }

    private void NavigateSearch(int direction)
    {
        if (_search is not { Query.Length: > 0 } search) return;
        search.Move = direction < 0 ? SearchMove.Previous : SearchMove.Next;
        RequestRender();
    }

    /// <summary>Updates the matches and scrolls to the selected one. Returns true when that moved the view.</summary>
    private bool RefreshSearch(LayoutFrame layout)
    {
        if (_search is not { } search) return false;
        var view = layout.PrimaryScrollView ?? _implicitScrollView;
        if (layout.Find(view) is not { } box || string.IsNullOrWhiteSpace(search.Query))
        {
            search.Matches = [];
            search.Select(-1);
            return false;
        }

        var (matches, changed) = search.Index.Search(box.Content, search.Query);
        search.Matches = matches;
        if (!changed && search.Move == SearchMove.Stay) return false;
        var count = matches.Count;
        var current = !changed ? search.Selected : search.SelectedMatch is null ? -1 : IndexOf(matches, search.SelectedMatch);
        if (current < 0) current = Math.Min(search.Selected, count - 1);
        var reveal = search.Move != SearchMove.Stay;
        search.Select(count == 0 ? -1 : search.Move switch
        {
            SearchMove.NearestToAnchor => FirstFrom(matches, match => match.FirstRow >= search.AnchorRow) is var index && index < count ? index : 0,
            SearchMove.Next => (current + 1) % count,
            SearchMove.Previous => current < 0 ? count - 1 : (current - 1 + count) % count,
            _ => Math.Max(0, current),
        });
        if (!reveal || search.SelectedMatch is not { } selected || view.ViewportHeight <= 0) return false;
        var top = view.ScrollTop;
        // Stop following the end, so that new output does not move the match away.
        view.ScrollTo(selected.FirstRow < top || selected.LastRow >= top + view.ViewportHeight ? selected.FirstRow - view.ViewportHeight / 3 : top, disableFollow: true);
        return view.ScrollTop != top;
    }

    private static int IndexOf(IReadOnlyList<SearchMatch> matches, SearchMatch match)
    {
        for (var i = 0; i < matches.Count; i++)
            if (matches[i].IsAt(match)) return i;
        return -1;
    }

    /// <summary>The first match that fulfills a condition which all later matches fulfill too.</summary>
    private static int FirstFrom(IReadOnlyList<SearchMatch> matches, Func<SearchMatch, bool> condition)
    {
        int low = 0, high = matches.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (condition(matches[middle])) high = middle;
            else low = middle + 1;
        }
        return low;
    }

    private void DrawSearchMatches(string[] screen, LayoutFrame layout, int width)
    {
        if (_search is not { Selected: >= 0 } search) return;
        var view = layout.PrimaryScrollView ?? _implicitScrollView;
        if (layout.Find(view) is not { } box) return;
        var offset = box.Rect.Y - view.ScrollTop;
        int minRow = Math.Max(0, box.Clip.Y), maxRow = Math.Min(screen.Length, box.Clip.Bottom);
        var minColumn = Math.Max(0, box.Clip.X);
        var maxColumn = Math.Min(Math.Min(width, box.Clip.Right), ScrollbarGeometry.Of(box)?.Column ?? int.MaxValue);
        var first = FirstFrom(search.Matches, match => match.LastRow + offset >= minRow);
        // From right to left, so that cutting a line does not repeat the styles of the matches before.
        for (var i = FirstFrom(search.Matches, match => match.FirstRow + offset >= maxRow) - 1; i >= first; i--)
        {
            var style = i == search.Selected ? _options.SearchCurrentMatchStyle : _options.SearchMatchStyle;
            foreach (var segment in search.Matches[i].Segments)
            {
                var row = segment.Row + offset;
                if (row < minRow || row >= maxRow || TerminalImages.IsImageLine(screen[row])) continue;
                screen[row] = StyleCells(screen[row], Math.Max(minColumn, box.Rect.X + segment.Start), Math.Min(maxColumn, box.Rect.X + segment.End), text => StyleText(text, style));
            }
        }
    }

    /// <summary>Changes some cells of a line. Styles have no width, so other cells keep their columns.</summary>
    private static string StyleCells(string line, int start, int end, Func<string, string> style)
    {
        var width = AnsiText.VisibleWidth(line);
        end = Math.Min(end, width);
        if (end <= start) return line;
        return AnsiText.Slice(line, 0, start, strict: true) + style(AnsiText.Slice(line, start, end - start, strict: true)) + AnsiText.Slice(line, end, width - end, strict: true);
    }

    /// <summary>Applies a style to the text between escape sequences.</summary>
    private static string StyleText(string text, Func<string, string> style)
    {
        var result = new StringBuilder();
        var plainStart = 0;
        for (var i = 0; i < text.Length;)
        {
            var length = AnsiText.SequenceLength(text, i);
            if (length == 0) { i++; continue; }
            if (i > plainStart) result.Append(style(text[plainStart..i]));
            result.Append(text, i, length);
            plainStart = i += length;
        }
        if (plainStart < text.Length) result.Append(style(text[plainStart..]));
        return result.ToString();
    }
}
