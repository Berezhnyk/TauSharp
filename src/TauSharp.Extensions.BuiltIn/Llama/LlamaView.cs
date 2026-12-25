using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TauSharp.Extensibility;
using TauSharp.Tui;

namespace TauSharp.Extensions.BuiltIn.Llama;

/// <summary>What the user picked in the model list: a model, or a download when <paramref name="Model"/> is null.</summary>
sealed record ManagerAction(LlamaModel? Model);

/// <summary>The dialogs of <c>/llama</c>, all shown in one component so that the screen does not flicker between them.</summary>
sealed class LlamaView(ITheme theme, Action requestRender) : IFocusable
{
    readonly Lock _lock = new();
    readonly Dictionary<string, IReadOnlyList<HubModel>> _searchCache = [];
    (string Title, IComponent Body, string? Footer) _content = ("llama.cpp models", new TextBlock(theme.Fg("muted", "Loading…")), null);
    Func<KeyEvent, bool>? _input;
    IFocusable? _focus;
    Action? _stop;

    public bool Focused { get; set { field = value; if (_focus is { } f) f.Focused = value; } }

    void Show(string title, IComponent body, string? footer = null, Func<KeyEvent, bool>? input = null, IFocusable? focus = null, Action? stop = null)
    {
        lock (_lock)
        {
            if (_focus is not null) _focus.Focused = false;
            (_content, _input, _focus, _stop) = ((title, body, footer), input, focus, stop);
            if (focus is not null) focus.Focused = Focused;
        }
        requestRender();
    }

    public IReadOnlyList<string> Render(int width)
    {
        (string Title, IComponent Body, string? Footer) c;
        lock (_lock) c = _content;
        var border = theme.Fg("accent", new string('─', Math.Max(1, width)));
        List<string> lines = [border, .. c.Title.Split('\n').SelectMany(l => new TextBlock(theme.Fg("accent", theme.Bold(l)), 1).Render(width)), .. c.Body.Render(width)];
        if (c.Footer is not null) lines.AddRange(["", .. new TextBlock(theme.Fg("dim", c.Footer), 1).Render(width)]);
        lines.Add(border);
        return lines.Select(l => TextLines.Truncate(l, width)).ToList();
    }

    public bool HandleKey(KeyEvent key)
    {
        if (key.Phase == KeyPhase.Release) return false;
        Action? stop; Func<KeyEvent, bool>? input;
        lock (_lock) (stop, input) = (_stop, _input);
        if (stop is not null && Keys.IsCancel(key)) { stop(); return true; }
        var used = input?.Invoke(key) ?? false;
        requestRender();
        return used;
    }

    async Task<int?> Pick(string title, string? note, IReadOnlyList<(string Label, string Description)> items, string footer)
    {
        var picked = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var list = new PickList(theme, items, i => picked.TrySetResult(i));
        Show(title, new Stack(note is null ? new TextBlock("") : new TextBlock(theme.Fg("dim", note) + "\n", 1), list), footer, list.HandleKey);
        return await picked.Task;
    }

    /// <summary>Null when the user closes the list.</summary>
    public async Task<ManagerAction?> ShowModelsAsync(string serverUrl, IReadOnlyList<LlamaModel> models)
    {
        var entries = CatalogEntry.Sorted(CatalogEntry.Classify(models));
        var items = entries.Select(e => (e.Model.Id, Describe(e))).Append(("Download model…", "Hugging Face owner/repository[:quant]")).ToList();
        return await Pick("llama.cpp models", serverUrl, items, "enter load/unload/download • esc close") is { } i ? new(i < entries.Count ? entries[i].Model : null) : null;
    }

    static string Describe(CatalogEntry e)
    {
        var details = new List<string>();
        if (e.Label is { } label) details.Add(label);
        if (e.Model.IsLoaded) details.Add("loaded"); else if (e.Model.Status != "unloaded") details.Add(e.Model.Status);
        if (e.Model.IsLoaded && (e.Model.RuntimeContext ?? e.Model.TrainedContext ?? e.Model.ContextArgument()) is > 0 and var c) details.Add($"{(c >= 1000 ? $"{Math.Round(c / 1000.0, MidpointRounding.AwayFromZero)}k" : c)} context");
        return string.Join(" · ", details);
    }

