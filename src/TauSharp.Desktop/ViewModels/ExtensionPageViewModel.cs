using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.CodingAgent;
using TauSharp.Desktop.Hosting;
using TauSharp.Extensibility;

namespace TauSharp.Desktop.ViewModels;

/// <summary>The page that an extension adds to the settings. The extension describes the fields, and the app draws them.</summary>
public sealed partial class ExtensionPageViewModel(IHarness harness, RegisteredSettings source) : ObservableObject
{
    /// <summary>One change after the other, because extensions read and write their own files.</summary>
    private readonly SemaphoreSlim _turn = new(1, 1);
    private int _waiting;

    public string Extension => Source.Extension;
    /// <summary>The extension that is loaded now. It can be a newer one than when the page was first shown.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title), nameof(Description))] public partial RegisteredSettings Source { get; set; } = source;
    public string Title => Source.Page.Title;
    public string? Description => Source.Page.Description;
    [ObservableProperty] public partial bool IsCurrent { get; set; }
    /// <summary>Why the page could not be read.</summary>
    [ObservableProperty] public partial string? Error { get; set; }
    public ObservableCollection<FieldRow> Rows { get; } = [];
    /// <summary>The rows are up to date. What had the keyboard may be gone.</summary>
    public event Action? Loaded;

    /// <summary>Opens the page anew, without the messages from last time.</summary>
    public Task ShowAsync()
    {
        foreach (var r in Rows) r.Clear();
        return RunAsync(null, null);
    }

    /// <summary>Lets the extension do something for a row, if any, and then reads the fields again.</summary>
    internal async Task RunAsync(FieldRow? row, Func<Task<string?>>? work)
    {
        _waiting++;
        await _turn.WaitAsync();
        try
        {
            if (row is not null && work is not null)
                try { row.Clear(); row.Message = await Task.Run(work); row.Done(true); }
                catch (Exception e) { harness.Log.Write(LogKind.Notice, e, $"Settings of {Title}"); (row.IsFailed, row.Message) = (true, e.Message); row.Done(false); }
            try
            {
                var fields = await Task.Run(Source.Read);
                Error = null;
                // The next change is already on the screen, so what is stored now would undo it there for a moment.
                // Its field still has to be the new one, because an extension can save the other settings along with it.
                if (_waiting > 1) { foreach (var r in Rows) if (fields.FirstOrDefault(r.IsFor) is { } field) r.Renew(field); return; }
                Update(fields);
            }
            catch (Exception e) { harness.Log.Write(LogKind.Notice, e, $"Settings of {Title}"); Error = e.Message; Rows.Clear(); }
        }
        finally { _waiting--; _turn.Release(); }
        Loaded?.Invoke();
    }

    /// <summary>Keeps the rows that are still there, so that the page does not move and the keyboard stays where it is.</summary>
    private void Update(IReadOnlyList<SettingsField> fields)
    {
        for (var i = 0; i < fields.Count; i++)
        {
            var at = i;
            while (at < Rows.Count && !Rows[at].IsFor(fields[i])) at++;
            if (at == Rows.Count) { Rows.Insert(i, FieldRow.For(this, fields[i])); continue; }
            // Rows in between are gone or come later. Moving this one would take the keyboard from it.
            for (; at > i; at--) Rows.RemoveAt(i);
            Rows[i].Show(fields[i]);
        }
        while (Rows.Count > fields.Count) Rows.RemoveAt(fields.Count);
    }
}

/// <summary>One field on the page of an extension.</summary>
public abstract partial class FieldRow : ObservableObject
{
    private readonly ExtensionPageViewModel _page;

    protected FieldRow(ExtensionPageViewModel page, SettingsField field) => (_page, Field) = (page, field);

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title), nameof(Note))] public partial SettingsField Field { get; private set; }
    public string Title => Field.Title;
    /// <summary>The last result. It takes the place of the description, so that the rows below stay where they are.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Note))] public partial string? Message { get; set; }
    [ObservableProperty] public partial bool IsFailed { get; set; }
    public string? Note => Message ?? Field.Description;
    /// <summary>True while a value is taken over from the extension, which is not a change by the user.</summary>
    protected bool IsReading { get; private set; }

    public static FieldRow For(ExtensionPageViewModel page, SettingsField field)
    {
        FieldRow row = field switch
        {
            ToggleField f => new ToggleRow(page, f),
            ChoiceField f => new ChoiceRow(page, f),
            TextField f => new TextRow(page, f),
            SecretField f => new SecretRow(page, f),
            ListField f => new ListRow(page, f),
            ButtonField f => new ButtonRow(page, f),
            _ => throw new NotSupportedException($"This version of TauSharp has no field of the type {field.GetType().Name}."),
        };
        row.Show(field);
        return row;
    }

    public void Show(SettingsField field)
    {
        IsReading = true;
        try { Read(field); Field = field; } finally { IsReading = false; }
    }

    public bool IsFor(SettingsField field) => Field.Id == field.Id && Field.GetType() == field.GetType();
    /// <summary>Takes the field without its value.</summary>
    public void Renew(SettingsField field) => Field = field;

    public void Clear() => (Message, IsFailed) = (null, false);
    protected abstract void Read(SettingsField field);
    /// <summary>What the user entered was saved, or not.</summary>
    internal virtual void Done(bool ok) { }
    protected Task SaveAsync(Func<Task> save) => RunAsync(async () => { await save(); return null; });
    protected Task RunAsync(Func<Task<string?>> work) => _page.RunAsync(this, work);
}

