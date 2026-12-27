using System.Collections.ObjectModel;
using System.Security.Cryptography;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.Ai;
using TauSharp.Desktop.Hosting;

namespace TauSharp.Desktop.ViewModels;

/// <summary>A file, or a picture that exists only in the conversation, that opens in the app.</summary>
public sealed partial class ResultFile : ObservableObject
{
    private readonly ImageContent? _content;
    private string? _path;

    public ResultFile(string path)
    {
        (_path, Name, Kind) = (path, System.IO.Path.GetFileName(path), ResultFiles.KindOf(path));
        try { Detail = $"{ResultFiles.Describe(Kind, path)} · {ResultFiles.Size(new FileInfo(path).Length)}"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Detail = ResultFiles.Describe(Kind, path); }
    }

    public ResultFile(ImageContent content, string name) => (_content, Name, Kind, Detail) = (content, name, FileKind.Picture, "Image");

    public string Name { get; }
    /// <summary>For a phone. It stays the same when the conversation is opened again, and does not tell the path.</summary>
    public string Id => field ??= "f" + PhoneSession.Hash(_content?.Data ?? _path!);
    /// <summary>The name with an ending that says what it is, which a picture from the conversation does not have by itself.</summary>
    public string FileName => _content is null ? Name : $"{Name}.{Ending}";
    private string Ending => _content!.MimeType.Split('/')[^1] switch { "jpeg" => "jpg", "gif" => "gif", "webp" => "webp", _ => "png" };
    /// <summary>The name with the folder, where a list shows it that way.</summary>
    public string? Label { get; init; }
    public string Detail { get; }
    public FileKind Kind { get; }
    public string Icon => ResultFiles.IconOf(Kind);
    public string Tip => _path ?? Name;
    /// <summary>What the arrow keys go through once this file is open.</summary>
    public IReadOnlyList<ResultFile> Siblings { get; set; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasThumbnail))] public partial Bitmap? Thumbnail { get; private set; }
    public bool HasThumbnail => Thumbnail is not null;

    /// <summary>The path of the file. A picture from the conversation is saved first.</summary>
    public string Locate()
    {
        if (_path is not null) return _path;
        var data = Convert.FromBase64String(_content!.Data);
        var file = Path.Combine(ResultFiles.Scratch, $"{Convert.ToHexString(SHA256.HashData(data))[..12].ToLowerInvariant()}.{Ending}");
        if (!File.Exists(file)) File.WriteAllBytes(file, data);
        return _path = file;
    }

    /// <summary>Reads a small version of a picture. Safe to call on any thread.</summary>
    public void LoadThumbnail()
    {
        if (Kind != FileKind.Picture || Thumbnail is not null) return;
        try
        {
            using Stream s = _content is { } c ? new MemoryStream(Convert.FromBase64String(c.Data)) : new FileStream(_path!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var small = Bitmap.DecodeToWidth(s, 480);
            Dispatcher.UIThread.Post(() => Thumbnail = small);
        }
        catch (Exception) { /* A format that Skia cannot read has a card without a picture. */ }
    }

    public static IReadOnlyList<ResultFile> From(IEnumerable<ImageContent> images, string name)
    {
        var all = images.Select((c, i) => new ResultFile(c, i == 0 ? name : $"{name} {i + 1}")).ToList();
        foreach (var f in all) f.Siblings = all;
        if (all.Count > 0) _ = Task.Run(() => all.ForEach(f => f.LoadThumbnail()));
        return all;
    }
}

/// <summary>What a run of the agent looked at and made, from which its results are taken when it is over.</summary>
public sealed class RunTrace
{
    /// <summary>A command says at its end what it wrote.</summary>
    private const int MaxOutput = 20_000;
    private string _answer = "";
    private readonly List<string> _written = [];
    private readonly List<(string Text, DateTime Since)> _shell = [];
    private readonly List<ImageContent> _pictures = [];

    /// <summary>Whether anything here looks like a result. Only the disk tells whether it is there.</summary>
    public bool MayHaveFiles => _pictures.Count > 0 || _written.Any(ResultFiles.IsResult) || ResultFiles.Mentioned(_answer).Count > 0 || _shell.Any(s => ResultFiles.Mentioned(s.Text).Any(ResultFiles.IsFinished));

