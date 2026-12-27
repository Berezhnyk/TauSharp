using System.Text.Json;
using System.Text.Json.Serialization;

namespace TauSharp.Remote;

/// <summary>What the phone says to the computer.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "t")]
[JsonDerivedType(typeof(Hello), "hello"), JsonDerivedType(typeof(Ping), "ping"), JsonDerivedType(typeof(Open), "open"), JsonDerivedType(typeof(StartNew), "new"), JsonDerivedType(typeof(Leave), "leave")]
[JsonDerivedType(typeof(ShowEarlier), "earlier"), JsonDerivedType(typeof(Say), "say"), JsonDerivedType(typeof(StopWork), "stop"), JsonDerivedType(typeof(Answer), "answer"), JsonDerivedType(typeof(GetDetails), "details")]
[JsonDerivedType(typeof(OpenThread), "thread"), JsonDerivedType(typeof(ThreadAction), "threadDo"), JsonDerivedType(typeof(Choose), "choose"), JsonDerivedType(typeof(GetFile), "file"), JsonDerivedType(typeof(FindFile), "find")]
public abstract record ToComputer;

/// <summary>The first message. It has the code of a QR code the first time, and the key that the computer gave afterwards.</summary>
public sealed record Hello(int Version, string Phone, string Name, string? Code = null, string? Key = null) : ToComputer;
public sealed record Ping : ToComputer;
/// <param name="View">A number that the phone picks. What the computer sends about this conversation repeats it, so that late answers about an earlier one are dropped.</param>
public sealed record Open(int View, string Id) : ToComputer;
/// <param name="Folder">Id of a folder. Null starts a conversation without one.</param>
/// <param name="Model">With <paramref name="Effort"/> and <paramref name="Text"/>, only for a computer that sends <see cref="Overview.Models"/>. Older ones ignore all three.</param>
/// <param name="Text">The first message, which the computer keeps until the session is open.</param>
/// <param name="Number">For the text, as in <see cref="Say"/>.</param>
public sealed record StartNew(int View, string? Folder, string? Model = null, string? Effort = null, string? Text = null, int Number = 0) : ToComputer;
/// <summary>Changes the open conversation. Only for a computer that sends <see cref="Overview.Models"/>, because older ones end the connection when they get it.</summary>
/// <param name="Effort">Null keeps it, as far as the model allows.</param>
public sealed record Choose(string? Model, string? Effort) : ToComputer;
public sealed record Leave : ToComputer;
public sealed record ShowEarlier : ToComputer;
/// <param name="Number">The computer answers with it, so that the phone gives the text back when the connection ends before that.</param>
/// <param name="Later">Waits until the agent is done, instead of reaching it before its next step.</param>
public sealed record Say(int Number, string Text, bool Later) : ToComputer;
public sealed record StopWork : ToComputer;
/// <param name="Choice">Position of the choice, for a question that has choices.</param>
/// <param name="Text">The text, for a question without choices. Neither of both dismisses the question.</param>
public sealed record Answer(int Question, int? Choice, string? Text) : ToComputer;
/// <summary>Asks for the output or the changes of a step, which are too large to send with each one.</summary>
public sealed record GetDetails(int Item) : ToComputer;
/// <param name="Id">Null when the phone closes the thread.</param>
public sealed record OpenThread(int? Id) : ToComputer;
public enum ThreadVerb { Send, Choose, Accept, Continue, Stop, Resolve, Reopen }
/// <param name="Decision">The question that is answered, so that an answer never reaches a newer one.</param>
/// <param name="Number">For a text, as in <see cref="Say"/>.</param>
public sealed record ThreadAction(int Id, ThreadVerb Verb, string? Text = null, int? Choice = null, string? Decision = null, int Number = 0) : ToComputer;
/// <summary>Asks for a piece of a file. The phone asks for the next ones as they arrive, so a large file neither fills the memory nor holds up other messages.</summary>
/// <param name="File">Id of a <see cref="SharedFile"/>. Older computers list none, so they never get this message.</param>
/// <param name="From">How much of it the phone has.</param>
/// <param name="Stamp">Which version that is, as in <see cref="FilePart"/>. When the file is another one by now, it starts over.</param>
/// <param name="Small">A small version of a picture instead, in one piece.</param>
public sealed record GetFile(string File, long From = 0, string? Stamp = null, bool Small = false) : ToComputer;
/// <summary>Asks for the file that a link in the open conversation leads to. Only for a computer that says <see cref="ConversationState.FindsFiles"/>.</summary>
public sealed record FindFile(string Link) : ToComputer;

