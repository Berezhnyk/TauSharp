using System.Text;

namespace TauSharp.Tui;

public sealed record AltScreenOptions
{
    /// <summary>Lines for each wheel event. Null scrolls faster when the wheel turns fast. Alt makes it five times as much.</summary>
    public int? WheelScrollLines { get; init; } = 1;
    /// <summary>Uses the mouse for scrolling, selecting and clicking. Otherwise the terminal keeps it.</summary>
    public bool Mouse { get; init; } = true;
    public Func<string, string> SearchMatchStyle { get; init; } = text => $"\x1b[4m{text}\x1b[24m";
    public Func<string, string> SearchCurrentMatchStyle { get; init; } = text => $"\x1b[1;7m{text}\x1b[22;27m";
    /// <summary>Styles the buttons of the search box. The second argument says if the mouse is over it.</summary>
    public Func<string, bool, string> SearchButtonStyle { get; init; } = (text, _) => text;
    /// <summary>The label that jumps to the end when clicked. It shows while the user has scrolled up. Null shows none.</summary>
    public Func<string>? ScrollToEndIndicator { get; init; }
    /// <summary>Opens a link that was clicked.</summary>
    public Action<string>? OpenUrl { get; init; }
    /// <summary>Pastes on a right click, as consoles on Windows do. Used only there.</summary>
    public Action? OnRightClickPaste { get; init; }
    /// <summary>Copies selected text when the mouse button is released.</summary>
    public bool CopyOnSelect { get; init; } = true;
    /// <summary>Copies text to the clipboard. Returns null, or a message that says what failed. Without it the terminal is asked to copy.</summary>
    public Func<string, Task<string?>>? CopySelection { get; init; }
}

/// <summary>
/// Fullscreen mode: draws into the terminal's second screen, and does the scrolling, text selection and search itself. When it stops, the
/// whole conversation is written to the normal screen.
/// </summary>
public sealed partial class AltScreenTui : TuiBase
{
    private const string EnterAltScreen = "\x1b[?1049h", ExitAltScreen = "\x1b[?1049l", AutowrapOff = "\x1b[?7l", AutowrapOn = "\x1b[?7h";
    private const string ButtonMouse = "\x1b[?1000h\x1b[?1002h\x1b[?1004h\x1b[?1006h", AllMouse = "\x1b[?1000h\x1b[?1002h\x1b[?1003h\x1b[?1004h\x1b[?1006h";
    private const string MouseOff = "\x1b[?1006l\x1b[?1004l\x1b[?1003l\x1b[?1002l\x1b[?1000l";
    private const string BeginSync = "\x1b[?2026h", EndSync = "\x1b[?2026l";
    private const int PageOverlap = 4;
    private static readonly TimeSpan FlashDuration = TimeSpan.FromSeconds(1), ErrorFlashDuration = TimeSpan.FromSeconds(5);

    private readonly AltScreenOptions _options;
    private readonly ScrollView _implicitScrollView; // Shows the children when no layout is set
    private readonly ScrollHost _host;
    private readonly WheelScrollAccelerator _wheel;
    private readonly StringBuilder _output = new();
    private readonly List<string> _flashes = [];
    private IComponent? _layoutRoot;
    private LayoutFrame? _layout;
    private string[] _screen = [];
    private (int Width, int Height) _screenSize;
    private bool _active;

    /// <summary>Shows the children of the interface itself.</summary>
    private sealed class OwnContent(AltScreenTui tui) : IMouseComponent
    {
        public IReadOnlyList<string> Render(int width) => tui.RenderChildLines(width).Join();
        public MouseResult? HandleMouse(MouseEvent e) => tui.HandleChildMouse(e);
        public void Invalidate() { }
    }

    public AltScreenTui(ITerminal terminal, IUiDispatcher dispatcher, AltScreenOptions? options = null, bool showHardwareCursor = false) : base(terminal, dispatcher, showHardwareCursor)
    {
        _options = options ?? new();
        _implicitScrollView = new(new OwnContent(this), new() { FollowEnd = true, Primary = true });
        _host = new(RequestViewRender, dispatcher, RequestRender);
        _wheel = new(_options.WheelScrollLines);
        CopyOnSelect = _options.CopyOnSelect;
    }

