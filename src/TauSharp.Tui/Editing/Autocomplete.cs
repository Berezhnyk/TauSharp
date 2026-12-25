namespace TauSharp.Tui;

/// <summary>A text with a cursor.</summary>
/// <param name="Lines">The lines. They must not be changed; a change makes a new list.</param>
/// <param name="Column">The number of characters before the cursor in its line.</param>
public sealed record EditorText(IReadOnlyList<string> Lines, int Line, int Column)
{
    public static EditorText Empty { get; } = new([""], 0, 0);

    public string CurrentLine => Line < Lines.Count ? Lines[Line] : "";
    public string BeforeCursor => CurrentLine[..Math.Min(Column, CurrentLine.Length)];

    /// <summary>Replaces the current line and moves the cursor in it.</summary>
    public EditorText WithCurrentLine(string line, int column)
    {
        string[] lines = [.. Lines];
        lines[Line] = line;
        return new(lines, Line, column);
    }
}

/// <summary>Something that can be inserted.</summary>
/// <param name="Trigger">
/// Characters at the start of the value that only opened the list, such as the <c>@</c> of a file search. The editor leaves them out of the
/// text, but still shows them to the provider while the cursor stays in the inserted word, so that completion can go on in a directory.
/// </param>
public sealed record AutocompleteItem(string Value, string Label = "", string? Description = null, string? Trigger = null) : SelectItem(Value, Label, Description);

/// <param name="Prefix">The text before the cursor that an item replaces.</param>
public sealed record AutocompleteSuggestions(IReadOnlyList<AutocompleteItem> Items, string Prefix);

/// <summary>Suggests completions for the text in an <see cref="Editor"/>.</summary>
public interface IAutocompleteProvider
{
    /// <summary>Characters that open the list at the start of a word, besides <c>@</c> and <c>#</c>.</summary>
    string TriggerCharacters => "";

    /// <param name="force">The user pressed Tab, so there should be suggestions where possible.</param>
    Task<AutocompleteSuggestions?> GetSuggestionsAsync(EditorText text, bool force, CancellationToken cancellationToken);

    EditorText ApplyCompletion(EditorText text, AutocompleteItem item, string prefix);

    /// <summary>Whether Tab asks for file names here.</summary>
    bool ShouldTriggerFileCompletion(EditorText text) => true;
}

/// <summary>A command that is typed with a slash at the start of the prompt.</summary>
public sealed record SlashCommand(string Name, string? Description = null, string? ArgumentHint = null)
{
    /// <summary>Completes the text after the command's name.</summary>
    public Func<string, CancellationToken, Task<IReadOnlyList<AutocompleteItem>?>>? CompleteArguments { get; init; }
}

/// <summary>Completes slash commands, their arguments, and file names.</summary>
/// <param name="basePath">The directory that relative paths start from.</param>
/// <param name="search">Searches files for <c>@</c>. By default a simple walk through the directories.</param>
public sealed class CombinedAutocompleteProvider(IReadOnlyList<SlashCommand> commands, string basePath, FileSearch? search = null) : IAutocompleteProvider
{
    private const string PathDelimiters = " \t\"'=";
    private const string SkillPrefix = "skill:";
    private const int MaxSearchResults = 100, MaxSuggestions = 20;

    private readonly FileSearch _search = search ?? FileSearches.Walk;

    public async Task<AutocompleteSuggestions?> GetSuggestionsAsync(EditorText text, bool force, CancellationToken cancellationToken)
    {
        var before = text.BeforeCursor;
        var token = OpenQuote(before) ?? LastToken(before);
        if (token.StartsWith('@'))
        {
            var path = PathPrefix.Parse(token);
            return Suggestions(await SearchFilesAsync(path.Text, path.IsQuoted, cancellationToken).ConfigureAwait(false), token);
        }

        var command = before.TrimStart();
        if (!force && command.StartsWith('/'))
        {
            var space = command.IndexOf(' ');
            if (space < 0) return Suggestions(FindCommands(command[1..]), command);
            if (commands.FirstOrDefault(item => item.Name == command[1..space])?.CompleteArguments is not { } complete) return null;
            var argument = command[(space + 1)..];
            return Suggestions(await complete(argument, cancellationToken).ConfigureAwait(false), argument);
        }

        var isPath = token.Contains('/') || token.StartsWith('.') || token.StartsWith('"') || token.Length == 0 && before.Length > 0 && TokenText.IsSeparator(before[^1]);
        return force || isPath ? Suggestions(ListFiles(token), token) : null;
    }

