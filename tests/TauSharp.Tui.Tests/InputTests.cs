using System.Text.Json;

namespace TauSharp.Tui.Tests;

public sealed class InputTests
{
    /// <summary>Golden/generate-input.mjs records the cases. TAUSHARP_INPUT can name another file.</summary>
    [Fact]
    public void Input_is_cut_into_the_same_sequences_as_in_pi()
    {
        using var stream = Environment.GetEnvironmentVariable("TAUSHARP_INPUT") is { Length: > 0 } path ? File.OpenRead(path) : typeof(InputTests).Assembly.GetManifestResourceStream("input.json")!;
        var failures = new List<string>();
        foreach (var entry in JsonDocument.Parse(stream).RootElement.EnumerateArray())
        {
            var dispatcher = new ManualDispatcher();
            var sequences = new List<string>();
            using var sequencer = new InputSequencer(dispatcher, sequences.Add, text => sequences.Add($"paste:{text}"));
            foreach (var chunk in entry[0].EnumerateArray())
            {
                sequencer.Process(chunk[0].GetString()!);
                dispatcher.Advance(TimeSpan.FromMilliseconds(chunk[1].GetInt32()));
            }
            dispatcher.Advance(TimeSpan.FromMilliseconds(300));
            var expected = entry[1].EnumerateArray().Select(text => text.GetString()!).ToArray();
            if (!sequences.SequenceEqual(expected)) failures.Add($"{entry[0].GetRawText()}\n  pi:   {entry[1].GetRawText()}\n  here: {JsonSerializer.Serialize(sequences)}");
        }
        Assert.True(failures.Count == 0, $"{failures.Count} differ\n{string.Join('\n', failures.OrderBy(failure => failure.Length).Take(int.Parse(Environment.GetEnvironmentVariable("TAUSHARP_GOLDEN_SHOW") ?? "10")))}");
    }
}
