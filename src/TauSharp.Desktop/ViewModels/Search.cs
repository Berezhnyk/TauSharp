namespace TauSharp.Desktop.ViewModels;

/// <summary>Filters the lists that the user searches by typing.</summary>
public static class Search
{
    /// <summary>The items that have every word of the query, the best ones first.</summary>
    public static IEnumerable<T> Find<T>(IEnumerable<T> items, string query, Func<T, (string Title, string? Detail)> text)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return items.Select(i => (Item: i, Rank: Rank(text(i), words))).Where(f => f.Rank is not null).OrderBy(f => f.Rank).Select(f => f.Item);
    }

    /// <summary>How well an item fits, lower is better, or null when a word is missing. "de" means DeepSeek before Claude.</summary>
    private static int? Rank((string Title, string? Detail) item, string[] words)
    {
        var sum = 0;
        foreach (var w in words)
            switch ((Place(item.Title, w), Place(item.Detail, w)))
            {
                case ({ } title, var detail): sum += title < 2 ? title : detail < 2 ? 2 : 3; break;
                case (null, { } detail): sum += detail < 2 ? 2 : 4; break;
                default: return null;
            }
        return sum;
    }

    /// <summary>0 when the text starts with the word, 1 when one of its words does, 2 when it only contains it.</summary>
    private static int? Place(string? text, string word)
    {
        int? place = null;
        for (var at = -1; text is not null && (at = text.IndexOf(word, at + 1, StringComparison.OrdinalIgnoreCase)) >= 0;)
        {
            if (at == 0) return 0;
            if (!char.IsLetterOrDigit(text[at - 1]) || char.IsUpper(text[at]) && char.IsLower(text[at - 1])) return 1;
            place = 2;
        }
        return place;
    }
}
