using System.Text.Json.Nodes;
using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Extensibility;
using TauSharp.Projects;
using IAgentSession = TauSharp.Extensibility.IAgentSession;

namespace TauSharp.Desktop.Hosting;

public sealed record SavedSession(string File, string Cwd, string Title, DateTimeOffset UpdatedAt);

/// <summary>A point in the session's history that the user can return to.</summary>
public sealed record HistoryPoint(string EntryId, string Text, int Depth, bool IsCurrentBranch);

/// <summary>One line of a saved conversation: a message, or a note that has no message.</summary>
public sealed record TranscriptEntry(Message? Message, string? Note = null);

/// <summary>An extension, skill, prompt or theme that can be turned on and off.</summary>
/// <param name="Title">A readable name, when <paramref name="Name"/> is only an id.</param>
public sealed record ResourceEntry(string Kind, string Name, string Source, bool Enabled, Action<bool> SetEnabled, string? Title = null, string? Description = null);

/// <summary>Everything the app needs from the harness. The views and view models know nothing else about it.</summary>
public interface IHarness : IAsyncDisposable
{
    string AgentDir { get; }
    ModelRegistry Models { get; }
    EventLog Log { get; }
    /// <summary>The whole log as text. Reads files, so call it off the UI thread.</summary>
    string ExportLog(DateTimeOffset now);
    ProjectCatalog Projects { get; }
    ConversationDirectory Conversations { get; }
    McpServers Mcp { get; }
    PackageStore Packages { get; }
    /// <summary>Reads session files, so call it off the UI thread. Null lists all folders.</summary>
    IReadOnlyList<SavedSession> ListSessions(string? cwd = null);
    void RenameSession(SavedSession session, string name);
    void DeleteSession(SavedSession session);
    /// <summary>The whole conversation of a session file as text. Reads the file, so call it off the UI thread.</summary>
    string ExportSession(string file, ExportFormat format);
    /// <summary>Opens a saved session, or a new one when <paramref name="file"/> is null.</summary>
    Task<IConversation> OpenAsync(string cwd, string? file, IExtensionUI ui, Func<string, Task<bool>> askTrust);
    /// <summary>Loads the user's extensions without a session, so that the providers they add are known.</summary>
    Task LoadProvidersAsync();
    /// <summary>The settings pages of the user's extensions, as of the last <see cref="LoadProvidersAsync"/>.</summary>
    IReadOnlyList<RegisteredSettings> ExtensionPages { get; }
    Task LoginAsync(string provider, bool apiKey, ILoginInteraction ui, CancellationToken ct);
    /// <summary>User-level settings, by dotted path. They are shared with the terminal interface.</summary>
    JsonNode? GetSetting(string path);
    void SetSetting(string path, JsonNode? value);
    Task<IReadOnlyList<ResourceEntry>> ListResourcesAsync();
}

/// <summary>One open conversation. Its session changes on new, fork and resume; subscriptions stay.</summary>
public interface IConversation : IAsyncDisposable
{
    IAgentSession Session { get; }
    IReadOnlyList<CommandInfo> Commands { get; }
    IReadOnlyList<TranscriptEntry> Transcript { get; }
    /// <summary>The text of an extension's message, as its extension draws it. Null hides it.</summary>
    string? Describe(Message message);
    /// <summary>What did not load, for example an extension that does not compile.</summary>
    IReadOnlyList<string> Problems { get; }
    /// <summary>Raised after new, fork, resume and reload, on any thread.</summary>
    event Action? SessionChanged;
    /// <summary>Texts that wait for delivery: steering first, then follow-ups.</summary>
    event Action<IReadOnlyList<string>>? QueueChanged;
    event Action<NotifyLevel, string>? Noticed;

    /// <summary>How many runs of the agent have ended since this was opened.</summary>
    int Runs { get; }

    IDisposable Subscribe(Action<ExtensionEvent> handler);
    Task SubmitAsync(string text, IReadOnlyList<ImageContent> images, MessageDelivery delivery);
    /// <summary>Takes back what is queued, so that it can be edited.</summary>
    IReadOnlyList<string> ClearQueue();
    Task RunShellAsync(string command, bool excludeFromContext);
    Task CompactAsync(string? instructions);
    Task NewAsync();
    Task ReloadAsync();
    /// <summary>The whole conversation as text, for a file.</summary>
    string Export(ExportFormat format);
    IReadOnlyList<HistoryPoint> History { get; }
    /// <summary>Returns to a point in the same session file. Returns the text to edit when the point is a user message.</summary>
    Task<string?> GoToAsync(string entryId, bool summarize);
    /// <summary>Copies the branch up to a point into a new session file.</summary>
    Task<string?> ForkAsync(string entryId);
}