    public Task<int?> SelectAsync(string title, params IReadOnlyList<string> options) => Pick(title, null, options.Select(o => (o, "")).ToList(), "enter select • esc cancel");
    public async Task<bool> ConfirmAsync(string title, string message) => await SelectAsync($"{title}\n{message}", "Yes", "No") == 0;
    public async Task<bool> RetryAsync(string serverUrl, string message) => await SelectAsync($"llama.cpp unavailable\n{serverUrl}\n\n{message}", "Retry", "Close") == 0;
    public void ShowStatus(string title, string message) => Show(title, new TextBlock("\n" + theme.Fg("muted", message), 1));

    /// <summary>Searches Hugging Face as the user types. Null when the user goes back.</summary>
    public async Task<string?> SearchModelsAsync(Func<string, CancellationToken, Task<IReadOnlyList<HubModel>>> search)
    {
        using var component = new ModelSearch(theme, search, _searchCache, requestRender);
        Show("Download model", new Stack(new TextBlock(""), component), "enter select • esc back", component.HandleKey, component);
        return await component.Result;
    }

    /// <summary>Runs a cancellable operation behind a progress bar. Escape asks before stopping. False when it was stopped.</summary>
    public async Task<(bool Completed, T? Value)> RunWithProgressAsync<T>(string title, string model, string stopTitle, Func<Action<LlamaProgress>, CancellationToken, Task<T>> run, Func<Task> cancel)
    {
        using var source = new CancellationTokenSource();
        var state = new LlamaProgress("Starting…");
        var visible = false;
        TaskCompletionSource stopped = new();
        void Draw() { if (Volatile.Read(ref visible)) Show(title, ProgressBody(model, Volatile.Read(ref state)), "esc stop", stop: () => stopped.TrySetResult()); }
        var work = run(p => { Volatile.Write(ref state, p with { Ratio = p.Ratio ?? state.Ratio, Detail = p.Detail ?? state.Detail }); Draw(); }, source.Token);
        while (!work.IsCompleted)
        {
            stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref visible, true);
            Draw();
            if (await Task.WhenAny(work, stopped.Task) == work) break;
            Volatile.Write(ref visible, false);
            if (!await ConfirmAsync(stopTitle, model) || work.IsCompleted) continue;
            try { await cancel(); }
            finally { await source.CancelAsync(); }
            try { await work; } catch (Exception) { /* stopped on request */ }
            return (false, default);
        }
        Volatile.Write(ref visible, false);
        return (true, await work);
    }

    TextBlock ProgressBody(string model, LlamaProgress p)
    {
        const int cells = 40;
        var lines = new List<string> { model, "", theme.Fg("muted", p.Message) };
        if (p.Ratio is { } ratio)
        {
            var filled = (int)Math.Round(Math.Clamp(ratio, 0, 1) * cells);
            lines.Add(theme.Fg("accent", $"{new string('█', filled)}{new string('─', cells - filled)} {Math.Round(ratio * 100)}%"));
        }
        if (p.Detail is { } detail) lines.Add(theme.Fg("dim", detail));
        return new(string.Join("\n", lines), 1);
    }
}

static class Keys
{
    public static bool IsCancel(KeyEvent key) => key.Key is "escape" or "esc" or "ctrl+c";

    /// <summary>The new selection when the key moves it; up and down wrap around, pages do not.</summary>
    public static int? Move(KeyEvent key, int index, int count, int page) => count == 0 ? null : key.Key switch
    {
        "up" => index == 0 ? count - 1 : index - 1,
        "down" => index == count - 1 ? 0 : index + 1,
        "pageUp" => Math.Max(0, index - page),
        "pageDown" => Math.Min(count - 1, index + page),
        _ => null,
    };

    /// <summary>The first row of a window of <paramref name="page"/> rows around the selection.</summary>
    public static int WindowStart(int index, int count, int page) => Math.Max(0, Math.Min(index - page / 2, count - page));
}

/// <summary>A list with descriptions in a second column. Reports null when cancelled.</summary>
sealed class PickList(ITheme theme, IReadOnlyList<(string Label, string Description)> items, Action<int?> done) : IComponent
{
    const int Page = 12;
    int _index;

    public bool HandleKey(KeyEvent key)
    {
        if (Keys.Move(key, _index, items.Count, Page) is { } next) _index = next;
        else if (key.Key == "enter") done(_index);
        else if (Keys.IsCancel(key)) done(null);
        else return false;
        return true;
    }

