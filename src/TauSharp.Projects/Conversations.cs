using System.Text.Json;

namespace TauSharp.Projects;

/// <summary>A conversation that belongs to no project, as others see it.</summary>
public sealed record ConversationInfo
{
    /// <summary>The session's id, which is also the address that others write to.</summary>
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string SessionFile { get; init; }
    public required string Directory { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public Contacts Contacts { get; init; } = new();
}

/// <summary>Whom a project or a conversation may write to.</summary>
public sealed record Contacts
{
    /// <summary>Addresses that the person allowed for good.</summary>
    public List<string> Trusted { get; init; } = [];
    /// <summary>
    /// Addresses that wrote and got no answer yet, with the length of the exchange so far. One answer needs no
    /// permission, but after a number of them the person decides again, so two agents can't go on forever.
    /// </summary>
    public Dictionary<string, int> Unanswered { get; init; } = [];

    public const int MaxHops = 6;

    /// <summary>How long the exchange is with the next message to this address, or null when the person must allow it first.</summary>
    /// <param name="trustedAs">What the person allows for good: a project as a whole, also when the address is one of its threads.</param>
    public int? NextHop(string address, string trustedAs)
    {
        var answers = Unanswered.TryGetValue(address, out var hops);
        return hops < MaxHops && (answers || Trusted.Contains(trustedAs)) ? hops + 1 : null;
    }

    public Contacts Received(string? address, int hops) => address is null ? this : this with { Unanswered = new(Unanswered) { [address] = hops } };
    public Contacts Answered(string address) => this with { Unanswered = Unanswered.Where(u => u.Key != address).ToDictionary() };
    public Contacts Trust(string address) => Trusted.Contains(address) ? this : this with { Trusted = [.. Trusted, address] };
}

/// <summary>A message between a project and a conversation, or between two of them.</summary>
/// <param name="From">The address that an answer goes to.</param>
/// <param name="Hops">How many messages the exchange has, this one included, since the person last allowed one.</param>
public sealed record Mail(string From, string FromName, string Text, int Hops, DateTimeOffset At);

/// <summary>
/// Conversations outside projects, normally in <c>~/.tausharp/agent/conversations</c>: who they are, and the mail
/// that waits for them. Each message is a file of its own, so processes need no lock to write to each other.
/// </summary>
public sealed class ConversationDirectory(string root, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    public string Root { get; } = Path.GetFullPath(root);

    public static ConversationDirectory In(string agentDir) => new(Path.Combine(agentDir, "conversations"));

    /// <summary>The working directory of conversations that were started without a folder.</summary>
    public string FilesDirectory => Path.Combine(Root, "files");

    private string DirectoryOf(string id) => Path.Combine(Root, id);
    private string InfoFile(string id) => Path.Combine(DirectoryOf(id), "conversation.json");
    private string MailDirectory(string id) => Path.Combine(DirectoryOf(id), "mail");

    /// <summary>Conversations whose session still exists, latest first.</summary>
    public IReadOnlyList<ConversationInfo> List()
    {
        if (!Directory.Exists(Root)) return [];
        var all = new List<ConversationInfo>();
        foreach (var d in Directory.GetDirectories(Root))
            if (Find(Path.GetFileName(d)) is { } c) all.Add(c);
        return [.. all.OrderByDescending(c => c.UpdatedAt)];
    }

    /// <summary>Finds a conversation by its id. Null when its session was deleted.</summary>
    public ConversationInfo? Find(string id) =>
        id.Length > 0 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') && ProjectStore.ReadJson<ConversationInfo>(InfoFile(id)) is { } c && File.Exists(c.SessionFile) ? c : null;

    /// <summary>Adds a conversation, or updates its title and time.</summary>
    public void Save(string id, string title, string sessionFile, string directory)
    {
        using var _ = Changes.EnterScope();
        var known = ProjectStore.ReadJson<ConversationInfo>(InfoFile(id));
        Write(new() { Id = id, Title = Text.OneLine(title, 80), SessionFile = sessionFile, Directory = directory, UpdatedAt = _time.GetUtcNow(), Contacts = known?.Contacts ?? new() });
    }

    public ConversationInfo? Read(string id) => ProjectStore.ReadJson<ConversationInfo>(InfoFile(id));

    /// <summary>Only the process that has the conversation open changes what is saved about it, so a lock in the process is enough.</summary>
    private static readonly Lock Changes = new();

    public void UpdateContacts(string id, Func<Contacts, Contacts> change)
    {
        using var _ = Changes.EnterScope();
        if (Read(id) is { } c) Write(c with { Contacts = change(c.Contacts) });
    }

    private void Write(ConversationInfo c) => ProjectStore.WriteAtomic(InfoFile(c.Id), JsonSerializer.Serialize(c, Json.Pretty));

    /// <summary>Forgets a conversation, for example because it became a project's coordinator.</summary>
    public void Remove(string id)
    {
        if (Directory.Exists(DirectoryOf(id))) ProjectCatalog.DeleteTree(DirectoryOf(id));
    }

    // Mail

    public void Send(string id, Mail mail)
    {
        // The name sorts by time.
        var name = $"{mail.At.UtcTicks:D19}-{Guid.NewGuid():N}.json";
        ProjectStore.WriteAtomic(Path.Combine(MailDirectory(id), name), JsonSerializer.Serialize(mail, Json.Pretty));
    }

    public IReadOnlyList<(string File, Mail Mail)> ReadMail(string id)
    {
        if (!Directory.Exists(MailDirectory(id))) return [];
        var all = new List<(string, Mail)>();
        foreach (var f in Directory.GetFiles(MailDirectory(id), "*.json").Order(StringComparer.Ordinal))
            if (ProjectStore.ReadJson<Mail>(f) is { } m) all.Add((f, m));
        return all;
    }

    /// <summary>Held while a session shows the conversation and takes its mail.</summary>
    public ProjectHostLock? TryListen(string id) => Directory.Exists(DirectoryOf(id)) ? ProjectHostLock.TryAcquire(DirectoryOf(id)) : null;
}