    /// <summary>Only the last text counts as the answer. Earlier ones say what the agent is about to read.</summary>
    public void Add(AssistantMessage message)
    {
        if (message.Content.OfType<TextContent>().Where(t => !string.IsNullOrWhiteSpace(t.Text)).ToList() is { Count: > 0 } texts) _answer = string.Join("\n", texts.Select(t => t.Text));
        // File systems keep times in steps of up to two seconds.
        var since = DateTimeOffset.FromUnixTimeMilliseconds(message.Timestamp).UtcDateTime.AddSeconds(-2);
        foreach (var call in message.Content.OfType<ToolCall>())
            if (call.Name == "write" && call.Arguments["path"].Str() is { } path) _written.Add(path);
            else if (call.Name is "bash" or "powershell" && call.Arguments["command"].Str() is { } command) _shell.Add((command, since));
    }

    public void Add(ToolResultMessage result)
    {
        if (result.IsError) return;
        if (result.ToolName is "bash" or "powershell") _shell.Add((result.Content.PlainText() is { Length: > MaxOutput } all ? all[^MaxOutput..] : result.Content.PlainText(), _shell.Count > 0 ? _shell[^1].Since : DateTime.UtcNow));
        // Reading a picture or the screen is work. A picture from any other tool is what the tool was called for.
        else if (result.ToolName is not ("read" or "screen" or "computer")) _pictures.AddRange(result.Content.OfType<ImageContent>());
    }

    /// <summary>Finds the files on the disk, so this can take a moment.</summary>
    public IReadOnlyList<ResultFile> Collect(string cwd)
    {
        var found = new List<string>();
        void Take(string? path) { if (path is not null && !found.Contains(path, OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase)) found.Add(path); }

        var made = _written.Where(ResultFiles.IsResult).Select(p => ResultFiles.Find(p, cwd))
            .Concat(_shell.SelectMany(s => ResultFiles.Mentioned(s.Text).Where(ResultFiles.IsFinished).Select(p => ResultFiles.Find(p, cwd)).Where(p => p is not null && File.GetLastWriteTimeUtc(p) >= s.Since)))
            .OfType<string>().Distinct().ToList();
        // The answer often gives only the name of a file that a command wrote elsewhere.
        foreach (var p in ResultFiles.Mentioned(_answer)) Take(ResultFiles.Find(p, cwd) ?? made.FirstOrDefault(m => Path.GetFileName(m) == Path.GetFileName(p)));
        foreach (var p in made) Take(p);
        return [.. found.Select(p => new ResultFile(p)), .. _pictures.Select((c, i) => new ResultFile(c, _pictures.Count == 1 ? "Image" : $"Image {i + 1}"))];
    }
}

/// <summary>The images, videos and documents that an answer brought, as cards below it.</summary>
public sealed partial class FilesItem : TranscriptItem
{
    private const int Few = 12;
    private IReadOnlyList<ResultFile> _all = [];

    /// <summary>Pictures come first and show themselves. Everything else has a card with its name.</summary>
    public ObservableCollection<ResultFile> Pictures { get; } = [];
    public ObservableCollection<ResultFile> Documents { get; } = [];
    public IEnumerable<ResultFile> Files => Pictures.Concat(Documents);
    private int _shown;
    [ObservableProperty] public partial bool HasFiles { get; private set; }
    [ObservableProperty] public partial int HiddenCount { get; private set; }
    public IReadOnlyList<ResultFile> All => _all;

    /// <summary>Stays out of sight until the files are found.</summary>
    public FilesItem(RunTrace run, string cwd) => _ = LoadAsync(run, cwd);

    private async Task LoadAsync(RunTrace run, string cwd)
    {
        var all = await Task.Run(() => run.Collect(cwd));
        _all = [.. all.OrderBy(f => f.Kind == FileKind.Picture ? 0 : 1)];
        foreach (var f in _all) f.Siblings = _all;
        Show(Few);
    }

    [RelayCommand] private void ShowAll() => Show(int.MaxValue);

    private void Show(int count)
    {
        var next = _all.Skip(_shown).Take(count - _shown).ToList();
        foreach (var f in next) (f.Kind == FileKind.Picture ? Pictures : Documents).Add(f);
        _shown += next.Count;
        (HasFiles, HiddenCount) = (_shown > 0, _all.Count - _shown);
        _ = Task.Run(() => next.ForEach(f => f.LoadThumbnail()));
    }
}

/// <summary>The files that are open in the viewer, one at a time.</summary>
public sealed partial class FileViewerViewModel(IReadOnlyList<ResultFile> files, int index) : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Current), nameof(Position), nameof(CanLaunch))] public partial int Index { get; private set; } = index;
    public ResultFile Current => files[Index];
    public bool HasSeveral => files.Count > 1;
    public string Position => $"{Index + 1} of {files.Count}";
    public bool CanLaunch => ResultFiles.CanLaunch(Current.Tip);
    [RelayCommand] private void Next() => Index = (Index + 1) % files.Count;
    [RelayCommand] private void Previous() => Index = (Index + files.Count - 1) % files.Count;
}
