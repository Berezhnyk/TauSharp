using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;
using TauSharp.Ui;

namespace TauSharp.Desktop.Tests;

public sealed class SelectionTests
{
    private const string Answer = """
        The first paragraph calls `RoundTotal` in `Cart.cs` and then goes on.

        The second paragraph is **bold** in one place.

        1. One
        2. Two
           - Inner

        | Name | Count |
        |---|---|
        | Apples | 3 |

        ```csharp
        var total = 1;
        ```

        The last paragraph.
        """;

    private static async Task<Desk> OpenAsync(string answer = Answer, AppTheme theme = AppTheme.Light)
    {
        var d = new Desk(theme: theme);
        d.Model.Reply(answer);
        await d.Main.NewSessionAsync(d.Cwd);
        d.Send("What does it do?");
        await d.Until(() => d.Session.Items.OfType<TextItem>().Any(), "the answer");
        await d.Idle();
        await d.ShotAsync("selection-none");
        return d;
    }

    private static List<SelectableTextBlock> Texts(Desk d) => [.. Area(d).GetVisualDescendants().OfType<SelectableTextBlock>().Where(t => t.IsEffectivelyVisible)];
    private static SelectionArea Area(Desk d) => d.Window.GetVisualDescendants().OfType<ItemsControl>().First(c => c.Name == "Transcript").FindAncestorOfType<SelectionArea>()!;
    private static string Words(SelectableTextBlock t) => t.Inlines is { Count: > 0 } i ? i.Text! : t.Text ?? "";
    private static SelectableTextBlock Text(Desk d, string start) => Texts(d).First(t => Words(t).StartsWith(start));
    private static Point At(Desk d, SelectableTextBlock t, int index)
    {
        var r = t.TextLayout.HitTestTextPosition(index);
        return t.TranslatePoint(new(r.X + 0.5, r.Center.Y), d.Window)!.Value;
    }

    private static void Drag(Desk d, Point from, Point to, bool release = true)
    {
        d.Window.MouseDown(from, MouseButton.Left);
        d.Window.MouseMove(new((from.X + to.X) / 2, (from.Y + to.Y) / 2), RawInputModifiers.LeftMouseButton);
        d.Window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        if (release) d.Window.MouseUp(to, MouseButton.Left);
    }

    private static async Task<string?> CopyAsync(Desk d)
    {
        await d.Window.Clipboard!.SetTextAsync("nothing");
        d.Window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
        return (await d.Window.Clipboard.TryGetTextAsync())?.ReplaceLineEndings("\n");
    }

    [Fact]
    public Task Selecting_inline_code_does_not_change_its_size() => TestApp.Run(async () =>
    {
        await using var d = await OpenAsync();
        var text = Text(d, "The first");
        double End() => text.TextLayout.HitTestTextPosition(Words(text).Length).X;
        var before = End();
        Drag(d, At(d, text, 10), At(d, text, 45));
        Assert.Contains("RoundTotal", text.SelectedText);
        Assert.Equal(before, End(), 3);
        await d.ShotAsync("selection-code");

        // The highlight shows behind code as well.
        using var frame = d.Window.CaptureRenderedFrame()!;
        var at = text.TextLayout.HitTestTextPosition(Words(text).IndexOf("RoundTotal", StringComparison.Ordinal) + 3);
        var p = text.TranslatePoint(new(at.X, at.Center.Y - 7), d.Window)!.Value * d.Window.RenderScaling;
        Assert.Equal(0xFFFFF07A, PixelOf(frame, (int)p.X, (int)p.Y));
    });

    private static uint PixelOf(WriteableBitmap frame, int x, int y)
    {
        using var data = frame.Lock();
        var v = (uint)System.Runtime.InteropServices.Marshal.ReadInt32(data.Address, y * data.RowBytes + x * 4);
        return data.Format == PixelFormat.Bgra8888 ? v : v & 0xFF00FF00 | (v & 0xFF) << 16 | v >> 16 & 0xFF;
    }

