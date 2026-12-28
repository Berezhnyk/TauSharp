using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.Remote;

namespace TauSharp.Mobile.ViewModels;

public enum Page { Connect, Confirm, Home, All, Archived, Conversation, Threads, Thread, Computer, File }

/// <summary>The app: which page shows, and the connection to the computer, which it keeps up while the app is in front.</summary>
public sealed partial class AppViewModel : ObservableObject
{
    private readonly IPhonePlatform _platform;
    private RemoteClient? _client;
    private CancellationTokenSource? _running;
    private PairingLink? _link;
    private CancellationTokenSource? _pairing;
    private int _view;
    /// <summary>The list that a conversation was opened from.</summary>
    private Page _from = Page.Home;
    /// <summary>The page that the archive was opened from.</summary>
    private Page _beforeArchive = Page.Home;
    private bool _isFirstOverview;

    public AppViewModel(IPhonePlatform platform)
    {
        _platform = platform;
        Files = new(this, platform.FileFolder);
        // Left by the last run of the app.
        Files.DeleteCopies();
        Home = new(this);
        Conversation = new(this);
        try { Computer = platform.Load() is { } saved ? JsonSerializer.Deserialize(saved, RemoteJson.Default.SavedComputer) : null; }
        catch (JsonException) { /* Written by another version. A new code replaces it. */ }
        Page = Computer is null ? Page.Connect : Page.Home;
    }

