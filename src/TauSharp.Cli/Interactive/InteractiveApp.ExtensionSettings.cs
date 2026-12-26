using TauSharp.CodingAgent;
using TauSharp.Extensibility;
using TauSharp.Tui;

namespace TauSharp.Cli.Interactive;

sealed partial class InteractiveApp
{
    /// <summary>The settings page of an extension: a list of its fields, until the user leaves it.</summary>
    async Task ExtensionSettingsAsync(RegisteredSettings source)
    {
        string? selected = null, note = null;
        while (true)
        {
            IReadOnlyList<SettingsField> fields;
            try { fields = await Task.Run(source.Read); }
            catch (Exception e) { Error($"{source.Page.Title} could not show its settings. {e.Message}"); return; }
            var title = string.Join('\n', new[] { source.Page.Title, source.Page.Description is { } d ? _look.Muted(d) : null, note }.OfType<string>());
            var width = fields.Count == 0 ? 0 : fields.Max(f => AnsiText.VisibleWidth(f.Title));
            // The value stands right after the title, because the description can be long.
            var choices = fields.Select(f => new Choice(f.Id, f.Title.PadRight(f.Title.Length + width - AnsiText.VisibleWidth(f.Title)) + "  " + Value(f), f.Description)).ToList();
            if (await ShowAsync<Choice>(done => Dialogs.Pick(_look, title, choices, done, selected, false, check: false)) is not { } picked) return;
            var field = fields.First(f => f.Id == picked.Id);
            (selected, note) = (field.Id, null);
            try { note = await ChangeAsync(field) is { } done ? _look.Fg("success", done) : null; }
            catch (Exception e) { note = _look.Fg("error", e.Message); }
        }

        static string Value(SettingsField field) => field switch
        {
            ToggleField f => f.Value ? "on" : "off",
            ChoiceField f => f.Options.FirstOrDefault(o => o.Value == f.Value)?.Label ?? f.Value,
            TextField f => f.Value is { Length: > 0 } v ? v : f.Placeholder is { } p ? $"({p})" : "not set",
            SecretField f => f.IsSet ? "saved" : "not set",
            ListField f => f.Value.Count == 0 ? "none" : string.Join(", ", f.Value),
            ButtonField f => $"[{f.Button}]",
            _ => "",
        };
    }

    /// <summary>Asks for the new value and saves it. Returns what to tell the user.</summary>
    async Task<string?> ChangeAsync(SettingsField field)
    {
        var ct = CancellationToken.None;
        switch (field)
        {
            case ToggleField f: await Task.Run(() => f.Save(!f.Value, ct)); break;
            case ChoiceField f:
                if (await PickAsync(f.Title, [.. f.Options.Select(o => new Choice(o.Value, o.Label))], f.Value) is { } choice && choice.Id != f.Value) await Task.Run(() => f.Save(choice.Id, ct));
                break;
            case TextField f:
                if (await AskAsync(Heading(f), f.Value, f.Placeholder) is { } text && text.Trim() != (f.Value ?? "")) await Task.Run(() => f.Save(text.Trim(), ct));
                break;
            case SecretField f:
                if (f.IsSet && await PickAsync(f.Title, [new("replace", "Replace"), new("remove", "Remove")]) is var what && what?.Id != "replace")
                {
                    if (what is not null) await Task.Run(() => f.Save(null, ct));
                    break;
                }
                if ((await AskAsync(Heading(f), secret: true))?.Trim() is { Length: > 0 } secret) await Task.Run(() => f.Save(secret, ct));
                break;
            case ListField f:
                var old = string.Join('\n', f.Value);
                if (await ShowAsync<string>(done => Dialogs.Editor(_look, _tui, Heading(f) + "\n" + _look.Muted("One per line"), old, EditExternallyAsync, done)) is { } lines && lines != old)
                    await Task.Run(() => f.Save(lines.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), ct));
                break;
            case ButtonField f: return await Task.Run(() => f.Run(ct));
        }
        return null;

        string Heading(SettingsField f) => f.Description is { } d ? f.Title + "\n" + _look.Muted(d) : f.Title;
    }
}