    public bool CopyOnSelect { get; set; }
    public int? WheelScrollLines { get => _wheel.Lines; set => _wheel.Lines = value; }

    /// <summary>The component that fills the screen, usually a <see cref="VStack"/> with a <see cref="ScrollView"/>. Without one the children are shown.</summary>
    public IComponent? LayoutRoot
    {
        get => _layoutRoot;
        set
        {
            if (_layoutRoot == value) return;
            _layoutRoot = value;
            _layout = null;
            RequestRender();
        }
    }

    protected override IReadOnlyList<IComponent> MountedRoots => _layoutRoot is null ? Children : [_layoutRoot];
    public override IReadOnlyList<string> Render(int width) => _layoutRoot?.Render(width) ?? base.Render(width);
    private MouseResult? HandleChildMouse(MouseEvent e) => base.HandleMouse(e);

    private ScrollView PrimaryView => _layout?.PrimaryScrollView ?? _implicitScrollView;
    public int ViewportTop => PrimaryView.ScrollTop;
    public bool IsFollowingEnd => PrimaryView.IsFollowingEnd;

    /// <summary>The lines on the screen, as they were written to the terminal.</summary>
    public IReadOnlyList<string> ScreenLines => [.. _screen];

    // ---- Life cycle ----

    protected override void BeforeTerminalStart()
    {
        ResetMouse();
        ClearSelection();
        _lastClick = null;
        _flashes.Clear();
        _uploads.Clear();
        _active = true;
        if (TerminalCapabilities.Current.Images is ImageProtocol.ITerm2 or ImageProtocol.Sixel) Invalidate();
        TerminalCapabilities.OnlyKittyImages = true;
        ResetRenderState();
        // Multiplexers are slow when they pass on every movement. Clicks, dragging and the wheel work without that.
        var term = Env.Get("TERM") ?? "";
        var isMultiplexer = Env.Has("TMUX") || Env.Has("ZELLIJ") || Env.Has("STY") || term.StartsWith("tmux", StringComparison.OrdinalIgnoreCase) || term.StartsWith("screen", StringComparison.OrdinalIgnoreCase);
        Terminal.Write(EnterAltScreen + AutowrapOff + (!_options.Mouse ? "" : isMultiplexer ? ButtonMouse : AllMouse) + "\x1b[2J\x1b[H\x1b[?25l");
    }

    protected override void BeforeTerminalStop(bool preserveScreen)
    {
        CloseSearch();
        ResetMouse();
        _flashes.Clear();
        if (!_active) return;
        if (!preserveScreen) PrimaryView.Reveal(); // Everything goes to the terminal's scrollback.
        Terminal.Write(BeginSync + (UsesKitty ? TerminalImages.DeleteAllKitty() : "") + (_options.Mouse ? MouseOff : "") + AutowrapOn + EndSync);
        _uploads.Clear();
    }

    protected override void AfterTerminalStop(bool preserveScreen)
    {
        if (!_active) return;
        _active = false;
        TerminalCapabilities.OnlyKittyImages = false;
        _output.Clear().Append(BeginSync).Append(ExitAltScreen);
        if (!preserveScreen)
        {
            var width = Math.Max(1, Terminal.Columns);
            _output.Append(AutowrapOff);
            var lines = Render(width);
            for (var i = 0; i < lines.Count; i++) _output.Append(i > 0 ? "\r\n" : "").Append("\r\x1b[2K").Append(PrepareLine(ResolveFakeCursors(LineComposer.StripZoneMarkers(lines[i])), width));
            _output.Append("\x1b[0m").Append(AutowrapOn).Append("\r\n");
        }
        Terminal.Write(_output.Append("\x1b[?25h").Append(EndSync).ToString());
        _output.Clear();
    }

