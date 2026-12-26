using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.Desktop.Hosting;
using TauSharp.Remote;

namespace TauSharp.Desktop.ViewModels;

public sealed record PhoneRow(KnownPhone Phone, bool IsConnected)
{
    public string Name => Phone.Name;
    public string Status => IsConnected ? "Connected" : $"Last seen {ProjectViewModel.When(Phone.SeenAt)}";
}

/// <summary>Settings > Phone: turns the connection on, shows the code for a new phone and lists the ones that may connect.</summary>
public sealed partial class PhoneViewModel : ObservableObject
{
    private readonly PhoneBridge _bridge;
    private DispatcherTimer? _expiry;

    public PhoneViewModel(PhoneBridge bridge)
    {
        _bridge = bridge;
        bridge.Changed += Refresh;
        bridge.Paired += p => { HideCode(); Added = $"{p.Name} is connected."; };
        Refresh();
    }

    public ObservableCollection<PhoneRow> Phones { get; } = [];
    [ObservableProperty] public partial bool HasPhones { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }
    [ObservableProperty] public partial string? Added { get; private set; }
    /// <summary>What the QR code says. Null while none is shown.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasCode), nameof(CanAdd))] public partial string? Code { get; private set; }
    [ObservableProperty] public partial string? Reach { get; private set; }
    public bool HasCode => Code is not null;
    public bool CanAdd => IsOn && Code is null;

    public bool IsOn { get => _bridge.IsOn; set { if (value != _bridge.IsOn) _ = SwitchAsync(value); } }

    private async Task SwitchAsync(bool on)
    {
        HideCode();
        Added = null;
        await _bridge.SetAsync(on);
        if (on && _bridge.IsOn && !HasPhones) ShowCode();
    }

    private void Refresh()
    {
        var rows = _bridge.Phones.Select(p => new PhoneRow(p, _bridge.IsConnected(p))).ToList();
        if (!Phones.SequenceEqual(rows)) { Phones.Clear(); foreach (var r in rows) Phones.Add(r); }
        HasPhones = rows.Count > 0;
        Error = _bridge.Error;
        OnPropertyChanged(nameof(IsOn));
        OnPropertyChanged(nameof(CanAdd));
    }

    [RelayCommand]
    private void ShowCode()
    {
        HideCode();
        Added = null;
        var hosts = Network.Hosts();
        if (_bridge.NewLink(hosts) is not { } link) return;
        Code = link.ToString();
        Reach = Network.HasTailscale(hosts) ? "Works in this network, and anywhere over Tailscale." : "Works while your phone is in the same Wi-Fi. For everywhere else, install Tailscale on both and show a new code.";
        _expiry = new(RemoteServer.CodeLasts, DispatcherPriority.Background, (_, _) => HideCode());
        _expiry.Start();
    }

    [RelayCommand]
    public void HideCode()
    {
        _expiry?.Stop();
        if (Code is null) return;
        Code = null;
        _bridge.CancelLink();
    }

    [RelayCommand] private void Remove(PhoneRow row) => _bridge.Remove(row.Phone);
}
