/// <summary>Completes <c>#</c> with the open issues of the GitHub repository. Needs the <c>gh</c> command.</summary>
public class IssueAutocomplete : IExtension
{
    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.On<SessionStartEvent>((_, ctx) =>
        {
            if (ctx.UI.Terminal is not { } terminal) return Task.CompletedTask;
            var issues = new Lazy<Task<List<AutocompleteItem>>>(async () =>
            {
                var r = await tau.ExecAsync("gh", ["issue", "list", "--limit", "100", "--json", "number,title"], ctx.Cwd, TimeSpan.FromSeconds(10));
                return r.ExitCode != 0 ? [] : [.. JsonNode.Parse(r.Stdout)!.AsArray().Select(i => new AutocompleteItem("#" + i!["number"], "#" + i["number"], (string?)i["title"]))];
            });
            terminal.AddAutocompleteProvider(next => new Issues(next, issues));
            return Task.CompletedTask;
        });
        return Task.CompletedTask;
    }

    sealed class Issues(IAutocompleteProvider next, Lazy<Task<List<AutocompleteItem>>> issues) : IAutocompleteProvider
    {
        public string TriggerCharacters => next.TriggerCharacters;
        public async Task<AutocompleteSuggestions?> GetSuggestionsAsync(EditorText text, bool force, CancellationToken ct)
        {
            var word = text.BeforeCursor.Split(' ')[^1];
            if (!word.StartsWith('#')) return await next.GetSuggestionsAsync(text, force, ct);
            var found = (await issues.Value.WaitAsync(ct)).Where(i => i.Value.StartsWith(word) || i.Description?.Contains(word[1..], StringComparison.OrdinalIgnoreCase) == true).Take(20).ToList();
            return found.Count == 0 ? null : new(found, word);
        }
        public EditorText ApplyCompletion(EditorText text, AutocompleteItem item, string prefix)
        {
            if (!prefix.StartsWith('#')) return next.ApplyCompletion(text, item, prefix);
            var start = text.Column - prefix.Length;
            return text.WithCurrentLine(text.CurrentLine[..start] + item.Value + " " + text.CurrentLine[text.Column..], start + item.Value.Length + 1);
        }
        public bool ShouldTriggerFileCompletion(EditorText text) => next.ShouldTriggerFileCompletion(text);
    }
}
