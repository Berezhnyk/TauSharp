namespace TauSharp.Tui.Tests;

/// <summary>A long transcript starts with its last part, and the rest is added when the reader needs it.</summary>
[Collection("Static state")]
public sealed class LoadEarlierTests
{
    private readonly ManualDispatcher _dispatcher = new();
    private readonly VirtualTerminal _terminal = new(40, 10);
    private readonly Container _document = new();
    private readonly ScrollView _view;
    private readonly AltScreenTui _tui;
    private int _loads;

    public LoadEarlierTests() : this(tail: 50) { }

    private LoadEarlierTests(int tail)
    {
        for (var i = 100 - tail; i < 100; i++) _document.AddChild(new Text($"row {i}", 0, 0));
        _view = new(_document, new() { FollowEnd = true, Primary = true })
        {
            LoadEarlier = () =>
            {
                _loads++;
                for (var i = 0; i < 100 - tail; i++) _document.InsertChild(i, new Text($"row {i}", 0, 0));
            },
        };
        _tui = new(_terminal, _dispatcher, new()) { LayoutRoot = _view };
        _tui.Start();
        Wait();
    }

    private void Wait() { for (var i = 0; i < 40; i++) _dispatcher.Advance(TimeSpan.FromMilliseconds(5)); }

    private void AssertTop(int row) => Assert.Equal(Enumerable.Range(row, 10).Select(i => $"row {i}"), _terminal.Screen.Select(line => line.TrimEnd()));

    [Fact]
    public void NothingIsLoadedWhileTheReaderIsAtTheEnd()
    {
        AssertTop(90);
        _document.AddChild(new Text("row 100", 0, 0));
        _tui.RequestRender();
        Wait();
        AssertTop(91);
        Assert.Equal(0, _loads);
    }

    [Fact]
    public void ScrollingUpKeepsThePlace()
    {
        _tui.ScrollBy(-3);
        Wait();
        AssertTop(87);
        _tui.ScrollBy(-60);
        Wait();
        AssertTop(27);
        _view.ScrollToStart();
        Wait();
        AssertTop(0);
        Assert.Equal(1, _loads);
    }

    [Fact]
    public void TheWheelKeepsThePlace()
    {
        _terminal.Send("\x1b[<64;5;5M");
        Wait();
        Assert.Equal(1, _loads);
        AssertTop(_view.ScrollTop);
        Assert.InRange(_view.ScrollTop, 80, 89);
    }

    [Fact]
    public void AShortEndIsFilledUp()
    {
        var test = new LoadEarlierTests(tail: 4);
        Assert.Equal(1, test._loads);
        test.AssertTop(90);
    }

    [Fact]
    public void LeavingWritesTheWholeTranscript()
    {
        _terminal.TakeOutput();
        _tui.Stop(preserveScreen: false);
        var output = _terminal.TakeOutput();
        Assert.Contains("row 0", output);
        Assert.Contains("row 99", output);
    }
}