/// <summary>What the computer says to the phone.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "t")]
[JsonDerivedType(typeof(Welcome), "welcome"), JsonDerivedType(typeof(Refused), "refused"), JsonDerivedType(typeof(Pong), "pong"), JsonDerivedType(typeof(Overview), "overview"), JsonDerivedType(typeof(ConversationState), "state")]
[JsonDerivedType(typeof(Items), "items"), JsonDerivedType(typeof(MoreText), "more"), JsonDerivedType(typeof(Details), "details"), JsonDerivedType(typeof(ThreadView), "thread"), JsonDerivedType(typeof(Heard), "heard"), JsonDerivedType(typeof(Returned), "returned"), JsonDerivedType(typeof(Closed), "closed"), JsonDerivedType(typeof(FilePart), "part"), JsonDerivedType(typeof(FoundFile), "found")]
public abstract record ToPhone;

/// <param name="Key">The key for later connections. Only sent when the phone used a code.</param>
/// <param name="Hosts">Where the computer can be reached now. Addresses change, so the phone keeps the latest.</param>
public sealed record Welcome(int Version, string Computer, string App, IReadOnlyList<string> Hosts, string? Key = null) : ToPhone;
public enum RefusalReason { Unknown, CodeExpired, Removed, OldPhone, OldComputer }
public sealed record Refused(RefusalReason Reason) : ToPhone;
public sealed record Pong : ToPhone;

public enum RowKind { Project, Conversation, Session }
/// <param name="At">When it changed last, in seconds since 1970. 0 when it is not saved yet, and from older computers.</param>
/// <param name="Folder">Name of its folder, in a list that mixes several. Null for a conversation without one.</param>
public sealed record Row(string Id, RowKind Kind, string Title, string When, bool IsWorking, bool NeedsYou, bool IsUnread, int Waiting, long At = 0, string? Folder = null);
/// <param name="Id">Null for conversations without a folder.</param>
/// <param name="More">How many the computer has beyond these. Only counted for the archive.</param>
public sealed record RowGroup(string? Id, string Name, IReadOnlyList<Row> Rows, int More = 0);
/// <param name="Efforts">How long the model can think, from least to most.</param>
/// <param name="Effort">What a new session with this model starts with.</param>
public sealed record ModelOption(string Id, string Name, string Provider, string? Detail, IReadOnlyList<string> Efforts, string Effort);
/// <param name="Default">Id of the model that new sessions start with.</param>
public sealed record ModelList(IReadOnlyList<ModelOption> Models, string? Default);
/// <param name="CanStart">False while no provider is connected.</param>
/// <param name="Models">In the first overview and whenever they change. If the first one has none, the computer is too old to let a phone choose.</param>
/// <param name="Archived">What the user completed, the last completed first. Null when the computer is too old to send it.</param>
public sealed record Overview(IReadOnlyList<Row> Projects, RowGroup Conversations, IReadOnlyList<RowGroup> Folders, bool CanStart, ModelList? Models = null, RowGroup? Archived = null) : ToPhone;

public enum QuestionKind { Select, Confirm, Input, Editor }
public sealed record Question(int Id, QuestionKind Kind, string Title, string? Message, IReadOnlyList<string> Choices, string? Placeholder, string? Text, bool IsSecret);
public sealed record ThreadLine(int Id, string Title, string State, string? Detail, bool IsWorking, bool NeedsYou);
public sealed record ThreadSection(string Title, IReadOnlyList<ThreadLine> Threads);

