using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.CodingAgent;
using TauSharp.Desktop.Hosting;

namespace TauSharp.Desktop.ViewModels;

public enum UpdateStep { None, Available, Downloading, Waiting, Restarting }

/// <summary>Finds a newer version, downloads it and asks the window to restart into it.</summary>
public sealed partial class UpdateViewModel : ObservableObject
{
    private readonly DispatcherTimer _checks = new() { Interval = TimeSpan.FromHours(6) };
    private readonly DispatcherTimer _idle = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly IHarness _harness;
    private CancellationTokenSource? _download;
    private string? _unpacked, _later;

    public UpdateViewModel(IHarness harness)
    {
        _harness = harness;
        Automatic = new(harness, "updates.check", "Look for updates", "Asks GitHub for new releases at the start and every few hours, here and in the terminal.", true);
        Previews = new(harness, "updates.previews", "Get preview versions", "New features before their release. Previews are tested less, so something can break.", Updates.Previews(_ => null, AppPaths.Version));
        Previews.PropertyChanged += async (_, _) => await CheckAsync();
        _checks.Tick += async (_, _) => await CheckQuietlyAsync();
        _idle.Tick += (_, _) => RestartWhenIdle();
    }

    /// <summary>Null when the app was not unpacked from a release, so that it only can show where the new one is.</summary>
    public Installation? Installation { get; set; } = Installation.Current;
    public string Version { get; set; } = AppPaths.Version;
    public string? Feed { get; set; }
    /// <summary>What a restart would lose now, or null.</summary>
    public Func<string?> Interruption { get; set; } = () => null;
    /// <summary>Asks the window to close. It then calls <see cref="Launch"/>.</summary>
    public event Action? RestartRequested;

    public ToggleSetting Automatic { get; }
    public ToggleSetting Previews { get; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasUpdate), nameof(Title), nameof(CanInstall), nameof(MustDownload), nameof(Status))] public partial Release? Release { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanInstall), nameof(MustDownload), nameof(IsAvailable), nameof(IsDownloading), nameof(IsWaiting), nameof(Title))] public partial UpdateStep Step { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title))] public partial double Percent { get; private set; }
    [ObservableProperty] public partial string? Error { get; set; }
    [ObservableProperty] public partial string? Reason { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status))] public partial bool IsChecking { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status))] public partial bool WasChecked { get; private set; }
    /// <summary>The card in the sidebar. The settings show an update also after the user put it off.</summary>
    [ObservableProperty] public partial bool IsCardOpen { get; private set; }

    public bool HasUpdate => Release is not null;
    public bool IsAvailable => Step == UpdateStep.Available;
    public bool IsDownloading => Step == UpdateStep.Downloading;
    public bool IsWaiting => Step == UpdateStep.Waiting;
    public bool CanInstall => Step == UpdateStep.Available && Installation is not null && Release?.Archive is not null;
    public bool MustDownload => Step == UpdateStep.Available && !CanInstall;
    public string Title => Step switch
    {
        UpdateStep.Downloading => $"Downloading {Release?.Version}, {Percent:0} %",
        UpdateStep.Waiting => $"TauSharp {Release?.Version} is ready",
        UpdateStep.Restarting => "Restarting",
        _ => $"TauSharp {Release?.Version} is available",
    };
    public string Status => IsChecking ? "Looking for a newer version" : HasUpdate ? $"Version {Release!.Version} is available" : WasChecked ? "This is the latest version" : "";

    /// <summary>Tells how the last update ended and starts to look for the next one.</summary>
    public async Task StartAsync()
    {
        if (Installation is null) return; // A build from source is updated from source.
        Error = Installation.TakeResult();
        if (Error is not null) _harness.Log.Write(LogKind.Notice, LogLevel.Error, Error, "Updating");
        _checks.Start();
        await CheckQuietlyAsync();
        if (Error is not null) IsCardOpen = true;
    }
    public void Stop() { _checks.Stop(); _idle.Stop(); _download?.Cancel(); }

    private async Task CheckQuietlyAsync()
    {
        if (!Updates.Automatic(_harness.GetSetting)) return;
        var before = Error;
        await CheckAsync();
        Error = before; // Without a network there is nothing to tell until the user asks.
    }

    [RelayCommand]
    private async Task CheckAsync()
    {
        if (IsChecking || Step > UpdateStep.Available) return;
        (IsChecking, Error) = (true, null);
        try
        {
            Release? release;
            bool previews;
            // The user can turn the switch while GitHub answers.
            do { previews = Previews.IsOn; release = await Task.Run(() => Updates.CheckAsync(Version, previews, Feed)); } while (previews != Previews.IsOn);
            WasChecked = true;
            Release = release;
            Step = release is null ? UpdateStep.None : UpdateStep.Available;
            IsCardOpen = release is not null && release.Version != _later;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException) { _harness.Log.Handled("Looking for updates", e); Error = $"Could not look for updates: {e.Message}"; }
        finally { IsChecking = false; }
    }

    [RelayCommand] private void Later() { (_later, IsCardOpen) = (Release?.Version, false); }

    [RelayCommand]
    private async Task InstallAsync()
    {
        if (!CanInstall || Release is not { } release || Installation is not { } installation) return;
        var download = _download = new();
        (Step, Percent, Error, IsCardOpen) = (UpdateStep.Downloading, 0, null, true);
        try
        {
            var progress = new Progress<double>(p => Percent = p * 100);
            _unpacked = await Task.Run(() => installation.PrepareAsync(release, progress, download.Token));
            Continue(false);
        }
        catch (OperationCanceledException) { Step = UpdateStep.Available; }
        catch (UpdateException e) { _harness.Log.Write(LogKind.Notice, e, $"Updating to {release.Version}"); (Step, Error) = (UpdateStep.Available, e.Message); }
    }

    [RelayCommand] private void Cancel() { _download?.Cancel(); _idle.Stop(); Step = UpdateStep.Available; }

    /// <summary>Restarts although something is lost.</summary>
    [RelayCommand] private void RestartNow() => Continue(true);

    private void RestartWhenIdle() { if (IsWaiting) Continue(false); }

    private void Continue(bool anyway)
    {
        Reason = Installation!.IsUsedByOthers() ? "TauSharp also runs in another window or terminal. Close it to go on." : anyway ? null : Interruption();
        if (Reason is not null) { Step = UpdateStep.Waiting; _idle.Start(); return; }
        _idle.Stop();
        Step = UpdateStep.Restarting;
        RestartRequested?.Invoke();
    }

    /// <summary>Starts the new version, which waits for this process to end. Call it last.</summary>
    public void Launch() { if (Step == UpdateStep.Restarting && _unpacked is { } u) Installation!.Apply(u, true).Dispose(); }
}
