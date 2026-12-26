using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using TauSharp.Ai;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;
using TauSharp.Desktop.Views;
using TauSharp.Ui;

namespace TauSharp.Desktop.Tests;

/// <summary>Images, videos and documents that an answer brought, and the viewer that opens them.</summary>
public sealed class FileTests
{
    private static string Sample(string name) => Path.Combine(AppContext.BaseDirectory, "Samples", name);

    private static async Task<FilesItem> AnswerAsync(Desk d, string answer)
    {
        d.Model.Reply(answer);
        d.Send("Make it");
        await d.Until(() => d.Session.Items.OfType<TextItem>().Any(t => t.Text == answer), "the answer");
        await d.Idle();
        await d.Until(() => d.Session.Items.LastOrDefault() is FilesItem { HasFiles: true }, "the files");
        return (FilesItem)d.Session.Items[^1];
    }

    private static async Task<T> ShownAsync<T>(Desk d) where T : class
    {
        var viewer = await d.FindAsync<FileViewer>("FileViewer");
        await d.Until(() => viewer.Shown is not null, "the file");
        return Assert.IsType<T>(viewer.Shown, false);
    }

    private static void Press(Desk d, Key key, RawInputModifiers with = RawInputModifiers.None) => d.Window.KeyPress(key, with, PhysicalKey.None, null);

    [Fact]
    public void Paths_are_found_in_text()
    {
        Assert.Equal(["out/chart.png", "my report.pdf", "a b.docx", "clip.mp4", "/tmp/x/y.csv", @"C:\Users\me\plan.xlsx"],
            ResultFiles.Mentioned("""See [the chart](out/chart.png), `my report.pdf` and "a b.docx". **Also** clip.mp4, saved to /tmp/x/y.csv. Then C:\Users\me\plan.xlsx! Not https://example.com/logo.png or `src/App.cs`."""));
        Assert.Null(ResultFiles.Find(@"\\server\share\a.png", "/"));
        Assert.Null(ResultFiles.Find("//server/share/a.png", "/"));
        Assert.Null(ResultFiles.Find("missing.png", Path.GetTempPath()));
    }

