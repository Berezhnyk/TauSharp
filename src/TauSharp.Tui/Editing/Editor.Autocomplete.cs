namespace TauSharp.Tui;

public partial class Editor
{
    private const string DefaultTriggers = "@#";
    private static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(20); // Searching files for each key would be a waste
    private static readonly SelectListLayout CommandLayout = new() { MinPrimaryColumnWidth = 12, MaxPrimaryColumnWidth = 32 };

    private enum Applied { No, Yes, Stale }

    /// <summary>
    /// The trigger of the last inserted item, which the editor left out of the text, and what was around it. While the cursor stays in the
    /// inserted word, the provider sees the text with the trigger.
    /// </summary>
    private sealed record RemovedTrigger(string Trigger, int Line, int Column, string Before, string Inserted);

    /// <summary>The word that the list was made for. Keys can change it before a new list arrives.</summary>
    private sealed record ListToken(int Line, int Start, string Before, string Text);

    private string _triggers = DefaultTriggers;
    private SelectList? _list;
    private bool _listIsForced;
    private string _prefix = "";
    private ListToken? _token;
    private RemovedTrigger? _removedTrigger;
    private CancellationTokenSource? _request;
    private IDisposable? _delay;

    public IAutocompleteProvider? AutocompleteProvider
    {
        get;
        set
        {
            CancelAutocomplete();
            _removedTrigger = null;
            field = value;
            _triggers = DefaultTriggers + string.Concat((value?.TriggerCharacters ?? "").Where(c => c != '/' && !char.IsWhiteSpace(c) && !DefaultTriggers.Contains(c)).Distinct());
        }
    }

    public bool IsShowingAutocomplete => _list is not null;

    /// <summary>The text as the provider sees it: with the removed trigger, while the cursor is still in its word.</summary>
    private (EditorText Text, RemovedTrigger? Trigger) CompletionView()
    {
        if (_removedTrigger is not { } trigger) return (_text, null);
        var line = _text.CurrentLine;
        if (trigger.Line == _text.Line && _text.Column >= trigger.Column && line.StartsWith(trigger.Before, StringComparison.Ordinal)
            && line[trigger.Column.._text.Column] is var word && word.StartsWith(trigger.Inserted, StringComparison.Ordinal)
            && (word.StartsWith('"') ? word.IndexOf('"', 1) < 0 : !TokenText.HasSeparator(word)))
            return (_text.WithCurrentLine(trigger.Before + trigger.Trigger + line[trigger.Column..], _text.Column + trigger.Trigger.Length), trigger);
        _removedTrigger = null;
        return (_text, null);
    }

    private bool IsInTriggerContext => TokenText.EndsInTrigger(CompletionView().Text.BeforeCursor, _triggers);
    // Commands stand at the start of the prompt.
    private bool IsInSlashCommand(string before) => _text.Line == 0 && before.TrimStart().StartsWith('/');
    private bool IsInSlashCommandName(string before) => IsInSlashCommand(before) && !before.TrimStart().Contains(' ');

    private void CompleteWithTab() => RequestAutocomplete(force: !IsInSlashCommandName(CompletionView().Text.BeforeCursor), isTab: true);

    private void UpdateAutocomplete() => RequestAutocomplete(_listIsForced, isTab: false);

    private void RequestAutocomplete(bool force, bool isTab)
    {
        if (AutocompleteProvider is not { } provider) return;
        var view = CompletionView().Text;
        if (force && !provider.ShouldTriggerFileCompletion(view)) return;
        CancelRequest();
        if (!force && !isTab && IsInTriggerContext) _delay = _tui.Dispatcher.Schedule(SearchDelay, () => _ = AskAsync(provider, force, isTab));
        else _ = AskAsync(provider, force, isTab);
    }