    public IReadOnlyList<string> Render(int width)
    {
        var column = Math.Clamp(items.Max(i => TextLines.Width(i.Label)) + 2, 36, 56);
        var start = Keys.WindowStart(_index, items.Count, Page);
        var lines = new List<string>();
        for (var i = start; i < Math.Min(start + Page, items.Count); i++)
        {
            var (label, description) = items[i];
            var prefix = i == _index ? "→ " : "  ";
            var line = description.Length == 0 ? prefix + label : prefix + TextLines.Truncate(label, column - 2) + new string(' ', Math.Max(2, column - TextLines.Width(label)));
            lines.Add(TextLines.Truncate(i == _index ? theme.Fg("accent", line + description) : line + theme.Fg("muted", description), width));
        }
        if (items.Count > Page) lines.Add(theme.Fg("dim", $"  ({_index + 1}/{items.Count})"));
        return lines;
    }
}

/// <summary>A search field with live results. A typed <c>owner/repository[:quant]</c> can be confirmed without a result.</summary>
sealed partial class ModelSearch(ITheme theme, Func<string, CancellationToken, Task<IReadOnlyList<HubModel>>> search, Dictionary<string, IReadOnlyList<HubModel>> cache, Action requestRender) : IFocusable, IDisposable
{
    const int Page = 10;
    const string Searching = "Searching Hugging Face…", TooShort = "Type at least 2 characters", Nothing = "No GGUF models found";
    static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(500);

    [GeneratedRegex(@"^[^/\s]+/[^:\s]+(?::[^\s:]+)?$")] private static partial Regex Exact();

    readonly Lock _lock = new();
    readonly TaskCompletionSource<string?> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly LineInput _input = new();
    IReadOnlyList<HubModel> _results = [], _shown = [];
    int _index;
    // Whether the user moved the selection since the query last changed.
    bool _moved;
    string _query = "", _status = TooShort;
    CancellationTokenSource? _request;

    public Task<string?> Result => _done.Task;
    public bool Focused { get => _input.Focused; set => _input.Focused = value; }

    public bool HandleKey(KeyEvent key)
    {
        lock (_lock)
        {
            if (Keys.IsCancel(key)) { _done.TrySetResult(null); return true; }
            if (key.Key is "up" or "down" or "pageUp" or "pageDown")
            {
                if (Keys.Move(key, _index, _shown.Count, Page) is { } next) { _index = next; _moved = true; }
                return true;
            }
            if (key.Key == "enter")
            {
                // A typed repository wins only until the user moves the selection to a result.
                var selected = !_moved && Exact().IsMatch(_query) ? _query : _shown.ElementAtOrDefault(_index)?.Id;
                if (selected is not null) _done.TrySetResult(selected);
                return true;
            }
            if (!_input.HandleKey(key)) return false;
            if (_input.Value.Trim() is var query && query == _query) return true;
            _query = query;
            _moved = false;
            Schedule();
            return true;
        }
    }

    void Schedule()
    {
        _request?.Cancel();
        _request = null;
        if (_query.Length < 2) _status = TooShort;
        else if (cache.TryGetValue(_query.ToLowerInvariant(), out var known)) { _results = known; _status = known.Count == 0 ? Nothing : ""; }
        else
        {
            _status = Searching;
            _request = new();
            _ = SearchAsync(_query, _request.Token);
        }
        Filter(null);
    }

    async Task SearchAsync(string query, CancellationToken ct)
    {
        IReadOnlyList<HubModel> results = [];
        string? error = null;
        try
        {
            await Task.Delay(Debounce, ct);
            results = await search(query, ct);
        }
        catch (Exception e) { error = e.Message; }
        lock (_lock)
        {
            if (error is null) cache[query.ToLowerInvariant()] = results;
            if (ct.IsCancellationRequested || _query != query) return;
            // Keep the row the user browsed to while the search was running; otherwise show the best match.
            var selected = _moved ? _shown.ElementAtOrDefault(_index)?.Id : null;
            if (error is null) _index = 0;
            _results = results;
            _status = error ?? (results.Count == 0 ? Nothing : "");
            Filter(selected);
        }
        requestRender();
    }

