using System.Text.Json;
using TauSharp.Ai;

namespace TauSharp.Extensions.ComputerUse;

/// <summary>What the agent may do with the computer.</summary>
public enum ComputerUseMode
{
    Off,
    /// <summary>See the screen, without mouse and keyboard.</summary>
    Look,
    Control,
}

/// <summary>How a vision model states positions in a picture.</summary>
public enum CoordinateStyle
{
    /// <summary>Guessed from the name of the model and its answers.</summary>
    Auto,
    /// <summary>From 0 to 1000 across the picture, x first.</summary>
    Normalized,
    /// <summary>From 0 to 1000 across the picture, y first.</summary>
    NormalizedYx,
    /// <summary>Pixels of the picture.</summary>
    Pixels,
}

/// <summary>
/// The user's settings for computer use, in <c>computer-use.json</c> of the agent directory. They are not part of
/// <c>settings.json</c>, because a project could then turn on control of the screen.
/// </summary>
public sealed record ComputerUseConfig
{
    /// <summary>Mode of new conversations with the user. Project threads, subagents and scripts start with it off.</summary>
    public ComputerUseMode Mode { get; init; }
    /// <summary>The model that reads the screen, as <c>provider/id</c>. Null sends screenshots to the model of the conversation.</summary>
    public string? VisionModel { get; init; }
    public CoordinateStyle Coordinates { get; init; }
    /// <summary>Thinking level of the vision model.</summary>
    public ThinkingLevel ThinkingLevel { get; init; }
    /// <summary>Longest side of the pictures for the vision model, in pixels.</summary>
    public int ImageSize { get; init; } = 1600;
    /// <summary>Longest side of the reduced picture in which the vision model first looks for the part that matters. 0 always sends the whole picture.</summary>
    public int OverviewSize { get; init; } = 1024;
    /// <summary>Frame what the agent watches and highlight the mouse while it uses it.</summary>
    public bool Highlight { get; init; } = true;
    /// <summary>Limit for one answer of the vision model.</summary>
    public int MaxTokens { get; init; } = 4096;

    static string FileIn(string agentDir) => Path.Combine(agentDir, "computer-use.json");

    /// <summary>Reads the file. Without one, everything has its default.</summary>
    public static ComputerUseConfig Load(string agentDir)
    {
        var file = FileIn(agentDir);
        if (!File.Exists(file)) return new();
        try { return (Json.Read<ComputerUseConfig>(File.ReadAllText(file)) ?? new()).Checked(); }
        catch (JsonException e) { throw new InvalidOperationException($"{file} is not valid: {e.Message}"); }
    }

    public void Save(string agentDir)
    {
        Directory.CreateDirectory(agentDir);
        AtomicFile.WriteAllText(FileIn(agentDir), Json.Write(this, true) + "\n");
    }

    ComputerUseConfig Checked() => this with { ImageSize = Math.Clamp(ImageSize, 320, 4096), OverviewSize = OverviewSize <= 0 ? 0 : Math.Clamp(OverviewSize, 320, 4096), MaxTokens = Math.Max(256, MaxTokens), VisionModel = string.IsNullOrWhiteSpace(VisionModel) ? null : VisionModel.Trim() };
}