    private async Task AskAsync(IAutocompleteProvider provider, bool force, bool isTab)
    {
        var request = _request = new();
        var text = _text;
        AutocompleteSuggestions? suggestions = null;
        try { suggestions = await provider.GetSuggestionsAsync(CompletionView().Text, force, request.Token); }
        catch (OperationCanceledException) { }
        catch (Exception) when (!System.Diagnostics.Debugger.IsAttached) { } // A provider of an extension must not break typing
        _tui.Dispatcher.Run(() =>
        {
            if (_request != request || request.IsCancellationRequested || _text != text) return;
            _request = null;
            if (suggestions is not { Items.Count: > 0 }) CancelAutocomplete();
            else if (force && isTab && suggestions.Items.Count == 1)
            {
                InsertCompletion(suggestions.Items[0], suggestions.Prefix);
                RaiseChange();
            }
            else ShowList(suggestions, force);
            _tui.RequestRender();
        });
    }

    private void ShowList(AutocompleteSuggestions suggestions, bool force)
    {
        var view = CompletionView().Text;
        var start = Math.Max(0, view.Column - suggestions.Prefix.Length);
        _prefix = suggestions.Prefix;
        _token = new(view.Line, start, view.CurrentLine[..start], view.CurrentLine[start..view.Column]);
        _listIsForced = force;
        _list = new(suggestions.Items, AutocompleteMaxVisible, _theme.SelectList, _prefix.StartsWith('/') ? CommandLayout : null)
        {
            OnSelect = _ => ApplySelectedCompletion(),
        };
        if (_prefix.Length == 0) return;
        var items = suggestions.Items.ToList();
        var best = items.FindIndex(item => item.Value == _prefix);
        if (best < 0) best = items.FindIndex(item => item.Value.StartsWith(_prefix, StringComparison.Ordinal));
        if (best >= 0) _list.SelectedIndex = best;
    }

    private void CancelRequest()
    {
        _delay?.Dispose();
        _delay = null;
        _request?.Cancel();
        _request = null;
    }

    private void CancelAutocomplete()
    {
        CancelRequest();
        _list = null;
        _token = null;
        _prefix = "";
    }

    private Applied ApplySelectedCompletion(bool continues = false)
    {
        if (_list?.SelectedItem is not AutocompleteItem item) return Applied.No;
        var prefix = CurrentPrefix();
        if (prefix is not null) InsertCompletion(item, prefix);
        CancelAutocomplete();
        if (prefix is null) return Applied.Stale;
        if (!continues) RaiseChange(); // Otherwise Enter goes on with the text and reports the change
        return Applied.Yes;
    }

    /// <summary>What an item replaces now. Null when the cursor left the word, or the text before it changed.</summary>
    private string? CurrentPrefix()
    {
        var view = CompletionView().Text;
        if (_token is not { } token || view.Line != token.Line || view.Column < token.Start || !view.CurrentLine.StartsWith(token.Before, StringComparison.Ordinal)) return null;
        var text = view.CurrentLine[token.Start..view.Column];
        return text == token.Text ? _prefix : text;
    }

    private void InsertCompletion(AutocompleteItem item, string prefix)
    {
        if (AutocompleteProvider is not { } provider) return;
        PushUndo();
        _lastEdit = Edit.None;
        var (view, shown) = CompletionView();
        var result = provider.ApplyCompletion(view, item, prefix);
        _removedTrigger = null;
        _text = result;
        ForgetVerticalColumn();

        // The rest maps the provider's text back to the text without triggers. That needs a result with the same text before the prefix.
        var start = view.Column - prefix.Length;
        if (result.Line != view.Line || start < 0 || !result.CurrentLine.StartsWith(view.CurrentLine[..start], StringComparison.Ordinal)) return;
        var line = result.CurrentLine;
        var column = result.Column;
        if (shown is not null && shown.Column < start)
        {
            line = line.Remove(shown.Column, shown.Trigger.Length);
            start -= shown.Trigger.Length;
            column -= shown.Trigger.Length;
        }
        if (item.Trigger is { Length: > 0 } trigger && item.Value.StartsWith(trigger, StringComparison.Ordinal)
            && string.CompareOrdinal(line, start, trigger, 0, trigger.Length) == 0 && column >= start + trigger.Length)
        {
            line = line.Remove(start, trigger.Length);
            column -= trigger.Length;
            // Without the space after a file, so that going back into the name completes it again
            var end = Math.Min(column, start + item.Value.Length - trigger.Length);
            _removedTrigger = new(trigger, result.Line, start, line[..start], line[start..end]);
        }
        _text = result.WithCurrentLine(line, column);
    }
}