    void Filter(string? preferred)
    {
        var words = _query.Split([' ', '/'], StringSplitOptions.RemoveEmptyEntries);
        _shown = _results.Where(m => words.All(w => IsSubsequence(w, m.Id))).ToList();
        var index = preferred is null ? -1 : _shown.Select(m => m.Id).ToList().IndexOf(preferred);
        _index = index >= 0 ? index : Math.Min(_index, Math.Max(0, _shown.Count - 1));
    }

    static bool IsSubsequence(string word, string text)
    {
        var at = 0;
        foreach (var c in text) if (at < word.Length && char.ToLowerInvariant(c) == char.ToLowerInvariant(word[at])) at++;
        return at == word.Length;
    }

    static string Compact(long n)
    {
        string Scale(double by, double whole, string unit) => (n / by).ToString(n >= whole ? "F0" : "F1", CultureInfo.InvariantCulture) + unit;
        return n >= 1_000_000 ? Scale(1e6, 1e7, "M") : n >= 1000 ? Scale(1e3, 1e5, "k") : n.ToString(CultureInfo.InvariantCulture);
    }

    public IReadOnlyList<string> Render(int width)
    {
        lock (_lock)
        {
            List<string> lines = [" " + theme.Fg("dim", "Model name or owner/repository[:quant]"), .. _input.Render(width), ""];
            var start = Keys.WindowStart(_index, _shown.Count, Page);
            for (var i = start; i < Math.Min(start + Page, _shown.Count); i++)
            {
                var details = $"  {Compact(_shown[i].Downloads)} downloads";
                lines.Add(i == _index ? theme.Fg("accent", $"→ {_shown[i].Id}{details}") : $"  {_shown[i].Id}{theme.Fg("muted", details)}");
            }
            if (_shown.Count > Page) lines.Add(theme.Fg("dim", $"  ({_index + 1}/{_shown.Count})"));
            if (_shown.Count == 0 || _status == Searching) lines.Add(theme.Fg("dim", "  " + _status));
            return lines;
        }
    }

    public void Dispose() { lock (_lock) { _request?.Cancel(); _done.TrySetResult(null); } }
}

/// <summary>A one-line text field.</summary>
sealed class LineInput : IFocusable
{
    readonly StringBuilder _text = new();
    int _cursor;
    public bool Focused { get; set; }
    public string Value => _text.ToString();

    // Positions between user-perceived characters.
    int Previous() { var at = 0; foreach (var i in StringInfo.ParseCombiningCharacters(Value)) if (i < _cursor) at = i; return at; }
    int Next() => _cursor < _text.Length ? _cursor + StringInfo.GetNextTextElementLength(Value.AsSpan(_cursor)) : _cursor;
    void Delete(int from, int to) { _text.Remove(from, to - from); _cursor = from; }

    public bool HandleKey(KeyEvent key)
    {
        switch (key.Key)
        {
            case "left" or "ctrl+b": _cursor = Previous(); return true;
            case "right" or "ctrl+f": _cursor = Next(); return true;
            case "home" or "ctrl+a": _cursor = 0; return true;
            case "end" or "ctrl+e": _cursor = _text.Length; return true;
            case "backspace": Delete(Previous(), _cursor); return true;
            case "delete": Delete(_cursor, Next()); return true;
            case "ctrl+u": Delete(0, _cursor); return true;
            case "ctrl+k": Delete(_cursor, _text.Length); return true;
            case "ctrl+w" or "alt+backspace":
                var start = _cursor;
                while (start > 0 && char.IsWhiteSpace(_text[start - 1])) start--;
                while (start > 0 && !char.IsWhiteSpace(_text[start - 1])) start--;
                Delete(start, _cursor);
                return true;
        }
        if (key.Text is null) return false;
        var text = string.Concat(key.Text.Where(c => !char.IsControl(c)));
        _text.Insert(_cursor, text);
        _cursor += text.Length;
        return text.Length > 0;
    }

    public IReadOnlyList<string> Render(int width)
    {
        // Scrolls so that the cursor stays visible.
        var before = Value[.._cursor];
        while (TextLines.Width(before) > Math.Max(0, width - 4)) before = before[StringInfo.GetNextTextElementLength(before)..];
        var at = _cursor < _text.Length ? Value[_cursor..Next()] : " ";
        var rest = _cursor < _text.Length ? Value[Next()..] : "";
        return [TextLines.Truncate($"> {before}{(Focused ? $"\e[7m{at}\e[27m" : at)}{rest}", width)];
    }
}
