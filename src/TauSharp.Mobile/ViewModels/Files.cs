using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.Remote;

namespace TauSharp.Mobile.ViewModels;

/// <summary>A file on the computer, as a card. The same file has the same card wherever it shows up.</summary>
public sealed partial class FileCard(PhoneFiles files, SharedFile file) : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Name), nameof(Icon), nameof(Line))] public partial SharedFile File { get; set; } = file;
    public string Name => File.Name;
    public string Icon => File.Icon;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasThumbnail), nameof(ShowsLine))] public partial Bitmap? Thumbnail { get; set; }
    public bool HasThumbnail => Thumbnail is not null;
    /// <summary>How far loading is. Null while nothing loads, or not for long enough to say so.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Line), nameof(IsLoading), nameof(ShowsLine))] public partial string? Progress { get; set; }
    public bool IsLoading => Progress is not null;
    public string Line => Progress ?? File.Detail;
    /// <summary>A picture says enough by itself.</summary>
    public bool ShowsLine => !HasThumbnail || IsLoading;
    /// <summary>Opens the file, or stops loading it.</summary>
    [RelayCommand] private void Open() => files.Tap(this);
}

/// <summary>Gets files from the computer, one at a time, and keeps copies until the app starts again.</summary>
public sealed class PhoneFiles(AppViewModel app, string folder)
{
    /// <summary>This much is on its way at once, so that a connection with long ways is still fast.</summary>
    private const int Ahead = 4 * FilePart.Length;
    private static readonly TimeSpan Quick = TimeSpan.FromMilliseconds(300);

    private sealed class Copy(string path)
    {
        public string Path => path;
        public string? Stamp { get; set; }
        public long Have { get; set; }
        public long Size { get; set; } = -1;
        public bool IsWhole => Have == Size && File.Exists(path);
    }

    private readonly Dictionary<string, FileCard> _cards = [];
    private readonly Dictionary<string, Copy> _copies = [];
    private FileCard? _loading;
    /// <summary>Pictures whose small version was asked for.</summary>
    private readonly HashSet<string> _pictures = [];
    private bool _hasAnswer;
    private long _asked;

    public FileCard Card(SharedFile file)
    {
        if (!_cards.TryGetValue(file.Id, out var card)) return _cards[file.Id] = new(this, file);
        card.File = file;
        return card;
    }

    /// <summary>Asks for the small version of a picture that is about to show.</summary>
    public void Show(FileCard card) { if (card is { File.IsPicture: true, HasThumbnail: false } && !_pictures.Contains(card.File.Id) && app.Send(new GetFile(card.File.Id, Small: true))) _pictures.Add(card.File.Id); }

    public void Tap(FileCard card)
    {
        if (_loading == card) Stop(); else Open(card);
    }

    public void Open(FileCard card)
    {
        if (_loading == card) return;
        Stop();
        if (!app.IsOnline)
        {
            if (_copies.TryGetValue(card.File.Id, out var copy) && copy.IsWhole) app.ShowFile(card.File, copy.Path);
            else app.Tell("Not connected. The file is on the computer.");
            return;
        }
        _loading = card;
        Ask();
        _ = SayAsync(card);
    }

    /// <summary>Most files are there before anyone could read that they load.</summary>
    private async Task SayAsync(FileCard card) { await Task.Delay(Quick); if (_loading == card) Say(); }
    private void Say()
    {
        var copy = CopyOf(_loading!.File);
        _loading.Progress = !app.IsOnline ? "Waiting for the computer" : _hasAnswer && copy.Size > 0 ? $"Loading, {100 * copy.Have / copy.Size} %. Tap to stop" : "Loading. Tap to stop";
    }

    /// <summary>What has arrived stays, and the next try goes on from there.</summary>
    public void Stop()
    {
        if (_loading is { } card) card.Progress = null;
        _loading = null;
    }

    /// <summary>The connection ended. Loading goes on when the computer tells about the file again.</summary>
    public void Lost() { _hasAnswer = false; _pictures.Clear(); if (_loading is not null) Say(); }