    [Theory, InlineData(AppTheme.Light), InlineData(AppTheme.Dark)]
    public Task An_answer_shows_its_files_and_they_open(AppTheme theme) => TestApp.Run(async () =>
    {
        await using var d = new Desk(theme: theme);
        await d.Main.NewSessionAsync(d.Cwd);
        Directory.CreateDirectory(Path.Combine(d.Cwd, "out"));
        foreach (var f in new[] { "chart.png", "report.pdf", "plan.docx", "budget.xlsx", "slides.pptx", "spin.gif" }) File.Copy(Sample(f), Path.Combine(d.Cwd, "out", f));
        File.WriteAllText(Path.Combine(d.Cwd, "notes.md"), "# Notes\n\nSome **text**.");
        var item = await AnswerAsync(d, "Here is `out/chart.png`, with [the report](out/report.pdf), `out/plan.docx`, `out/budget.xlsx`, `out/slides.pptx`, `out/spin.gif` and `notes.md`. Nothing is in `gone.png`.");
        Assert.Equal(["chart.png", "spin.gif", "report.pdf", "plan.docx", "budget.xlsx", "slides.pptx", "notes.md"], item.Files.Select(f => f.Name));
        await d.Until(() => item.Pictures[0].HasThumbnail, "the small picture");
        await d.ShotAsync($"files-{theme}");

        var card = d.Window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("file"));
        card.Focus();
        card.Command!.Execute(card.CommandParameter);
        var picture = await ShownAsync<PictureView>(d);
        Assert.Equal(1, picture.Zoom);
        await d.ShotAsync($"file-picture-{theme}");
        Press(d, Key.Add);
        Assert.Equal(1.25, picture.Zoom);
        Press(d, Key.D0);
        Assert.Equal(1, picture.Zoom);

        Press(d, Key.Right);
        await ShownAsync<PictureView>(d);
        Press(d, Key.Right);
        var pdf = await ShownAsync<PdfView>(d);
        await d.Until(() => pdf.Drawn > 0, "the first page");
        Assert.Equal((12, 1), (pdf.PageCount, pdf.Page));
        Assert.True(pdf.Drawn < 6);
        await d.ShotAsync($"file-pdf-{theme}");
        Press(d, Key.End);
        await d.Until(() => pdf.Page >= 11, "the last page");

        d.Main.Viewer!.NextCommand.Execute(null);
        await ShownAsync<ScrollViewer>(d);
        await d.ShotAsync($"file-word-{theme}");
        d.Main.Viewer.NextCommand.Execute(null);
        await ShownAsync<SheetView>(d);
        await d.ShotAsync($"file-excel-{theme}");
        d.Main.Viewer.NextCommand.Execute(null);
        await ShownAsync<ScrollViewer>(d);
        await d.ShotAsync($"file-slides-{theme}");
        d.Main.Viewer.NextCommand.Execute(null);
        await ShownAsync<ScrollViewer>(d);
        await d.ShotAsync($"file-markdown-{theme}");

        Press(d, Key.Escape);
        Assert.Null(d.Main.Viewer);
        await d.Until(() => card.IsFocused, "the keyboard to return to the card");
    });

    [Fact]
    public Task What_a_run_made_is_shown_without_being_mentioned() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        await d.Main.NewSessionAsync(d.Cwd);
        File.Copy(Sample("chart.png"), Path.Combine(d.Cwd, "old.png"));
        File.SetLastWriteTimeUtc(Path.Combine(d.Cwd, "old.png"), DateTime.UtcNow.AddDays(-1));
        var source = Sample("chart.png").Replace('\\', '/');
        d.Model.Call("bash", new JsonObject { ["command"] = $"cat old.png > /dev/null; mkdir -p out; cat '{source}' > out/new.png" })
            .Call("write", new JsonObject { ["path"] = "summary.html", ["content"] = "<h1>Done</h1>" })
            .Call("write", new JsonObject { ["path"] = "app.py", ["content"] = "print(1)" });
        var item = await AnswerAsync(d, "All done.");
        Assert.Equal(["new.png", "summary.html"], item.Files.Select(f => f.Name));

        // The same files are there when the session is opened again.
        await d.Until(() => d.Main.AllRows.Single().Saved is not null, "the saved session");
        await d.Main.CloseSessionCommand.ExecuteAsync(d.Main.AllRows.Single());
        await d.Main.OpenCommand.ExecuteAsync(d.Main.AllRows.Single());
        await d.Until(() => d.Session.Items.LastOrDefault() is FilesItem { HasFiles: true }, "the files after opening");
        Assert.Equal(["new.png", "summary.html"], ((FilesItem)d.Session.Items[^1]).Files.Select(f => f.Name));
    });

    [Fact]
    public Task Files_that_cannot_be_shown_say_why() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        await d.Main.NewSessionAsync(d.Cwd);
        string Make(string name, string text) { var p = Path.Combine(d.Cwd, name); File.WriteAllText(p, text); return p; }
        async Task Opens(string path, string message)
        {
            d.Main.OpenFileCommand.Execute(new ResultFile(path));
            Assert.Contains(message, await ShownAsync<string>(d));
            await d.ShotAsync("file-failed");
            d.Main.CloseViewerCommand.Execute(null);
        }
        await Opens(Path.Combine(d.Cwd, "gone.png"), "no longer exists");
        await Opens(Make("bad.png", "x"), "is not an image");
        await Opens(Make("bad.pdf", "x"), "is not a PDF");
        await Opens(Make("bad.docx", "x"), "");
        await Opens(Make("old.doc", "x"), "can't show this format");
        await Opens(Make("clip.mp4", "x"), "needs");
        await Opens(Make("data.bin", "a\0b"), "not a text file");

        d.Main.OpenLinkCommand.Execute("missing.md#top");
        Assert.Equal("There is no file missing.md.", d.Main.Problem);
        Make("app.cs", "class A { }");
        d.Main.OpenLinkCommand.Execute("app.cs:1");
        await ShownAsync<ScrollViewer>(d);
        Assert.False(d.Main.Viewer!.CanLaunch); // Opening a script in its program could run it.
    });

    [Fact]
    public void Office_files_are_read()
    {
        using var word = File.OpenRead(Sample("plan.docx"));
        var parts = OfficeFile.ReadParts(word, FileKind.Word);
        Assert.Equal("Launch plan", Assert.IsType<HeadingPart>(parts[0]).Spans[0].Text);
        Assert.Equal([new("Ship the new checkout in "), new("March", true), new(", and "), new("not later", false, true), new(".")], Assert.IsType<TextPart>(parts[2]).Spans);
        Assert.Equal(["•", "•", "1.", "2.", "3."], parts.OfType<TextPart>().Select(t => t.Marker).OfType<string>());
        Assert.Equal(3, parts.OfType<TablePart>().Single().Rows.Count);
        Assert.Single(parts.OfType<PicturePart>());

        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            using var excel = File.OpenRead(Sample("budget.xlsx"));
            var sheets = OfficeFile.ReadSheets(excel);
            Assert.Equal(["Budget", "Notes"], sheets.Select(s => s.Name));
            Assert.Equal(["Item 1", "03/02/2026", "1%", "1235.5"], sheets[0].Rows[1]);
            Assert.Equal("=SUM(D2:D41)", sheets[0].Rows[^1][3]);
            Assert.Equal(["", "Only a note"], sheets[1].Rows[1]);
        }
        finally { CultureInfo.CurrentCulture = culture; }

        using var slides = File.OpenRead(Sample("slides.pptx"));
        var all = OfficeFile.ReadParts(slides, FileKind.Slides);
        Assert.Equal(["Checkout", "Results"], all.OfType<HeadingPart>().Select(h => h.Spans[0].Text));
        Assert.Equal(1, all.OfType<TextPart>().Single(t => t.Spans[0].Text == "Fewer steps").Level);
        Assert.Single(all.OfType<PicturePart>());

        var csv = OfficeFile.ReadCsv(new StringReader("a;b\n\"x;\"\"y\"\"\";2,5\n"));
        Assert.Equal([["a", "b"], ["x;\"y\"", "2,5"]], csv.Rows);
    }
}