    public PhoneFiles Files { get; }
    public HomeViewModel Home { get; }
    public ConversationViewModel Conversation { get; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsConnect), nameof(IsConfirm), nameof(IsHome), nameof(IsAll), nameof(IsArchived), nameof(IsConversation), nameof(IsThreads), nameof(IsThread), nameof(IsComputer), nameof(IsFile), nameof(ShowOffline))] public partial Page Page { get; private set; }
    public bool IsConnect => Page == Page.Connect;
    public bool IsConfirm => Page == Page.Confirm;
    public bool IsHome => Page == Page.Home;
    public bool IsAll => Page == Page.All;
    public bool IsArchived => Page == Page.Archived;
    public bool IsConversation => Page == Page.Conversation;
    public bool IsThreads => Page == Page.Threads;
    public bool IsThread => Page == Page.Thread;
    public bool IsComputer => Page == Page.Computer;
    public bool IsFile => Page == Page.File;
    private bool IsInConversation => Page is Page.Conversation or Page.Threads or Page.Thread or Page.File;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ComputerName))] public partial SavedComputer? Computer { get; private set; }
    public string ComputerName => IsDemo ? Demo.Name : Computer?.Name ?? "";
    /// <summary>The computer is made up. It is never saved, so the app starts without it.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ComputerName))] public partial bool IsDemo { get; private set; }
    private Demo? _demo;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowOffline))] public partial bool IsOnline { get; private set; }
    /// <summary>Set after the first try failed, so that a connection that takes a second does not flash a warning.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowOffline))] public partial bool HasFailed { get; private set; }
    public bool ShowOffline => !IsOnline && HasFailed && Page is not (Page.Connect or Page.Confirm);
    [ObservableProperty] public partial string? Problem { get; private set; }
    [ObservableProperty] public partial bool IsPairing { get; private set; }
    [ObservableProperty] public partial string LinkName { get; private set; } = "";
    /// <summary>A short note that goes away by itself.</summary>
    [ObservableProperty] public partial string? Note { get; private set; }
    /// <summary>What can be chosen on the computer. Null when TauSharp there is too old to say.</summary>
    [ObservableProperty] public partial ModelList? Models { get; private set; }
    /// <summary>TauSharp there is older than this app, and lets a phone choose no model.</summary>
    public bool IsOldComputer { get; private set; }
    partial void OnModelsChanged(ModelList? value) => ShowModels();
    private void ShowModels() { Home.ModelsChanged(); Conversation.ModelsChanged(); }

    /// <summary>A list to choose from, in front of the page.</summary>
    [ObservableProperty] public partial SheetViewModel? Sheet { get; private set; }
    public void Show(SheetViewModel sheet) { sheet.Closed += () => { if (Sheet == sheet) Sheet = null; }; Sheet = sheet; }

    // ---- Connection ----

    public void Start() => Resume();

    /// <summary>The app came to the front, or there is a computer now.</summary>
    public void Resume()
    {
        if (Computer is null || _running is not null) return;
        _running = new();
        _ = KeepConnectedAsync(_running.Token);
    }

    /// <summary>The system stops the app soon after it leaves the screen, so it says goodbye first.</summary>
    public void Pause()
    {
        // A made-up computer stays connected.
        if (IsDemo) return;
        _running?.Cancel();
        _running = null;
        Drop();
        HasFailed = false;
    }

    private void Drop()
    {
        _ = _client?.DisposeAsync();
        _client = null;
        IsOnline = false;
        Conversation.Lost();
    }

    private async Task KeepConnectedAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested && Computer is { } computer)
        {
            try
            {
                var (client, now) = await Task.Run(() => RemoteClient.ReconnectAsync(computer, _platform.Name, ct), ct);
                if (ct.IsCancellationRequested) { await client.DisposeAsync(); return; }
                if (!now.Hosts.SequenceEqual(computer.Hosts) || now.Name != computer.Name) Keep(now);
                failures = 0;
                await TalkAsync(client);
            }
            catch (OperationCanceledException) { return; }
            catch (RefusedException e) when (e.Reason is RefusalReason.Removed or RefusalReason.CodeExpired or RefusalReason.Unknown)
            {
                if (ct.IsCancellationRequested) return;
                Forget();
                Problem = $"{computer.Name} no longer knows this phone. Add it again in the settings there.";
                return;
            }
            catch (Exception e) when (e is RefusedException or UnreachableException or ProtocolException or System.Net.Sockets.SocketException or IOException or System.Security.Authentication.AuthenticationException)
            {
                if (ct.IsCancellationRequested) return;
                (Problem, HasFailed) = (Explain(e), true);
                failures++;
            }
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(failures * 2, 10)), ct); } catch (OperationCanceledException) { return; }
        }
    }

    private string Explain(Exception e) => (e as RefusedException)?.Reason switch
    {
        RefusalReason.CodeExpired => "This code no longer works. Show a new one on the computer.",
        RefusalReason.OldPhone => "TauSharp on the computer is newer than this app. Update the app.",
        RefusalReason.OldComputer => "This app is newer than TauSharp on the computer. Update TauSharp there.",
        RefusalReason.Removed => "The computer does not know this phone.",
        _ when !_platform.MayUseNetwork => "This phone does not let TauSharp use the local network. In the phone's settings, allow TauSharp to use nearby devices.",
        _ => "The computer does not answer. Check that it is on, TauSharp is open there, and this phone is in the same Wi-Fi or connected to Tailscale.",
    };

    private async Task TalkAsync(RemoteClient client)
    {
        (_client, IsOnline, HasFailed, Problem, _isFirstOverview) = (client, true, false, null, true);
        // The computer has forgotten what this phone was looking at.
        if (IsInConversation)
        {
            // It never heard of a conversation that has no id yet.
            if (Conversation.Id is not { Length: > 0 } id) GiveUpNew();
            else
            {
                Send(new Open(Conversation.Reopen(NextView()), id));
                if (Page == Page.Thread && Conversation.Thread is { } thread) Send(new OpenThread(thread.Id));
            }
        }
        await Task.Run(() => client.ListenAsync(m => Dispatcher.UIThread.Post(() => { if (_client == client) Receive(m); })));
        // Messages that are already posted come before this, because it runs on the same thread.
        if (_client == client) Drop();
    }

    /// <summary>Sends in the order of the calls. Without a connection, nothing is sent, and the caller keeps what the user wrote.</summary>
    public bool Send(ToComputer message)
    {
        if (_demo is { } demo) { demo.Receive(message); return true; }
        if (_client is not { } client) return false;
        _sending = SendAsync(_sending, client, message);
        return true;
    }
    private Task _sending = Task.CompletedTask;

    private static async Task SendAsync(Task before, RemoteClient client, ToComputer message)
    {
        await before.ConfigureAwait(false);
        try { await client.SendAsync(message).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { /* The listener notices the end too. */ }
    }

    private void Receive(ToPhone message)
    {
        if (message is Overview o)
        {
            if (_isFirstOverview || o.Models is not null) Models = o.Models;
            if (_isFirstOverview && IsOldComputer != o.Models is null) { IsOldComputer = o.Models is null; ShowModels(); }
            _isFirstOverview = false;
            Home.Show(o);
            return;
        }
        if (message is Closed c && c.View == Conversation.View) { if (IsInConversation) Page = _from; Conversation.Clear(); return; }
        if (message is FilePart part) { Files.Receive(part); return; }
        Conversation.Receive(message);
    }

    private void Keep(SavedComputer? computer)
    {
        Computer = computer;
        _platform.Save(computer is null ? null : JsonSerializer.Serialize(computer, RemoteJson.Default.SavedComputer));
    }

    // ---- Pairing ----

    /// <summary>A <c>tausharp:</c> link, from the camera or pasted. It asks first, because any web page can open one.</summary>
    public void OpenLink(string? text)
    {
        if (PairingLink.Parse(text) is not { } link)
        {
            Problem = "This is not a link from TauSharp. Copy it on the computer, under Settings > Phone.";
            if (Computer is null && !IsDemo) Page = Page.Connect;
            return;
        }
        _pairing?.Cancel();
        (_link, LinkName, Problem, Page) = (link, link.Name, null, Page.Confirm);
    }

    /// <summary>While it connects, this only stops that, so that the phone can join the right network and try again.</summary>
    [RelayCommand] private void CancelPairing() { if (IsPairing) { _pairing?.Cancel(); return; } (_link, Problem) = (null, null); Page = Computer is null && !IsDemo ? Page.Connect : Page.Home; }

    [RelayCommand]
    private async Task Pair()
    {
        if (_link is not { } link || IsPairing) return;
        using var pairing = _pairing = new();
        var ct = pairing.Token;
        (IsPairing, Problem) = (true, null);
        try
        {
            await _platform.AskForNetworkAsync();
            // The first connection makes iOS ask for the local network, and fails while the question is open.
            for (var attempt = 0; ; attempt++)
                try
                {
                    var (client, computer) = await Task.Run(() => RemoteClient.PairAsync(link, _platform.Name, ct), ct);
                    if (ct.IsCancellationRequested) { await client.DisposeAsync(); return; }
                    EndDemo();
                    Pause();
                    Keep(computer);
                    _link = null;
                    ForgetWhatShows();
                    Page = Page.Home;
                    var running = _running = new();
                    _ = StayAsync(client, running.Token);
                    return;
                }
                catch (UnreachableException) when (attempt < 2) { await Task.Delay(1500, ct); }
        }
        catch (OperationCanceledException) { /* The user stopped it. */ }
        catch (Exception e) when (e is RefusedException or UnreachableException or ProtocolException or IOException) { Problem = Explain(e); }
        finally { (IsPairing, _pairing) = (false, null); }
    }

    private async Task StayAsync(RemoteClient first, CancellationToken ct) { await TalkAsync(first); await KeepConnectedAsync(ct); }

    [RelayCommand]
    private void Forget()
    {
        EndDemo();
        Pause();
        Keep(null);
        ForgetWhatShows();
        Problem = null;
        Page = Page.Connect;
    }

    [RelayCommand]
    private void StartDemo()
    {
        if (IsDemo || Computer is not null) return;
        ForgetWhatShows();
        Demo? demo = null;
        demo = new(m => Dispatcher.UIThread.Post(() => { if (_demo == demo) Receive(m); }));
        (_demo, IsDemo, IsOnline, Problem, _isFirstOverview, Page) = (demo, true, true, null, true, Page.Home);
        demo.Start();
    }

    private void EndDemo()
    {
        if (_demo is null) return;
        _demo.Dispose();
        (_demo, IsDemo, IsOnline) = (null, false, false);
    }

    private void ForgetWhatShows()
    {
        (Sheet, IsOldComputer, Models, _from) = (null, false, null, Page.Home);
        Home.Clear();
        Conversation.Clear();
        Files.DeleteCopies();
    }

    // ---- Pages ----

    private int NextView() => ++_view;

    public void Open(Row row)
    {
        Conversation.Begin(NextView(), row.Id, row.Title);
        Send(new Open(Conversation.View, row.Id));
        (_from, Page) = (Page is Page.All or Page.Archived ? Page : Page.Home, Page.Conversation);
    }

    /// <summary>Starts a conversation with its first message. Returns false without a connection.</summary>
    public bool StartNew(string? folder, string text, string? model, string? effort)
    {
        if (!IsOnline) return false;
        Send(Conversation.BeginNew(NextView(), folder, text, model, effort));
        (_from, Page) = (Page.Home, Page.Conversation);
        return true;
    }

    /// <summary>The computer never heard of the new conversation, so its message goes back to where the user wrote it.</summary>
    private void GiveUpNew()
    {
        Home.Draft = Unheard.Join(Conversation.Draft, Home.Draft);
        Conversation.Clear();
        Page = Page.Home;
    }

    public void ShowHome() => Page = Page.Home;
    [RelayCommand] private void ShowAll() => Page = Page.All;
    [RelayCommand] private void ShowArchived() => (_beforeArchive, Page) = (Page, Page.Archived);
    [RelayCommand] private void ShowComputer() => Page = Page.Computer;
    [RelayCommand] private void ShowThreads() => Page = Page.Threads;
    public void ShowThread(int id) { Conversation.BeginThread(id); Send(new OpenThread(id)); Page = Page.Thread; }

    /// <summary>The text file that is open.</summary>
    [ObservableProperty] public partial TextFileViewModel? TextFile { get; private set; }

    /// <summary>Text shows here, and the system shows everything else.</summary>
    public void ShowFile(SharedFile file, string path)
    {
        try { if (file.IsText && TextFileViewModel.Read(file, path) is { } text) { (TextFile, Page) = (text, Page.File); return; } }
        catch (IOException) { Tell("This file could not be read."); return; }
        _platform.Show(path);
    }

    /// <summary>The system saves, sends or prints the text file.</summary>
    [RelayCommand] private void ShareFile() { if (TextFile is { } f) _platform.Share(f.Path); }

    /// <summary>Returns false on the first page, where the system decides what going back means.</summary>
    public bool GoBack()
    {
        if (Sheet is not null) { Sheet = null; return true; }
        switch (Page)
        {
            case Page.Confirm: CancelPairing(); return true;
            case Page.Conversation: Send(new Leave()); Conversation.Clear(); Page = _from; return true;
            case Page.Threads: Page = Page.Conversation; return true;
            case Page.File: (TextFile, Page) = (null, Page.Conversation); return true;
            case Page.Thread: Send(new OpenThread(null)); Page = Page.Threads; return true;
            case Page.Archived: Page = _beforeArchive; return true;
            case Page.All: Page = Page.Home; return true;
            case Page.Computer: Page = Page.Home; return true;
            default: return false;
        }
    }
    [RelayCommand] private void Back() => GoBack();

    private int _notes;
    public async void Tell(string note)
    {
        var mine = ++_notes;
        Note = note;
        await Task.Delay(1800);
        if (mine == _notes) Note = null;
    }
}