    /// <summary>The conversation is back, and its files can be asked for again.</summary>
    public void Resume(IEnumerable<FileCard> shown)
    {
        foreach (var card in shown) { Show(card); if (card == _loading && !_hasAnswer) { Ask(); if (card.IsLoading) Say(); } }
    }

    private Copy CopyOf(SharedFile file)
    {
        if (_copies.TryGetValue(file.Id, out var copy)) return copy;
        // The name shows as the title and tells what the file is. It must not lead out of the folder.
        var name = string.Concat(file.Name.Select(c => c is '/' or '\\' || char.IsControl(c) ? '_' : c)).TrimStart('.');
        return _copies[file.Id] = new(Path.Combine(folder, string.Concat(file.Id.Where(char.IsAsciiLetterOrDigit)), name.Length > 0 ? name : "File"));
    }

    /// <summary>The first piece says which version of the file there is, so nothing else is asked for until it is here.</summary>
    private void Ask()
    {
        var copy = CopyOf(_loading!.File);
        // The system may have made room.
        if (copy.Have > 0 && !File.Exists(copy.Path)) copy.Have = 0;
        _hasAnswer = false;
        app.Send(new GetFile(_loading.File.Id, copy.Have, copy.Stamp));
    }

    public void Receive(FilePart part)
    {
        if (part.Small)
        {
            if (part.Problem is null && _cards.TryGetValue(part.File, out var pictured))
                try { pictured.Thumbnail = new(new MemoryStream(part.Data)); } catch (Exception) { /* The card shows its name instead. */ }
            return;
        }
        // What was asked for before a stop can still arrive.
        if (_loading is not { } card || card.File.Id != part.File) return;
        if (part.Problem is not null) { Fail(part.Problem); return; }
        var copy = CopyOf(card.File);
        if (part.Stamp != copy.Stamp)
        {
            if (_hasAnswer) { copy.Stamp = null; Fail("The file changed while it was loading. Open it again."); return; }
            if (part.From != 0) return;
            (copy.Stamp, copy.Have) = (part.Stamp, 0);
        }
        if (part.From != copy.Have) return;
        copy.Size = part.Size;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(copy.Path)!);
            using var s = new FileStream(copy.Path, FileMode.OpenOrCreate, FileAccess.Write);
            s.SetLength(copy.Have);
            s.Position = copy.Have;
            s.Write(part.Data);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Fail("The file could not be saved on this phone. It may be full."); return; }
        copy.Have += part.Data.Length;
        _asked = _hasAnswer ? Math.Max(_asked, copy.Have) : copy.Have;
        _hasAnswer = true;
        if (copy.Have >= copy.Size) { Stop(); app.ShowFile(card.File, copy.Path); return; }
        for (; _asked < copy.Size && _asked - copy.Have < Ahead; _asked += FilePart.Length) app.Send(new GetFile(part.File, _asked, copy.Stamp));
        if (card.IsLoading) Say();
    }

    private void Fail(string problem) { Stop(); app.Tell(problem); }

    /// <summary>The conversation was closed.</summary>
    public void Leave() { Stop(); _cards.Clear(); _pictures.Clear(); }

    /// <summary>Copies stay on the phone only while the app knows what they are.</summary>
    public void DeleteCopies()
    {
        Leave();
        _copies.Clear();
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* The system empties this folder too. */ }
    }
}

/// <summary>Text or source code, which the app shows itself. The system would show Markdown as plain text and guess the encoding.</summary>
public sealed class TextFileViewModel(SharedFile file, string path, string text, bool isCut)
{
    private const int MaxText = 100_000;
    public string Name => file.Name;
    public string Detail => isCut ? $"{file.Detail}, the beginning" : file.Detail;
    public string Path => path;
    public string Text => text;
    public string Language => System.IO.Path.GetExtension(file.Name).TrimStart('.');

    /// <summary>Null when it is not text after all.</summary>
    public static TextFileViewModel? Read(SharedFile file, string path)
    {
        using var reader = new StreamReader(path);
        var buffer = new char[MaxText];
        var n = reader.ReadBlock(buffer);
        return buffer.AsSpan(0, Math.Min(n, 8000)).Contains('\0') ? null : new(file, path, new(buffer, 0, n), reader.Peek() >= 0);
    }
}
