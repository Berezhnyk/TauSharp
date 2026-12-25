namespace TauSharp.Extensions.ComputerUse.Tests;

public class ReaderTests
{
    static List<Finding> Parse(string answer, CoordinateStyle style = CoordinateStyle.Auto) => ScreenReader.Parse(answer, new(style, 1600, 900), out _);

    [Fact]
    public void Reads_a_description_with_a_fenced_and_cut_off_list()
    {
        var found = ScreenReader.Parse("""
            The editor shows {"debug": true} and an error.
            ```json
            [
              {"bbox_2d": [100, 200, 300, 400], "label": "button \"Save\""},
              {"bbox_2d": [[500, 500]], "label": "C:\\Covers"},
              {"bbox_2d": [700, 7
            """, new(CoordinateStyle.Auto, 1600, 900), out var text);
        Assert.Equal([("button \"Save\"", new Place(0.2, 0.3), new Place(0.2, 0.2)), ("C:\\Covers", new(0.5, 0.5), new(0, 0))], found.Select(f => (f.Label, f.Center, new Place(Math.Round(f.Size.X, 6), Math.Round(f.Size.Y, 6)))));
        Assert.StartsWith("The editor shows {\"debug\": true} and an error.", text);
        Assert.DoesNotContain("Save", text);
    }

    [Theory]
    [InlineData("""{"bbox_2d": [1120, 270, 1200, 360], "label": "a"}""", CoordinateStyle.Auto, 0.725, 0.35)] // More than 1000 can only be pixels.
    [InlineData("""{"bbox_2d": [80, 90, 80, 90], "label": "a"}""", CoordinateStyle.Pixels, 0.05, 0.1)]
    [InlineData("""{"box_2d": [100, 600, 300, 800], "label": "a"}""", CoordinateStyle.Auto, 0.7, 0.2)] // Gemini and Gemma
    [InlineData("""{"point_2d": [250, 750], "label": "a"}""", CoordinateStyle.Normalized, 0.25, 0.75)]
    public void Understands_the_positions_of_different_models(string answer, CoordinateStyle style, double x, double y)
    {
        var place = Assert.Single(Parse(answer, style)).Center;
        Assert.Equal(x, place.X, 6); Assert.Equal(y, place.Y, 6);
    }

    [Fact]
    public void Leaves_out_positions_outside_of_the_picture() => Assert.Empty(Parse("""{"bbox_2d": [-90, 10, -80, 20], "label": "a"}, {"found": false}"""));

    [Fact]
    public void Png_and_scaling_keep_the_picture()
    {
        var random = new Random(1);
        var frame = new Frame(61, 37, new byte[61 * 37 * 4]);
        random.NextBytes(frame.Bgrx);
        using var decoded = SkiaSharp.SKBitmap.Decode(frame.ToPng());
        Assert.Equal((61, 37), (decoded.Width, decoded.Height));
        for (var i = 0; i < 61 * 37; i++) { var c = decoded.GetPixel(i % 61, i / 61); Assert.Equal((frame.Bgrx[i * 4 + 2], frame.Bgrx[i * 4 + 1], frame.Bgrx[i * 4]), (c.Red, c.Green, c.Blue)); }

        var half = new Frame(4, 2, [.. Enumerable.Range(0, 8).SelectMany(i => new byte[] { (byte)(i * 10), 0, 200, 0 })]).Resize(2, 1);
        Assert.Equal([25, 0, 200, 0, 45, 0, 200, 0], half.Bgrx);
    }

    [Fact]
    public void Crops_a_part()
    {
        var frame = new Frame(4, 3, [.. Enumerable.Range(0, 12).SelectMany(i => new byte[] { (byte)i, 0, 0, 0 })]);
        Assert.Equal([6, 7, 10, 11], frame.Crop(new(2, 1, 2, 2)).Bgrx.Where((_, i) => i % 4 == 0));
    }

    [Theory]
    [InlineData("ctrl+shift+s", "ctrl,shift", "s")]
    [InlineData("Return", "", "enter")]
    [InlineData("Ctrl++", "ctrl", "+")]
    [InlineData("+", "", "+")]
    [InlineData("super", "win", null)]
    [InlineData("alt+F4", "alt", "f4")]
    public void Reads_key_combinations(string text, string modifiers, string? key)
    {
        var keys = KeyCombination.Parse(text);
        Assert.Equal((modifiers, key), (string.Join(',', keys.Modifiers), keys.Key));
    }

    [Theory]
    [InlineData("ctrl+alt+escape")] [InlineData("a+b")] [InlineData("ctrl+nope")] [InlineData("")]
    public void Refuses_other_combinations(string text) => Assert.Throws<ArgumentException>(() => KeyCombination.Parse(text));
}
