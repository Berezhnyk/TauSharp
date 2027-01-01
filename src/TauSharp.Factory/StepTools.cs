using System.Text.Json;
using TauSharp.Projects;

namespace TauSharp.Factory;

internal sealed record Delivery(string Result, IReadOnlyList<string> Files);

/// <summary>How the agent of a step delivers its result and asks the person.</summary>
internal static class StepTools
{
    public const string Finish = "step_finish", Ask = "step_ask";

    public static IReadOnlyList<ProjectTool> For(Action<Delivery> finish, Action<string, IReadOnlyList<string>> ask) =>
    [
        new(Finish, "Finish step", "Deliver the result of your step. Then end your turn. If you call it again, the last call counts.",
            Schema.Object(
                ("result", Schema.Of("string", "What you did and found, in a few sentences. Later steps and the person read it."), true),
                ("files", Schema.List("Names of the files to deliver, in the folder for your files."), false)),
            (a, _) =>
            {
                var result = Required(a, "result");
                finish(new(Text.Cut(result, 8000), a.Strs("files")));
                return Task.FromResult("Delivered. End your turn now.");
            }),
        new(Ask, "Ask the person", "Ask the person for a decision that only they can make. Then end your turn. The answer arrives as your next message, maybe hours later.",
            Schema.Object(
                ("question", Schema.Of("string", "The question with all it takes to answer it, because the person has not read your conversation."), true),
                ("options", Schema.List("Up to 5 answers to choose from. The person can also write another one."), false)),
            (a, _) =>
            {
                ask(Text.Cut(Required(a, "question"), 4000), [.. a.Strs("options").Take(5)]);
                return Task.FromResult("The person was asked. End your turn now.");
            }),
    ];

    private static string Required(JsonElement a, string name) => a.Need(name).Trim() is { Length: > 0 } s ? s : throw new ProjectException($"{name} is empty.");
}