    private static AutocompleteSuggestions? Suggestions(IReadOnlyList<AutocompleteItem>? items, string prefix) => items is { Count: > 0 } ? new(items, prefix) : null;

    private AutocompleteItem[] FindCommands(string query)
    {
        // The name of a skill counts without its prefix, and with it only when it does not match that way.
        var byName = FuzzyMatcher.Filter(commands, query, command => command.Name.StartsWith(SkillPrefix, StringComparison.Ordinal) ? command.Name[SkillPrefix.Length..] : command.Name);
        var found = byName.ToHashSet(ReferenceEqualityComparer.Instance);
        var byFullName = FuzzyMatcher.Filter([.. commands.Where(command => command.Name.StartsWith(SkillPrefix, StringComparison.Ordinal) && !found.Contains(command))], query, command => command.Name);
        return [.. byName.Concat(byFullName).Select(command =>
        {
            var description = string.Join(" — ", new[] { command.ArgumentHint, command.Description }.Where(part => !string.IsNullOrEmpty(part)));
            return new AutocompleteItem(command.Name, command.Name, description.Length > 0 ? description : null);
        })];
    }

    public EditorText ApplyCompletion(EditorText text, AutocompleteItem item, string prefix)
    {
        var line = text.CurrentLine;
        var before = line[..Math.Max(0, text.Column - prefix.Length)];
        var after = line[text.Column..];
        var value = item.Value;
        var isDirectory = item.Label.EndsWith('/');
        var isQuoted = value.EndsWith('"');
        // The closing quote may already be there.
        if ((prefix.StartsWith('"') || prefix.StartsWith("@\"", StringComparison.Ordinal)) && isQuoted && after.StartsWith('"')) after = after[1..];

        if (prefix.StartsWith('/') && string.IsNullOrWhiteSpace(before) && !prefix.AsSpan(1).Contains('/'))
            return text.WithCurrentLine($"{before}/{value} {after}", before.Length + value.Length + 2);
        // Completion can go on in a directory, so the cursor stays in the quotes and no space follows.
        var suffix = prefix.StartsWith('@') && !isDirectory ? " " : "";
        return text.WithCurrentLine(before + value + suffix + after, before.Length + value.Length + suffix.Length - (isDirectory && isQuoted ? 1 : 0));
    }

    public bool ShouldTriggerFileCompletion(EditorText text)
    {
        var before = text.BeforeCursor.Trim();
        return !before.StartsWith('/') || before.Contains(' ');
    }

    // ---- Paths ----

    private readonly record struct PathPrefix(string Text, bool IsAt, bool IsQuoted)
    {
        public static PathPrefix Parse(string token)
        {
            var isAt = token.StartsWith('@');
            if (isAt) token = token[1..];
            var isQuoted = token.StartsWith('"');
            return new(isQuoted ? token[1..] : token, isAt, isQuoted);
        }

        /// <summary>The text that stands for a path in the prompt.</summary>
        public static string Format(string path, bool isAt, bool isQuoted)
        {
            // The editor drops the @. So "!date" and "/export" must not look like commands without it.
            if (isAt && path.StartsWith('!')) path = "./" + path;
            var needsQuotes = isQuoted || TokenText.HasSeparator(path) || isAt && path.Length > 1 && path[0] == '/' && path.IndexOf('/', 1) < 0;
            return (isAt ? "@" : "") + (needsQuotes ? $"\"{path}\"" : path);
        }
    }

    /// <summary>The text from a quote that is still open, with an @ before it.</summary>
    private static string? OpenQuote(string text)
    {
        if (text.Count(c => c == '"') % 2 == 0) return null;
        var start = text.LastIndexOf('"');
        if (start > 0 && text[start - 1] == '@') start--;
        return TokenText.IsStart(text, start, PathDelimiters) ? text[start..] : null;
    }