    protected override string ExitRestorePrefix => (_active ? EndSync + (_options.Mouse ? MouseOff : "") + AutowrapOn : "") + base.ExitRestorePrefix;
    // Keyboard modes belong to a screen, so the terminal resets them before it leaves the second screen.
    protected override string ExitRestoreSuffix => base.ExitRestoreSuffix + (_active ? ExitAltScreen + "\x1b[?25h" : "");

    protected override void ResetRenderState()
    {
        _screen = [];
        _screenSize = default;
        _layout = null;
    }

    // ---- Scrolling ----

    public void ScrollBy(int lines) => PrimaryView.ScrollBy(lines);
    public void ScrollToTop() => PrimaryView.ScrollToStart();
    public void ScrollToBottom() => PrimaryView.ScrollToEnd();

    private void ScrollToPrompt(int direction)
    {
        if (_layout?.Find(PrimaryView)?.Content is not { } lines) return;
        for (var row = PrimaryView.ScrollTop + direction; row >= 0 && row < lines.Count; row += direction)
        {
            if (!LineComposer.IsPromptStart(lines[row])) continue;
            PrimaryView.ScrollTo(row);
            return;
        }
    }

    protected override bool HandleViewportKey(KeyEvent key)
    {
        if (key.IsPaste) return false;
        var keys = Keybindings.Current;
        bool Is(string binding) => keys.Matches(key, binding);
        var page = PrimaryView.ViewportHeight;

        Action? action = Is(TuiKeybindings.AltScreenSearch) ? ToggleSearch : null;
        if (action is null && _search?.Overlay?.IsFocused == true)
            action = Is(TuiKeybindings.AltScreenSearchNext) ? () => NavigateSearch(1)
                : Is(TuiKeybindings.AltScreenSearchPrevious) ? () => NavigateSearch(-1)
                : Is(TuiKeybindings.AltScreenSearchClose) ? CloseSearch : null;
        if (action is null)
        {
            // Lists and overlays use the same keys for themselves.
            if (FocusedComponent is IFocusOptions { CapturesViewportInput: true } || IsOverlayFocused && _search?.Overlay?.IsFocused != true) return false;
            action = Is(TuiKeybindings.AltScreenPageUp) ? () => ScrollBy(-Math.Max(1, page - PageOverlap))
                : Is(TuiKeybindings.AltScreenPageDown) ? () => ScrollBy(Math.Max(1, page - PageOverlap))
                : Is(TuiKeybindings.AltScreenHalfPageUp) ? () => ScrollBy(-Math.Max(1, page / 2))
                : Is(TuiKeybindings.AltScreenHalfPageDown) ? () => ScrollBy(Math.Max(1, page / 2))
                : Is(TuiKeybindings.AltScreenLineUp) ? () => ScrollBy(-1)
                : Is(TuiKeybindings.AltScreenLineDown) ? () => ScrollBy(1)
                : Is(TuiKeybindings.AltScreenPreviousPrompt) ? () => ScrollToPrompt(-1)
                : Is(TuiKeybindings.AltScreenNextPrompt) ? () => ScrollToPrompt(1)
                : Is(TuiKeybindings.AltScreenTop) ? ScrollToTop
                : Is(TuiKeybindings.AltScreenBottom) ? ScrollToBottom : null;
        }
        if (action is null) return false;
        if (key.Phase == KeyPhase.Release) return true;
        Reveal();
        action();
        return true;
    }

    /// <summary>Loads content that the main view left out so far. What works with rows of the layout needs all of them first.</summary>
    private void Reveal()
    {
        if (!PrimaryView.Reveal()) return;
        ContentChanged = true;
        RenderFrame();
    }

    // ---- Messages ----

    /// <summary>Shows a message at the top right for a moment.</summary>
    public void Flash(string message, TimeSpan? duration = null) => Dispatcher.Run(() =>
    {
        message = new(message.AsSpan()); // A new object, to remove this message and not another with the same text
        _flashes.Add(message);
        RequestRender();
        Dispatcher.Schedule(duration ?? FlashDuration, () =>
        {
            if (_flashes.RemoveAll(other => ReferenceEquals(other, message)) > 0) RequestRender();
        });
    });

