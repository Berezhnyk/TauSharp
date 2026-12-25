using Avalonia.Data.Converters;
using TauSharp.Ai;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Views;

public static class Converters
{
    public static readonly IValueConverter OneOrZero = new FuncValueConverter<bool, double>(on => on ? 1 : 0);
    public static readonly IValueConverter MoreThanOne = new FuncValueConverter<int, bool>(n => n > 1);
    public static readonly IValueConverter ThinkingName = new FuncValueConverter<ThinkingLevel, string>(SessionViewModel.Name);
    public static readonly IValueConverter PauseLabel = new FuncValueConverter<bool, string>(paused => paused ? "Resume the project" : "Pause the project");
    public static readonly IValueConverter Sentence = new FuncValueConverter<string?, string>(s => ToSentence(s ?? ""));
    public static string ToSentence(string s) => s.Length == 0 ? "" : char.ToUpperInvariant(s[0]) + s[1..];
    /// <summary>The side panel shows the project's threads, so the coordinator's text widget would repeat them.</summary>
    public static readonly IValueConverter IsNotProjectWidget = new FuncValueConverter<string?, bool>(key => key != "project");
}
