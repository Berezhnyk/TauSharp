using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.Remote;

namespace TauSharp.Mobile.ViewModels;

/// <summary>The message box with the choice of a model and its effort: for a new conversation, and in an open one.</summary>
public abstract partial class ComposerViewModel(AppViewModel app) : ObservableObject
{
    private static readonly string[] Levels = ["off", "minimal", "low", "medium", "high", "xhigh", "max"];

    protected AppViewModel App => app;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SendCommand))] public partial string Draft { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Hint))] public partial bool IsWorking { get; protected set; }
    /// <summary>Null when there is nothing to choose, for example with an older TauSharp on the computer.</summary>
    [ObservableProperty] public partial string? ModelName { get; private set; }
    /// <summary>Null when the model has only one.</summary>
    [ObservableProperty] public partial string? EffortName { get; private set; }
    public abstract string Hint { get; }

    protected ModelOption? Model { get; private set; }
    protected string? Effort { get; private set; }

    protected virtual bool CanSend => !string.IsNullOrWhiteSpace(Draft);
    [RelayCommand(CanExecute = nameof(CanSend))] private void Send() => OnSend(Draft.Trim());
    protected abstract void OnSend(string text);
    [RelayCommand] private void Stop() => OnStop();
    protected virtual void OnStop() { }

    /// <param name="name">For a model that is not among those to choose from.</param>
    protected void ShowChoice(string? model, string? effort, string? name = null)
    {
        Model = app.Models?.Models.FirstOrDefault(m => m.Id == model);
        Effort = Model is { Efforts.Count: > 1 } m ? Fit(m, effort) : null;
        ModelName = app.Models is not { Models.Count: > 0 } ? null : Model?.Name ?? name;
        EffortName = Effort is null ? null : NameOf(Effort);
    }

    /// <summary>The same level, else the next higher one that the model has.</summary>
    private static string Fit(ModelOption m, string? effort)
    {
        var wanted = Array.IndexOf(Levels, effort ?? m.Effort);
        return m.Efforts.FirstOrDefault(e => Array.IndexOf(Levels, e) >= wanted) ?? m.Efforts[^1];
    }

    private static string NameOf(string effort) => effort == "xhigh" ? "Extra high" : char.ToUpperInvariant(effort[0]) + effort[1..];

    [RelayCommand]
    private void ChooseModel()
    {
        if (app.Models is not { Models.Count: > 0 } list) return;
        // What is in use comes first, because the list can be very long.
        app.Show(new("Model", [.. list.Models.OrderBy(m => m.Provider != Model?.Provider).ThenBy(m => m.Id != Model?.Id).GroupBy(m => m.Provider).Select(g => new SheetGroup(g.Key, [.. g.Select(m =>
            new SheetOption(m.Name, m.Id == list.Default ? $"{m.Detail}, default" : m.Detail, m.Id == Model?.Id, () => OnChoose(m, null)))]))]));
    }

    [RelayCommand]
    private void ChooseEffort()
    {
        if (Model is not { } m) return;
        app.Show(new("Effort", [new(null, [.. m.Efforts.Select(e => new SheetOption(NameOf(e), null, e == Effort, () => OnChoose(null, e)))])], "More effort takes longer and costs more."));
    }

    /// <summary>One of both is set.</summary>
    protected abstract void OnChoose(ModelOption? model, string? effort);
}
