using TauSharp.Ai;
using TauSharp.Extensibility;

namespace TauSharp.CodingAgent;

/// <summary>Text and images of one prompt.</summary>
public sealed record PromptInput(string Text, IReadOnlyList<ImageContent> Images);

/// <summary>Print and JSON modes: runs the given prompts and ends.</summary>
public static class OneShot
{
    /// <returns>The exit code.</returns>
    public static async Task<int> RunAsync(AgentRuntime runtime, IReadOnlyList<PromptInput> prompts, bool json, TextWriter output, TextWriter error, Stream? jsonOutput = null)
    {
        var failed = false;
        if (json)
        {
            var lines = new JsonLines(jsonOutput!);
            lines.Write(runtime.Session.Store.HeaderRecord);
            runtime.Subscribe(e => { if (EventJson.Convert(e) is { } o) lines.Write(o); });
        }
        runtime.Subscribe(e => { if (e is NoticeEvent { Level: not NotifyLevel.Info } n) { error.WriteLine(n.Message); failed |= n.Level == NotifyLevel.Error; } });
        await runtime.StartAsync();
        if (runtime.Session.TakeStartNotice() is { } notice) error.WriteLine(notice);
        foreach (var p in prompts)
        {
            if (runtime.ShutdownRequested.IsCompleted) break;
            await runtime.Session.SubmitAsync(p.Text, p.Images, MessageDelivery.FollowUp, "interactive");
            // Extension commands start their own runs.
            await runtime.Session.WaitForIdleAsync();
        }
        var s = runtime.Session;
        var last = s.Store.Branch().Select(e => e.Message).OfType<AssistantMessage>().LastOrDefault();
        if (last is { StopReason: StopReason.Error or StopReason.Aborted }) { if (!json) error.WriteLine(last.ErrorMessage ?? "Request " + last.StopReason.ToString().ToLowerInvariant()); return 1; }
        if (!json && last is { Text.Length: > 0 }) output.WriteLine(last.Text);
        return failed ? 1 : 0;
    }
}