    private static string LastToken(string text)
    {
        var start = text.Length;
        while (start > 0 && !PathDelimiters.Contains(text[start - 1]) && !TokenText.IsSeparator(text[start - 1])) start--;
        return TokenText.StripOpeners(text[start..]);
    }

    private string ResolveDirectory(string path)
    {
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[1..].TrimStart('/'));
        return Path.GetFullPath(path, basePath);
    }

    private static string Slashes(string path) => OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;

    /// <summary>The entries of a directory that start with the typed name.</summary>
    private AutocompleteItem[] ListFiles(string token)
    {
        var prefix = PathPrefix.Parse(token);
        var path = Slashes(prefix.Text);
        if (path == "~") path = "~/";
        var split = path.LastIndexOf('/') + 1;
        // "C:" means the current directory on that drive, so a drive needs its slash.
        string directory = path[..split], name = path[split..];
        try
        {
            return [.. new DirectoryInfo(ResolveDirectory(directory)).EnumerateFileSystemInfos()
                .Where(entry => entry.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                .Select(entry => (entry.Name, IsDirectory: Directory.Exists(entry.FullName))) // Follows links
                .OrderByDescending(entry => entry.IsDirectory).ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .Select(entry =>
                {
                    var label = entry.IsDirectory ? entry.Name + "/" : entry.Name;
                    return new AutocompleteItem(PathPrefix.Format(directory + label, prefix.IsAt, prefix.IsQuoted), label, Trigger: prefix.IsAt ? "@" : null);
                })];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return []; }
    }

    /// <summary>Finds files in all directories below a directory.</summary>
    private async Task<IReadOnlyList<AutocompleteItem>> SearchFilesAsync(string typed, bool isQuoted, CancellationToken cancellationToken)
    {
        var query = Slashes(typed);
        string root = basePath, shownRoot = "";
        if (query.LastIndexOf('/') + 1 is > 0 and var split)
        {
            try
            {
                if (ResolveDirectory(query[..split]) is var directory && Directory.Exists(directory)) (root, shownRoot, query) = (directory, query[..split], query[split..]);
            }
            catch (ArgumentException) { } // Not a path
        }

        IEnumerable<FoundFile> found;
        try
        {
            // Entries of the directory itself come first. They could be missing from a search that stops at the maximum.
            var direct = _search(new(root, query, MaxSearchResults, MaxDepth: 1), cancellationToken);
            var all = _search(new(root, query, MaxSearchResults), cancellationToken);
            found = (await direct.ConfigureAwait(false)).Concat(await all.ConfigureAwait(false)).DistinctBy(file => file.Path);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return []; }

        return [.. found.Select(file => (File: file with { Path = Slashes(file.Path).TrimEnd('/') }, Score: query.Length == 0 ? 1 : Score(file, query))).Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score).ThenBy(item => item.File.Path.Count(c => c == '/')).ThenBy(item => item.File.Path.Length)
            .ThenBy(item => item.File.Path, StringComparer.OrdinalIgnoreCase).Take(MaxSuggestions)
            .Select(item =>
            {
                var path = shownRoot + item.File.Path;
                var end = item.File.IsDirectory ? "/" : "";
                return new AutocompleteItem(PathPrefix.Format(path + end, isAt: true, isQuoted), item.File.Path[(item.File.Path.LastIndexOf('/') + 1)..] + end, path, "@");
            })];
    }

    private static int Score(FoundFile file, string query)
    {
        var path = Slashes(file.Path).TrimEnd('/');
        var name = path.AsSpan(path.LastIndexOf('/') + 1);
        const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
        var score = name.Equals(query, ignoreCase) ? 100 : name.StartsWith(query, ignoreCase) ? 80 : name.Contains(query, ignoreCase) ? 50 : path.Contains(query, ignoreCase) ? 30 : 0;
        return score > 0 && file.IsDirectory ? score + 10 : score;
    }
}