    private void DrawFlashes(string[] screen, int width)
    {
        var first = Math.Max(0, _flashes.Count - screen.Length);
        for (var i = first; i < _flashes.Count; i++)
        {
            var text = AnsiText.Truncate($" {_flashes[i]} ", width, "");
            var textWidth = AnsiText.VisibleWidth(text);
            if (textWidth > 0) screen[i - first] = LineComposer.Composite(screen[i - first], $"\x1b[7m{text}\x1b[27m", width - textWidth, textWidth, width);
        }
    }

    private (int Row, int Column, int Width)? _indicator;

    private void DrawScrollToEndIndicator(string[] screen, LayoutFrame layout, int width)
    {
        _indicator = null;
        var view = layout.PrimaryScrollView ?? _implicitScrollView;
        if (_options.ScrollToEndIndicator is not { } label || !view.Options.FollowEnd || view.IsFollowingEnd || layout.Find(view) is not { Clip: { Width: > 0, Height: > 0 } clip } box) return;
        var row = clip.Bottom - 1;
        if (row >= screen.Length || TerminalImages.IsImageLine(screen[row])) return;
        var text = AnsiText.Truncate(label(), clip.Width, "");
        var column = clip.X + (clip.Width - AnsiText.VisibleWidth(text)) / 2;
        text = AnsiText.Truncate(text, Math.Max(0, (ScrollbarGeometry.Of(box)?.Column ?? clip.Right) - column), "");
        var textWidth = AnsiText.VisibleWidth(text);
        if (textWidth == 0) return;
        screen[row] = LineComposer.Composite(screen[row], text, column, textWidth, width);
        _indicator = (row, column, textWidth);
    }

    // ---- Drawing ----

    private static bool UsesKitty => TerminalCapabilities.Current.Images == ImageProtocol.Kitty;

    private static string PrepareLine(string line, int width) => TerminalImages.IsImageLine(line) ? line : LineComposer.Prepare(line, width) + LineComposer.Reset;

    protected override void RenderFrame()
    {
        if (!_active) return;
        int width = Math.Max(1, Terminal.Columns), height = Math.Max(1, Terminal.Rows);
        var root = _layoutRoot ?? _implicitScrollView;
        var reusable = ContentChanged ? null : _layout;
        ContentChanged = false;
        var layout = new LayoutFrame(root, width, height, _host, reusable);
        if (RefreshSearch(layout)) layout = new(root, width, height, _host, layout); // The search scrolled

        var screen = Array.ConvertAll(layout.Lines, ResolveFakeCursors);
        DrawSearchMatches(screen, layout, width);
        DrawScrollToEndIndicator(screen, layout, width);
        screen = CompositeOverlays(screen, width, height);
        if (screen.Length > height) screen = screen[^height..];
        DrawSelection(screen, layout, width);
        DrawFlashes(screen, width);
        var cursor = ExtractCursor(screen, height);
        for (var i = 0; i < screen.Length; i++) screen[i] = PrepareLine(screen[i], width);

        WriteScreen(screen, width, height);
        if (cursor is { } position) _output.Append($"\x1b[{position.Row + 1};{Math.Min(width - 1, position.Column) + 1}H").Append(ShowHardwareCursor ? "\x1b[?25h" : "\x1b[?25l");
        else _output.Append("\x1b[?25l");
        Terminal.Write(_output.Append(EndSync).ToString());
        _output.Clear();
        (_screen, _screenSize, _layout) = (screen, (width, height), layout);
    }