    [Theory, InlineData(false), InlineData(true)]
    public Task A_drag_selects_several_paragraphs(bool upwards) => TestApp.Run(async () =>
    {
        await using var d = await OpenAsync(theme: upwards ? AppTheme.Dark : AppTheme.Light);
        var (first, second, last) = (Text(d, "The first"), Text(d, "The second"), Text(d, "The last"));
        var (a, b) = (At(d, first, 4), At(d, second, 10));
        if (upwards) (a, b) = (b, a);
        Drag(d, a, b);
        Assert.Equal("first paragraph calls RoundTotal in Cart.cs and then goes on.\n\nThe second", await CopyAsync(d));

        a = At(d, first, 4); b = At(d, last, 8);
        if (upwards) (a, b) = (b, a);
        Drag(d, a, b);
        await d.ShotAsync(upwards ? "selection-several-dark" : "selection-several");
        Assert.Equal("""
            first paragraph calls RoundTotal in Cart.cs and then goes on.

            The second paragraph is bold in one place.

            1. One
            2. Two
              - Inner

            Name	Count
            Apples	3

            var total = 1;

            The last
            """.ReplaceLineEndings("\n"), await CopyAsync(d));

        // A click ends it.
        d.Window.MouseDown(At(d, second, 3), MouseButton.Left);
        d.Window.MouseUp(At(d, second, 3), MouseButton.Left);
        Assert.All(Texts(d), t => Assert.Equal("", t.SelectedText));
    });

    [Fact]
    public Task A_selection_can_start_in_a_gap_go_back_and_grow_with_Shift() => TestApp.Run(async () =>
    {
        await using var d = await OpenAsync();
        var (first, second, last) = (Text(d, "The first"), Text(d, "The second"), Text(d, "The last"));
        // Six pixels above the second paragraph is between the two.
        var gap = second.TranslatePoint(new(100, -6), d.Window)!.Value;
        Drag(d, gap, At(d, last, 8));
        Assert.StartsWith("The second paragraph", Area(d).SelectedText);
        Assert.EndsWith("The last", await CopyAsync(d));

        Drag(d, At(d, first, 4), At(d, last, 8), false);
        d.Window.MouseMove(At(d, first, 9), RawInputModifiers.LeftMouseButton);
        Assert.Equal("first", Area(d).SelectedText);
        Assert.Equal("first", await CopyAsync(d));
        d.Window.MouseUp(At(d, first, 9), MouseButton.Left);

        d.Window.MouseDown(At(d, second, 10), MouseButton.Left, RawInputModifiers.Shift);
        d.Window.MouseUp(At(d, second, 10), MouseButton.Left, RawInputModifiers.Shift);
        Assert.StartsWith("first paragraph", Area(d).SelectedText);
        Assert.EndsWith("The second", Area(d).SelectedText);
        d.Window.MouseDown(At(d, second, 3), MouseButton.Left, RawInputModifiers.Shift);
        d.Window.MouseUp(At(d, second, 3), MouseButton.Left, RawInputModifiers.Shift);
        Assert.EndsWith("goes on." + Environment.NewLine + Environment.NewLine + "The", Area(d).SelectedText);
    });

    [Fact]
    public Task The_menu_of_one_part_copies_all_parts() => TestApp.Run(async () =>
    {
        await using var d = await OpenAsync();
        var (first, second) = (Text(d, "The first"), Text(d, "The second"));
        Drag(d, At(d, first, 4), At(d, second, 10));
        var whole = Area(d).SelectedText;
        d.Window.MouseDown(At(d, second, 3), MouseButton.Right);
        d.Window.MouseUp(At(d, second, 3), MouseButton.Right);
        await d.ShotAsync("selection-menu");
        Assert.True(second.ContextFlyout!.IsOpen);
        Assert.Equal(whole, Area(d).SelectedText);
        second.Copy();
        Assert.Equal(whole, await d.Window.Clipboard!.TryGetTextAsync());
        second.ContextFlyout.Hide();

        // Writing a message ends the selection.
        (await d.FindAsync<TextBox>("Input")).Focus();
        Assert.Equal("", Area(d).SelectedText);
    });

    [Fact]
    public Task Holding_the_pointer_above_the_conversation_scrolls_and_selects_on() => TestApp.Run(async () =>
    {
        await using var d = await OpenAsync(string.Join("\n\n", Enumerable.Range(1, 80).Select(i => $"Paragraph {i}")));
        var scroll = Area(d).FindAncestorOfType<ScrollViewer>()!;
        Assert.True(scroll.Offset.Y > 500);
        var from = At(d, Text(d, "Paragraph 80"), 12);
        Drag(d, from, new(from.X, 5), false);
        await d.Until(() => scroll.Offset.Y == 0, "the top");
        d.Window.MouseUp(new(from.X, 5), MouseButton.Left);
        await d.ShotAsync("selection-scrolled");
        Assert.Contains("Paragraph 1" + Environment.NewLine, Area(d).SelectedText);
        Assert.EndsWith("Paragraph 80", Area(d).SelectedText);
    });
}