/// <summary>Everything about the open conversation except its transcript.</summary>
/// <param name="Id">Changes once, when a new session is saved.</param>
/// <param name="Computer">What the agent may do with the screen, mouse and keyboard. Null when nothing.</param>
/// <param name="Threads">Null when the conversation belongs to no project.</param>
/// <param name="ModelId">As in <see cref="ModelOption"/>. Null until a session is open, and from older computers.</param>
/// <param name="FindsFiles">The phone may send <see cref="FindFile"/>. False from older computers.</param>
public sealed record ConversationState(int View, string Id, string Title, string Place, string Model, bool IsOpening, bool IsWorking, string? Doing, bool HasEarlier,
    IReadOnlyList<string> Queue, Question? Question, string? Error, string? Computer, IReadOnlyList<ThreadSection>? Threads, string? ModelId = null, string? Effort = null, bool FindsFiles = false) : ToPhone;

public enum ItemKind { You, Text, Thought, Step, Notice }
public enum StepState { None, Running, Done, Failed }
/// <summary>A file on the computer that the phone can open.</summary>
/// <param name="Id">Says nothing about the folder.</param>
/// <param name="Detail">What it is and how large.</param>
/// <param name="IsPicture">It has a small version.</param>
/// <param name="IsText">Text or source code, which the app shows itself.</param>
public sealed record SharedFile(string Id, string Name, string Detail, string Icon, bool IsPicture = false, bool IsText = false);
/// <param name="Text">The message, or what a step works on.</param>
/// <param name="Images">How many pictures the message has.</param>
/// <param name="Files">The pictures of a message, or what an answer brought. Null for anything else, and from older computers.</param>
public sealed record Item(int Id, ItemKind Kind, string Text, string? Icon = null, string? Verb = null, StepState State = StepState.None, string? Summary = null, int Added = 0, int Removed = 0, bool HasDetails = false, int Images = 0, IReadOnlyList<SharedFile>? Files = null)
{
    /// <summary>Records compare lists by reference, and each message has new ones.</summary>
    public bool IsSame(Item other) => this with { Files = null } == other with { Files = null } && (Files ?? []).SequenceEqual(other.Files ?? []);
}

/// <summary>New and changed items. New ones follow the last one that the phone has.</summary>
/// <param name="IsAll">These are all items, and the phone forgets what it had.</param>
public sealed record Items(int View, bool IsAll, IReadOnlyList<Item> List) : ToPhone;
/// <summary>Text that streams in, at the end of what an item has.</summary>
public sealed record MoreText(int View, int Item, string Text) : ToPhone;
public sealed record Details(int View, int Item, string? Output, string? Patch) : ToPhone;
public sealed record ThreadMessage(string From, string When, string Text, bool IsYou);
public sealed record ThreadStep(string Text, bool IsDone, bool IsCurrent);
public sealed record ThreadView(int View, int Id, string Title, string State, string? Detail, string Task, string? Decision, string? Question, IReadOnlyList<string> Choices, int? Recommended,
    IReadOnlyList<ThreadStep> Steps, IReadOnlyList<ThreadMessage> Messages, IReadOnlyList<ThreadVerb> Can) : ToPhone;
/// <summary>A text arrived.</summary>
public sealed record Heard(int Number) : ToPhone;
/// <summary>Messages that waited when the user stopped the agent. They go back to the message box.</summary>
public sealed record Returned(int View, string Text) : ToPhone;
/// <summary>The conversation was closed or deleted on the computer.</summary>
public sealed record Closed(int View) : ToPhone;
/// <param name="Size">Of the whole file.</param>
/// <param name="Stamp">Changes when the file changes.</param>
/// <param name="Problem">Why there is no data.</param>
public sealed record FilePart(string File, long From, long Size, string Stamp, byte[] Data, bool Small = false, string? Problem = null) : ToPhone
{
    /// <summary>Small enough for a slow connection to carry it well within <see cref="Protocol.Silence"/>.</summary>
    public const int Length = 256 * 1024;
}
/// <param name="File">Null when there is no such file.</param>
public sealed record FoundFile(int View, string Link, SharedFile? File) : ToPhone;

/// <summary>Generated, because an iPhone app cannot make serializers at run time.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ToComputer)), JsonSerializable(typeof(ToPhone)), JsonSerializable(typeof(SavedComputer)), JsonSerializable(typeof(PhoneFile))]
public sealed partial class RemoteJson : JsonSerializerContext;