    private void WriteScreen(string[] screen, int width, int height)
    {
        var full = _screen.Length == 0 || _screenSize != (width, height);
        var changed = new bool[height];
        for (var row = 0; row < height; row++) changed[row] = full || screen[row] != _screen[row];
        var images = !full && UsesKitty && ImagesNeedRedraw(screen, changed);
        var hadUploads = _uploads.Count > 0;
        var evicted = "";
        var lines = screen;
        if ((full || images) && UsesKitty) (lines, evicted) = PrepareKittyScreen(screen);

        _output.Clear().Append(BeginSync);
        if (full)
        {
            FullRedraws++;
            // Clearing the screen would free the uploaded images. Each row is cleared below anyway.
            _output.Append(hadUploads ? TerminalImages.DeleteAllKittyPlacements() : (UsesKitty ? TerminalImages.DeleteAllKitty() : "") + "\x1b[2J");
        }
        else if (images) _output.Append(TerminalImages.DeleteAllKittyPlacements());
        _output.Append(evicted);

        if ((full || images) && Array.Exists(lines, TerminalImages.IsImageLine))
        {
            // Some terminals keep images in the cells below them, so writing such a cell erases a part. Draw all images after the text.
            for (var row = 0; row < height; row++) Move(row).Append("\x1b[2K");
            for (var row = 0; row < height; row++)
                if (!TerminalImages.IsImageLine(lines[row])) Move(row).Append(lines[row]);
            for (var row = 0; row < height; row++)
                if (TerminalImages.IsImageLine(lines[row])) Move(row).Append(lines[row]);
            return;
        }
        for (var row = 0; row < height; row++)
            if (changed[row] || images) Move(row).Append("\x1b[2K").Append(lines[row]);

        StringBuilder Move(int row) => _output.Append("\x1b[").Append(row + 1).Append(";1H");
    }

    /// <summary>Whether a changed row holds an image or is covered by one.</summary>
    private bool ImagesNeedRedraw(string[] screen, bool[] changed)
    {
        if (!Array.Exists(changed, row => row)) return false;
        for (var row = 0; row < screen.Length; row++)
        {
            if (changed[row] && (TerminalImages.IsImageLine(screen[row]) || TerminalImages.IsImageLine(_screen[row]))) return true;
            if (TerminalImages.KittyRows(screen[row]) is { } rows && changed.AsSpan(row, Math.Min(rows, screen.Length - row)).Contains(true)) return true;
        }
        return false;
    }

    // Images that scrolled out of view stay in the terminal's memory up to these limits, so that they need no new upload.
    private const int MaxHiddenImages = 16;
    private const long MaxHiddenUpload = 32 << 20, MaxHiddenDecoded = 64 << 20;

    private readonly record struct Upload(int Id, int Generation, long Transmission, long Decoded);
    private readonly List<Upload> _uploads = []; // The last used one is at the end

    private (string[] Lines, string Evicted) PrepareKittyScreen(string[] screen)
    {
        var visible = new HashSet<int>();
        var lines = Array.ConvertAll(screen, line =>
        {
            if (TerminalImages.GetKittyPlacement(line) is not { } placement) return line;
            var image = placement.Image;
            visible.Add(image.Id);
            var known = _uploads.FindIndex(upload => upload.Id == image.Id);
            var isUploaded = known >= 0 && _uploads[known].Generation == image.Generation;
            if (known >= 0) _uploads.RemoveAt(known);
            _uploads.Add(new(image.Id, image.Generation, placement.TransmissionLength, 4L * image.Pixels.Width * image.Pixels.Height));
            return isUploaded ? placement.ReplacementLine : line;
        });

        var hidden = _uploads.Where(upload => !visible.Contains(upload.Id)).ToList();
        long transmission = hidden.Sum(upload => upload.Transmission), decoded = hidden.Sum(upload => upload.Decoded);
        var evicted = new StringBuilder();
        for (var i = 0; i < hidden.Count && (hidden.Count - i > MaxHiddenImages || transmission > MaxHiddenUpload || decoded > MaxHiddenDecoded); i++)
        {
            evicted.Append(TerminalImages.DeleteKitty(hidden[i].Id));
            _uploads.Remove(hidden[i]);
            transmission -= hidden[i].Transmission;
            decoded -= hidden[i].Decoded;
        }
        return (lines, evicted.ToString());
    }
}
