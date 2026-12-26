using TauSharp.Ai;

namespace TauSharp.Extensibility;

/// <summary>
/// The page of an extension in the settings of the desktop app and in <c>/settings</c> of the terminal. It only describes what can be
/// set, so that it looks and works like the rest of the settings. The extension stores the values where it wants.
/// </summary>
public sealed class SettingsPage
{
    /// <summary>What the user knows the extension by, such as "Web access".</summary>
    public required string Title { get; init; }
    /// <summary>One or two sentences above the fields.</summary>
    public string? Description { get; init; }
    /// <summary>
    /// Returns the fields with their current values. Called when the page opens and again after each change, so leave out fields that do
    /// not matter for the values of others. Runs without a session and never on the thread that draws.
    /// </summary>
    public required Func<ISettingsContext, IReadOnlyList<SettingsField>> Fields { get; init; }
}

/// <summary>What a settings page may need. There may be no session, no folder and no agent.</summary>
public interface ISettingsContext
{
    string AgentDir { get; }
    ICredentialStore Credentials { get; }
    IModelView Models { get; }
}

/// <summary>
/// One line of a <see cref="SettingsPage"/>. Functions that save may throw: the user then sees the message next to the field.
/// </summary>
/// <param name="Id">Names the field within the page. It stays the same when the page is read again.</param>
public abstract record SettingsField(string Id, string Title, string? Description);

/// <summary>On or off.</summary>
public sealed record ToggleField(string Id, string Title, string? Description, bool Value, Func<bool, CancellationToken, Task> Save) : SettingsField(Id, Title, Description);

public sealed record FieldOption(string Value, string Label);

/// <summary>One of several values.</summary>
public sealed record ChoiceField(string Id, string Title, string? Description, string Value, IReadOnlyList<FieldOption> Options, Func<string, CancellationToken, Task> Save) : SettingsField(Id, Title, Description);

/// <summary>A line of text. Saved without spaces around it; empty when the user clears it.</summary>
public sealed record TextField(string Id, string Title, string? Description, string? Value, Func<string, CancellationToken, Task> Save) : SettingsField(Id, Title, Description)
{
    /// <summary>Shown while the field is empty, such as the value that then applies.</summary>
    public string? Placeholder { get; init; }
}

/// <summary>A key or password. It can be replaced and removed, but is never shown. Keep it in <see cref="ISettingsContext.Credentials"/>.</summary>
/// <param name="IsSet">Whether there is one now.</param>
/// <param name="Save">Gets the new value, or null to remove it.</param>
public sealed record SecretField(string Id, string Title, string? Description, bool IsSet, Func<string?, CancellationToken, Task> Save) : SettingsField(Id, Title, Description);

/// <summary>Several lines of text, one for each entry. Empty ones are left out.</summary>
public sealed record ListField(string Id, string Title, string? Description, IReadOnlyList<string> Value, Func<IReadOnlyList<string>, CancellationToken, Task> Save) : SettingsField(Id, Title, Description)
{
    /// <summary>Shown while the list is empty, such as an example.</summary>
    public string? Placeholder { get; init; }
}

/// <summary>Does something once, such as a test of the settings.</summary>
/// <param name="Button">What the button says, such as "Test".</param>
/// <param name="Run">Returns what to tell the user, or null.</param>
public sealed record ButtonField(string Id, string Title, string? Description, string Button, Func<CancellationToken, Task<string?>> Run) : SettingsField(Id, Title, Description);
