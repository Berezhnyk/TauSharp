using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using TauSharp.Ai;

namespace TauSharp.CodingAgent;

/// <summary>A command the user ran with <c>!</c>.</summary>
public sealed class BashExecutionMessage : Message
{
    public override string Role => "bashExecution";
    public string Command { get; set; } = "";
    public string Output { get; set; } = "";
    public int? ExitCode { get; set; }
    public bool Cancelled { get; set; }
    public bool Truncated { get; set; }
    public string? FullOutputPath { get; set; }
    /// <summary>True for <c>!!</c>: the model does not see it.</summary>
    public bool? ExcludeFromContext { get; set; }

    [JsonIgnore]
    public string AsText => $"Ran `{Command}`\n" + (Output.Length > 0 ? $"```\n{Output}\n```" : "(no output)")
        + (Cancelled ? "\n\n(command cancelled)" : ExitCode is not (null or 0) ? $"\n\nCommand exited with code {ExitCode}" : "")
        + (Truncated ? $"\n\n[Output truncated{(FullOutputPath is null ? "" : ". Full output: " + FullOutputPath)}]" : "");
}

/// <summary>A message that an extension put into the conversation.</summary>
public sealed class CustomMessage : Message
{
    public override string Role => "custom";
    public string CustomType { get; set; } = "";
    [JsonConverter(typeof(ContentListConverter))] public List<ContentBlock> Content { get; set; } = [];
    public bool Display { get; set; } = true;
    public JsonNode? Details { get; set; }
}

public sealed class BranchSummaryMessage : Message
{
    public override string Role => "branchSummary";
    public string Summary { get; set; } = "";
    public string? FromId { get; set; }
}

public sealed class CompactionSummaryMessage : Message
{
    public override string Role => "compactionSummary";
    public string Summary { get; set; } = "";
    public long TokensBefore { get; set; }
}

public static class AppMessages
{
    #pragma warning disable CA2255 // The message types must exist before any session file is read.
    [ModuleInitializer]
    #pragma warning restore CA2255
    internal static void Register()
    {
        MessageConverter.Register<BashExecutionMessage>("bashExecution");
        MessageConverter.Register<CustomMessage>("custom");
        MessageConverter.Register<BranchSummaryMessage>("branchSummary");
        MessageConverter.Register<CompactionSummaryMessage>("compactionSummary");
        TokenEstimate.Extra = m => m switch
        {
            BashExecutionMessage b => b.ExcludeFromContext == true ? 0 : b.Command.Length + b.Output.Length,
            CustomMessage c => TokenEstimate.Chars(c.Content),
            BranchSummaryMessage s => s.Summary.Length,
            CompactionSummaryMessage s => s.Summary.Length,
            _ => null,
        };
    }

    static UserMessage User(string text, long ts) => new(text) { Timestamp = ts };

    /// <summary>Turns application messages into messages that providers understand.</summary>
    public static List<Message> ToProvider(IEnumerable<Message> messages)
    {
        var r = new List<Message>();
        foreach (var m in messages)
            switch (m)
            {
                case BashExecutionMessage { ExcludeFromContext: true } or UnknownMessage: break;
                case BashExecutionMessage b: r.Add(User(b.AsText, b.Timestamp)); break;
                case CustomMessage c: r.Add(new UserMessage { Content = c.Content, Timestamp = c.Timestamp }); break;
                case BranchSummaryMessage s: r.Add(User($"The following is a summary of a branch that this conversation came back from:\n\n<summary>\n{s.Summary}</summary>", s.Timestamp)); break;
                case CompactionSummaryMessage s: r.Add(User($"The conversation history before this point was compacted into the following summary:\n\n<summary>\n{s.Summary}\n</summary>", s.Timestamp)); break;
                default: r.Add(m); break;
            }
        return r;
    }

    public static string PreviewText(this Message m) => m switch
    {
        UserMessage u => u.Content.PlainText(), AssistantMessage a => a.Text, CustomMessage c => c.Content.PlainText(), BashExecutionMessage b => "! " + b.Command,
        BranchSummaryMessage s => s.Summary, CompactionSummaryMessage s => s.Summary, ToolResultMessage t => t.Content.PlainText(), _ => "",
    };
}