public sealed partial class ToggleRow(ExtensionPageViewModel page, ToggleField field) : FieldRow(page, field)
{
    [ObservableProperty] public partial bool IsOn { get; set; }
    partial void OnIsOnChanged(bool value) { if (!IsReading) _ = SaveAsync(() => ((ToggleField)Field).Save(value, CancellationToken.None)); }
    protected override void Read(SettingsField field) => IsOn = ((ToggleField)field).Value;
}

public sealed partial class ChoiceRow(ExtensionPageViewModel page, ChoiceField field) : FieldRow(page, field)
{
    [ObservableProperty] public partial IReadOnlyList<Choice> Options { get; private set; } = [];
    [ObservableProperty] public partial Choice? Selected { get; set; }
    // The list has no selection for a moment when its items change.
    partial void OnSelectedChanged(Choice? value) { if (!IsReading && value is not null) _ = SaveAsync(() => ((ChoiceField)Field).Save(value.Value, CancellationToken.None)); }
    protected override void Read(SettingsField field)
    {
        var f = (ChoiceField)field;
        var options = f.Options.Select(o => new Choice(o.Label, o.Value)).ToList();
        if (!options.SequenceEqual(Options)) Options = options;
        Selected = Options.FirstOrDefault(o => o.Value == f.Value);
    }
}

/// <summary>A field that the user writes in. It is saved with Enter or on the way to another field, and Esc takes the change back.</summary>
public abstract partial class DraftRow(ExtensionPageViewModel page, SettingsField field) : FieldRow(page, field)
{
    private string _stored = "";
    private string? _saving;
    [ObservableProperty] public partial string Draft { get; set; } = "";
    [ObservableProperty] public partial string? Placeholder { get; private set; }
    public bool IsChanged => Draft != _stored;

    [RelayCommand]
    public void Commit()
    {
        // Enter and then leaving the box is one change.
        if (!IsChanged || _saving == Draft) return;
        var text = _saving = Draft;
        _ = SaveAsync(() => StoreAsync(text));
    }

    public void Revert() { Draft = _stored; Clear(); }

    internal override void Done(bool ok)
    {
        // Something that did not work stays in the box, to be corrected.
        if (ok && Draft == _saving) _stored = Draft;
        _saving = null;
    }

    protected override void Read(SettingsField field)
    {
        var (value, placeholder) = Value(field);
        var changed = IsChanged;
        _stored = value;
        if (!changed) Draft = value;
        Placeholder = placeholder;
    }

    protected abstract (string Value, string? Placeholder) Value(SettingsField field);
    protected abstract Task StoreAsync(string text);
}

public sealed class TextRow(ExtensionPageViewModel page, TextField field) : DraftRow(page, field)
{
    protected override (string, string?) Value(SettingsField field) => (((TextField)field).Value ?? "", ((TextField)field).Placeholder);
    protected override Task StoreAsync(string text) => ((TextField)Field).Save(text.Trim(), CancellationToken.None);
}

public sealed class ListRow(ExtensionPageViewModel page, ListField field) : DraftRow(page, field)
{
    protected override (string, string?) Value(SettingsField field) => (string.Join('\n', ((ListField)field).Value), ((ListField)field).Placeholder ?? "One per line");
    protected override Task StoreAsync(string text) => ((ListField)Field).Save(text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), CancellationToken.None);
}

public sealed partial class SecretRow(ExtensionPageViewModel page, SecretField field) : DraftRow(page, field)
{
    [ObservableProperty] public partial bool IsSet { get; private set; }
    protected override (string, string?) Value(SettingsField field) => ("", (IsSet = ((SecretField)field).IsSet) ? "Saved. Type to replace it" : "Not set");
    // Spaces alone are no key, and removing one has its own button.
    protected override Task StoreAsync(string text) => text.Trim() is { Length: > 0 } secret ? ((SecretField)Field).Save(secret, CancellationToken.None) : Task.CompletedTask;
    internal override void Done(bool ok)
    {
        base.Done(ok);
        if (ok) Revert();
    }
    [RelayCommand] private Task Remove() => SaveAsync(() => ((SecretField)Field).Save(null, CancellationToken.None));
}

public sealed partial class ButtonRow(ExtensionPageViewModel page, ButtonField field) : FieldRow(page, field)
{
    [ObservableProperty] public partial string Label { get; private set; } = field.Button;
    protected override void Read(SettingsField field) => Label = ((ButtonField)field).Button;
    [RelayCommand] private Task Run() => RunAsync(() => ((ButtonField)Field).Run(CancellationToken.None));
}
