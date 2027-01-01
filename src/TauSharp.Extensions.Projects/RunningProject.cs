using TauSharp.Extensibility;
using TauSharp.Projects;

namespace TauSharp.Extensions.Projects;

/// <summary>
/// One conversation as the person sees it: a session and the ones that replace it through /new, /resume,
/// /fork or /reload. The harness creates a new extension for each, and a process can hold several
/// conversations, so the projects a conversation runs are handed from one session to the next.
/// </summary>
internal sealed class Conversation
{
    /// <summary>Projects whose threads run on behalf of this conversation, also while it shows another session.</summary>
    public List<RunningProject> Projects { get; } = [];

    /// <summary>The project the last session coordinated.</summary>
    public string? Coordinating { get; set; }

    /// <summary>The session it showed last, by which the next one finds it.</summary>
    public string? File { get; set; }
    public string? SessionId { get; set; }
}

/// <summary>A project whose threads run in this process. Several can run side by side, each owned by one conversation.</summary>
internal sealed record RunningProject(ProjectHost Host, InProcessSessions Sessions, Conversation Owner);
