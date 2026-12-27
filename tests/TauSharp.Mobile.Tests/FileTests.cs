using TauSharp.Desktop.Hosting;
using TauSharp.Mobile.ViewModels;
using TauSharp.Remote;
using Page = TauSharp.Mobile.ViewModels.Page;
using ResultFile = TauSharp.Desktop.ViewModels.ResultFile;

namespace TauSharp.Mobile.Tests;

/// <summary>Files on the computer, opened on the phone.</summary>
public sealed class FileTests
{
    private static async Task<IReadOnlyList<FileCard>> AnswerAsync(Pair p, string answer)
    {
        p.Model.Reply(answer);
        p.Write("Make it");
        await p.Until(() => p.Open.Items.LastOrDefault() is FilesItem { Cards.Count: > 0 }, "the files");
        return ((FilesItem)p.Open.Items[^1]).Cards;
    }

    private static string Put(Pair p, string name, byte[]? data = null)
    {
        // A conversation without a folder works in one of its own.
        var path = Path.Combine(p.Cwd, name);
        if (data is null) File.Copy(Path.Combine(AppContext.BaseDirectory, "Samples", name), path); else File.WriteAllBytes(path, data);
        return path;
    }

    private static void InShop(Pair p) { p.Tap("Choose a folder"); p.Tap("shop"); }

    private static async Task StartAsync(Pair p)
    {
        await p.Desk.StartAsync();
        await p.Desk.NewSessionAsync(p.Cwd);
        await p.ConnectAsync();
        InShop(p);
    }

    [Theory, InlineData(false), InlineData(true)]
    public Task Files_of_an_answer_open_on_the_phone(bool dark) => TestApp.Run(async () =>
    {
        var name = dark ? "dark" : "light";
        await using var p = new Pair(dark);
        var chart = Put(p, "chart.png");
        var report = Put(p, "report.pdf");
        Put(p, "plan.docx");
        Put(p, "notes.md", "# Notes\n\nThe **total** is rounded once per line.\n\n- Größe\n- Farbe"u8.ToArray());
        Put(p, "Cart.cs", "// Each line is rounded already.\nreturn sum;\n"u8.ToArray());
        await StartAsync(p);
        var cards = await AnswerAsync(p, "Here is `chart.png`, with [the report](report.pdf), `plan.docx` and `notes.md`. The rounding is in [the cart](Cart.cs:2), and [this one](gone.pdf) is gone.");
        Assert.Equal(["chart.png", "report.pdf", "plan.docx", "notes.md"], cards.Select(c => c.Name));
        Assert.DoesNotContain(p.Cwd, string.Concat(cards.Select(c => c.File)));
        await p.Until(() => cards[0].HasThumbnail, "the small picture");
        await p.ShotAsync($"files-{name}");

        p.Tap("Open chart.png");
        await p.Until(() => p.Shown.Count == 1, "the picture");
        Assert.Equal(File.ReadAllBytes(chart), File.ReadAllBytes(p.Shown[0]));
        Assert.Equal("chart.png", Path.GetFileName(p.Shown[0]));
        p.Tap("the report");
        await p.Until(() => p.Shown.Count == 2, "the file behind the link");
        Assert.Equal(File.ReadAllBytes(report), File.ReadAllBytes(p.Shown[1]));

        p.Tap("Open notes.md");
        await p.Until(() => p.Phone.Page == Page.File, "the notes");
        Assert.Contains("Größe", p.Phone.TextFile!.Text);
        await p.ShotAsync($"file-notes-{name}");
        p.Tap("Save or send");
        Assert.Equal("notes.md", Path.GetFileName(p.Shown[2]));
        p.Tap("Back");
        Assert.Equal(Page.Conversation, p.Phone.Page);
        p.Tap("the cart");
        await p.Until(() => p.Phone.Page == Page.File, "the source code");
        await p.ShotAsync($"file-code-{name}");
        p.Tap("Back");
        p.Tap("this one");
        await p.Until(() => p.Phone.Note == "There is no such file on the computer.", "the note");

        // Changed on the computer, the new version comes. Without a connection, the copy opens.
        File.AppendAllText(report, "more");
        p.Tap("Open report.pdf");
        await p.Until(() => p.Shown.Count == 4, "the new version");
        Assert.Equal(File.ReadAllBytes(report), File.ReadAllBytes(p.Shown[3]));
        File.Delete(Path.Combine(p.Cwd, "plan.docx"));
        p.Tap("Open plan.docx");
        await p.Until(() => p.Phone.Note == "This file no longer exists on the computer.", "the note");
        await p.Desk.Phones.SetAsync(false);
        await p.Until(() => p.Phone.ShowOffline, "the phone to notice");
        p.Tap("Open report.pdf");
        Assert.Equal(5, p.Shown.Count);
        p.Tap("Open plan.docx");
        Assert.StartsWith("Not connected.", p.Phone.Note);

        p.Phone.ForgetCommand.Execute(null);
        Assert.False(Directory.Exists(p.Copies));
    });

    [Fact]
    public Task A_large_file_stops_and_goes_on_where_it_was() => TestApp.Run(async () =>
    {
        await using var p = new Pair();
        var data = new byte[60_000_000];
        new Random(1).NextBytes(data);
        Put(p, "clip.mp4", data);
        await StartAsync(p);
        var card = (await AnswerAsync(p, "The video is `clip.mp4`.")).Single();
        long Have() => Directory.Exists(p.Copies) ? Directory.EnumerateFiles(p.Copies, "clip.mp4", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0;
        p.Tap("Open clip.mp4");
        await p.Until(() => Have() > 1_000_000, "the first pieces");
        p.Tap("Open clip.mp4");
        Assert.False(card.IsLoading);
        var stopped = Have();
        Assert.InRange(stopped, 1_000_000, data.Length - 1);

        // The connection ends on the way. A message still gets through while it loads.
        p.Tap("Open clip.mp4");
        await p.Until(() => Have() > stopped + 1_000_000, "more pieces");
        p.Phone.Pause();
        Assert.Equal("Waiting for the computer", card.Line);
        await p.ShotAsync("file-waiting");
        p.Phone.Resume();
        await p.Until(() => p.Shown.Count == 1, "all of it");
        Assert.False(card.IsLoading);
        Assert.Equal(data, File.ReadAllBytes(p.Shown[0]));

        // The next start of the app deletes the copies.
        p.Restart();
        Assert.False(Directory.Exists(p.Copies));
    });

    [Fact]
    public void Pieces_belong_to_one_version_of_a_file()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, new byte[FilePart.Length + 10]);
            var file = new ResultFile(path);
            var first = FileParts.Read(file, new("x"));
            Assert.Equal((0, FilePart.Length + 10, FilePart.Length), (first.From, first.Size, first.Data.Length));
            Assert.Equal(10, FileParts.Read(file, new("x", FilePart.Length, first.Stamp)).Data.Length);
            Assert.Empty(FileParts.Read(file, new("x", first.Size, first.Stamp)).Data);
            Assert.Equal(0, FileParts.Read(file, new("x", 5, "another")).From);
            Assert.Equal(0, FileParts.Read(file, new("x", -5, first.Stamp)).From);
            Assert.NotNull(FileParts.Read(file, new("x", Small: true)).Problem);
            Assert.NotNull(FileParts.Read(null, new("x")).Problem);
        }
        finally { File.Delete(path); }
    }
}
