using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace TauSharp.Tui;

/// <summary>Optional wishes of a component that has the keyboard focus.</summary>
public interface IFocusOptions
{
    /// <summary>Also sends key releases. Only terminals with the Kitty protocol report them.</summary>
    bool WantsKeyRelease => false;
    /// <summary>Gets the keys that scroll the transcript in fullscreen mode, as a focused overlay does.</summary>
    bool CapturesViewportInput => false;
}

/// <summary>
/// The root of a terminal interface: passes input to the focused component and draws frames when something changed. Use
/// <see cref="MainScreenTui"/> or <see cref="AltScreenTui"/>.
/// </summary>
/// <remarks>Everything runs on the dispatcher. Only <see cref="RequestRender"/> may be called from any thread.</remarks>
public abstract partial class TuiBase : Container
{
    private static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(16), MaxInterval = TimeSpan.FromMilliseconds(100);

    protected TuiBase(ITerminal terminal, IUiDispatcher dispatcher, bool showHardwareCursor = false)
    {
        (Terminal, Dispatcher, _showHardwareCursor) = (terminal, dispatcher, showHardwareCursor);
    }

    public ITerminal Terminal { get; }
    public IUiDispatcher Dispatcher { get; }

    /// <summary>Frames that had to draw everything again.</summary>
    public int FullRedraws { get; protected set; }

    /// <summary>True from <see cref="Start"/> to <see cref="Stop"/>.</summary>
    public bool IsRunning { get; private set; }

    private bool _showHardwareCursor;

    /// <summary>Shows the terminal's own cursor instead of a drawn one.</summary>
    public virtual bool ShowHardwareCursor
    {
        get => _showHardwareCursor;
        set
        {
            if (_showHardwareCursor == value) return;
            _showHardwareCursor = value;
            if (!value) HideTerminalCursor();
            RequestRender();
        }
    }

    /// <summary>Draws everything again when the content gets shorter, instead of leaving empty rows below it.</summary>
    public bool ClearOnShrink { get; set; }

    private void HideTerminalCursor()
    {
        if (IsRunning) Terminal.HideCursor(); // Once stopped, the shell owns the cursor
    }

    // ---- Life cycle ----

    protected abstract void RenderFrame();
    /// <summary>Forgets what is on the screen, so that the next frame draws everything.</summary>
    protected abstract void ResetRenderState();
    protected virtual void BeforeTerminalStart() { }
    /// <param name="preserveScreen">Another interface takes over the terminal, so the output stays as it is.</param>
    protected virtual void BeforeTerminalStop(bool preserveScreen) { }
    protected virtual void AfterTerminalStop(bool preserveScreen) { }
    protected virtual string ExitRestorePrefix => (_schemeNotifications ? "\x1b[?2031l" : "") + "\x1b[?25h";
    protected virtual string ExitRestoreSuffix => "";

    public void Start()
    {
        if (IsRunning) return;
        IsRunning = true;
        AppDomain.CurrentDomain.ProcessExit += RestoreOnExit;
        AppDomain.CurrentDomain.UnhandledException += RestoreOnExit;
        TerminalCapabilities.Changed += OnCapabilitiesChanged;
        UpdateSuspendListener();
        BeforeTerminalStart();
        Terminal.Start(HandleInput, RequestRender);
        Terminal.HideCursor();
        if (_schemeNotifications) Terminal.Write("\x1b[?2031h");
        QueryCellSize();
        RequestRender();
    }

    public void Stop(bool preserveScreen = false)
    {
        if (!IsRunning) return;
        IsRunning = false;
        AppDomain.CurrentDomain.ProcessExit -= RestoreOnExit;
        AppDomain.CurrentDomain.UnhandledException -= RestoreOnExit;
        TerminalCapabilities.Changed -= OnCapabilitiesChanged;
        CancelRenderTimer();
        _frameRequested = false;
        if (_schemeNotifications) Terminal.Write("\x1b[?2031l");
        BeforeTerminalStop(preserveScreen);
        Terminal.ShowCursor();
        Terminal.Stop();
        AfterTerminalStop(preserveScreen);
        UpdateSuspendListener();
    }

    /// <summary>The last chance to restore the terminal when the process ends without <see cref="Stop"/>.</summary>
    private void RestoreOnExit(object? sender, EventArgs e)
    {
        if (e is UnhandledExceptionEventArgs { IsTerminating: false } || !IsRunning) return;
        IsRunning = false;
        try { Terminal.RestoreOnExit(ExitRestorePrefix, ExitRestoreSuffix); }
        catch (Exception) { } // The process is ending, and the terminal may be gone
    }

    private void OnCapabilitiesChanged() => Dispatcher.Run(() =>
    {
        QueryCellSize();
        Invalidate();
        RequestRender();
    });

    private Action? _suspendHandler;
    private PosixSignalRegistration? _suspendSignal;

    /// <summary>
    /// Handles Ctrl+Z from outside (SIGTSTP) while the interface runs. After <see cref="Stop"/> the process is suspended as usual.
    /// </summary>
    public void SetSuspendHandler(Action? handler)
    {
        _suspendHandler = handler;
        UpdateSuspendListener();
    }

    private void UpdateSuspendListener()
    {
        var listen = IsRunning && _suspendHandler is not null && !OperatingSystem.IsWindows();
        if (!listen)
        {
            _suspendSignal?.Dispose();
            _suspendSignal = null;
        }
        else if (!OperatingSystem.IsWindows())
        {
            _suspendSignal ??= PosixSignalRegistration.Create(PosixSignal.SIGTSTP, signal =>
            {
                signal.Cancel = true;
                Dispatcher.Post(() => _suspendHandler?.Invoke());
            });
        }
    }

    // ---- Frames ----

    /// <summary>
    /// Whether components may give other output than in the last frame. False after a pure view change such as scrolling, when a renderer
    /// can use the last output again.
    /// </summary>
    protected bool ContentChanged { get; set; } = true;

    private bool _frameRequested, _viewChanged, _immediatePosted;
    private IDisposable? _renderTimer;
    private TimeSpan _lastFrame = -MaxInterval;
    private readonly TimeSpan[] _frameCosts = new TimeSpan[5];
    private int _frameCount;

    /// <summary>Asks for a frame soon. Several requests become one frame. Any thread may call this.</summary>
    public void RequestRender()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Post(RequestRender); return; }
        ContentChanged = true;
        RequestFrame();
    }

    /// <summary>Asks for a frame that draws everything again.</summary>
    public void RequestFullRender() => Dispatcher.Run(() =>
    {
        ResetRenderState();
        RequestImmediateRender();
    });

    /// <summary>Draws a frame now.</summary>
    public void RenderNow(bool full = false)
    {
        if (full) ResetRenderState();
        ContentChanged = true;
        _frameRequested = false;
        CancelRenderTimer();
        DrawFrame();
    }

    /// <summary>Asks for a frame after a change that leaves the components' output as it is. Slow content frames do not delay it.</summary>
    protected void RequestViewRender()
    {
        _viewChanged = true;
        if (_renderTimer is not null)
        {
            CancelRenderTimer();
            ScheduleFrame();
        }
        else RequestFrame();
    }

    private void RequestFrame()
    {
        if (_frameRequested) return;
        _frameRequested = true;
        Dispatcher.Post(ScheduleFrame);
    }

    /// <summary>Typing should show without delay, so it does not wait for the frame interval.</summary>
    private void RequestImmediateRender()
    {
        ContentChanged = true;
        CancelRenderTimer();
        _frameRequested = true;
        if (_immediatePosted) return;
        _immediatePosted = true;
        Dispatcher.Post(() =>
        {
            _immediatePosted = false;
            if (!_frameRequested) return;
            CancelRenderTimer();
            _frameRequested = false;
            DrawFrame();
        });
    }

    private void ScheduleFrame()
    {
        if (!IsRunning || _renderTimer is not null || !_frameRequested) return;
        _renderTimer = Dispatcher.Schedule(_lastFrame + FrameInterval() - Dispatcher.Now, () =>
        {
            _renderTimer = null;
            if (!_frameRequested) return;
            _frameRequested = false;
            DrawFrame();
        });
    }

    /// <summary>
    /// Twice the usual cost of a frame, so that a long transcript never keeps more than about half a processor core busy. The median ignores
    /// single slow frames.
    /// </summary>
    private TimeSpan FrameInterval()
    {
        var count = Math.Min(_frameCount, _frameCosts.Length);
        if (_viewChanged || count == 0) return MinInterval;
        Span<TimeSpan> costs = stackalloc TimeSpan[count];
        _frameCosts.AsSpan(0, count).CopyTo(costs);
        costs.Sort();
        var interval = costs[count / 2] * 2;
        return interval < MinInterval ? MinInterval : interval > MaxInterval ? MaxInterval : interval;
    }

    private void DrawFrame()
    {
        if (!IsRunning) return;
        var measured = ContentChanged;
        _viewChanged = false;
        _lastFrame = Dispatcher.Now;
        RenderFrame();
        if (measured) _frameCosts[_frameCount++ % _frameCosts.Length] = Dispatcher.Now - _lastFrame;
    }

    private void CancelRenderTimer()
    {
        _renderTimer?.Dispose();
        _renderTimer = null;
    }

    // ---- Input ----

    private readonly List<Func<KeyEvent, bool>> _keyListeners = [];
    private readonly List<Func<string, bool>> _rawListeners = [];

    /// <summary>Called for keys that nobody used.</summary>
    public event Action<KeyEvent>? UnhandledKey;

    /// <summary>Called on Ctrl+Shift+D.</summary>
    public Action? OnDebug { get; set; }

    /// <summary>Sees every key press before the focused component does. A listener returns true to keep the key. Dispose the result to stop.</summary>
    public IDisposable AddInputListener(Func<KeyEvent, bool> listener) => Add(_keyListeners, listener);

    /// <summary>Like <see cref="AddInputListener"/>, for whole input sequences of the terminal, before they are read as keys.</summary>
    public IDisposable AddRawInputListener(Func<string, bool> listener) => Add(_rawListeners, listener);

    private static Registration Add<T>(List<T> list, T item)
    {
        list.Add(item);
        return new(() => list.Remove(item));
    }

    private sealed class Registration(Action remove) : IDisposable
    {
        private Action? _remove = remove;
        public void Dispose() => Interlocked.Exchange(ref _remove, null)?.Invoke();
    }

    private static bool AnyHandles<T>(List<Func<T, bool>> listeners, T input)
    {
        if (listeners.Count == 0) return false;
        foreach (var listener in listeners.ToArray())
            if (listener(input)) return true;
        return false;
    }

    /// <summary>Handles one input sequence, as the terminal delivers it.</summary>
    internal void HandleInput(string data)
    {
        if (!IsRunning || ConsumeColorReply(data) || ConsumeSchemeReport(data) || AnyHandles(_rawListeners, data) || ConsumeCellSize(data)) return;
        if (HandleSequence(data)) return;
        if (data.StartsWith("\x1b[200~", StringComparison.Ordinal))
        {
            var end = data.LastIndexOf("\x1b[201~", StringComparison.Ordinal);
            SendKey(KeyEvent.Paste(data[6..(end < 6 ? data.Length : end)]));
        }
        else if (Keys.Decode(data) is { } key) SendKey(key);
    }

    /// <summary>Handles sequences that are no keys, such as mouse reports.</summary>
    protected virtual bool HandleSequence(string data) => MouseReport.IsReport(data);

    /// <summary>Handles keys of the renderer itself, before listeners get them.</summary>
    protected virtual bool HandleViewportKey(KeyEvent key) => false;

    /// <summary>Handles a key as if it was typed.</summary>
    public void SendKey(KeyEvent key)
    {
        if (HandleViewportKey(key)) return;
        var isRelease = key.Phase == KeyPhase.Release;
        if (!isRelease && AnyHandles(_keyListeners, key)) { RequestRender(); return; }
        if (OnDebug is not null && key.Matches("ctrl+shift+d"))
        {
            if (!isRelease) OnDebug();
            return;
        }
        RepairFocus();
        if (FocusedComponent is IFocusable focused)
        {
            if (isRelease && focused is not IFocusOptions { WantsKeyRelease: true }) return;
            if (!focused.HandleKey(key) && !isRelease) UnhandledKey?.Invoke(key);
            RequestImmediateRender();
        }
        else if (!isRelease) UnhandledKey?.Invoke(key);
    }

    // ---- Focus ----

    /// <summary>
    /// The overlay that gets the focus back. When another component took the focus from it, <see cref="BlockedBy"/> is that component, and
    /// the overlay (or <see cref="Target"/>) follows when that component gives the focus away.
    /// </summary>
    private sealed record FocusRestore(OverlayHandle Overlay, IComponent? BlockedBy = null, bool HasTarget = false, IComponent? Target = null);

    private readonly List<OverlayHandle> _overlays = [];
    private FocusRestore? _focusRestore;
    private int _overlayOrder;

    public IComponent? FocusedComponent { get; private set; }

    /// <summary>Gives the keyboard focus to a component. Only an <see cref="IFocusable"/> gets keys.</summary>
    public void SetFocus(IComponent? component) => SetFocus(component, keepRestore: false);

    private void SetFocus(IComponent? next, bool keepRestore)
    {
        ContentChanged = true; // The cursor moves
        var previous = FocusedComponent;
        var previousOverlay = FindOverlay(previous, visible: true);
        var restore = VisibleFocusRestore();
        if (next is not null && FindOverlay(next) is null)
        {
            if (restore?.BlockedBy is not null && restore.BlockedBy == previous)
            {
                if (restore.HasTarget || !IsMounted(restore.BlockedBy)) next = ResumeFocus(restore);
                else _focusRestore = restore with { BlockedBy = next };
            }
            else if (previousOverlay is not null && restore?.Overlay == previousOverlay && !IsFocusAncestor(previousOverlay, next))
                _focusRestore = new(previousOverlay, next);
        }
        else if (next is null)
        {
            if (restore?.BlockedBy is not null && restore.BlockedBy == previous) next = ResumeFocus(restore);
            else if (!keepRestore) _focusRestore = null;
        }

        if (previous is IFocusable old) old.Focused = false;
        FocusedComponent = next;
        if (next is IFocusable now) now.Focused = true;
        if (FindOverlay(next, visible: true) is { } overlay) _focusRestore = new(overlay);
        RequestRender();
    }

    private IComponent? ResumeFocus(FocusRestore restore)
    {
        if (!restore.HasTarget) return restore.Overlay.Component;
        _focusRestore = null;
        return restore.Target;
    }

    private OverlayHandle? FindOverlay(IComponent? component, bool visible = false) =>
        component is null ? null : _overlays.Find(overlay => overlay.Component == component && (!visible || IsVisible(overlay)));

    private FocusRestore? VisibleFocusRestore() => _focusRestore is { } restore && IsOverlayShown(restore.Overlay) ? restore : null;

    private void ClearFocusRestore(OverlayHandle overlay)
    {
        if (_focusRestore?.Overlay == overlay) _focusRestore = null;
    }

    private bool IsFocusAncestor(OverlayHandle overlay, IComponent component)
    {
        var visited = new HashSet<IComponent>();
        for (var current = overlay.PreviousFocus; current is not null && visited.Add(current); current = FindOverlay(current)?.PreviousFocus)
            if (current == component) return true;
        return false;
    }

    /// <summary>The components at the top level.</summary>
    protected virtual IReadOnlyList<IComponent> MountedRoots => Children;

    private bool IsMounted(IComponent component) => MountedRoots.Any(root => Contains(root, component));

    private static bool Contains(IComponent root, IComponent target) =>
        root == target || root is Container container && container.Children.Any(child => Contains(child, target));

    /// <summary>Moves the focus when its overlay no longer shows, or back to an overlay that should have it.</summary>
    private void RepairFocus()
    {
        if (FindOverlay(FocusedComponent) is { } focused)
        {
            if (IsVisible(focused)) return;
            if (TopOverlay() is { } top) SetFocus(top.Component);
            else SetFocus(focused.PreviousFocus, keepRestore: true);
            if (FindOverlay(FocusedComponent) is not null) return;
        }
        if (VisibleFocusRestore() is not { } restore) return;
        if (restore.BlockedBy is null || restore.BlockedBy != FocusedComponent && !restore.HasTarget) SetFocus(restore.Overlay.Component);
        else if (restore.BlockedBy != FocusedComponent)
        {
            _focusRestore = null;
            SetFocus(restore.Target);
        }
    }

    // ---- Overlays ----

    protected bool HasOverlayEntries => _overlays.Count > 0;
    public bool HasVisibleOverlay => _overlays.Exists(IsVisible);
    protected bool IsOverlayFocused => FindOverlay(FocusedComponent, visible: true) is not null;

    private bool IsVisible(OverlayHandle overlay) => !overlay.IsHidden && overlay.Options.Visible?.Invoke(Terminal.Columns, Terminal.Rows) != false;
    internal bool IsOverlayShown(OverlayHandle overlay) => _overlays.Contains(overlay) && IsVisible(overlay);

    private OverlayHandle? TopOverlay() => _overlays.Where(overlay => !overlay.Options.NonCapturing && IsVisible(overlay)).MaxBy(overlay => overlay.Order);

    /// <summary>Shows a component above everything else, and focuses it unless the options say otherwise.</summary>
    public OverlayHandle ShowOverlay(IComponent component, OverlayOptions? options = null)
    {
        var overlay = new OverlayHandle(this, component, options ?? new(), FocusedComponent) { Order = ++_overlayOrder };
        _overlays.Add(overlay);
        if (!overlay.Options.NonCapturing && IsVisible(overlay)) SetFocus(component);
        HideTerminalCursor();
        RequestRender();
        return overlay;
    }

    /// <summary>Removes the overlay that was shown last.</summary>
    public void HideOverlay()
    {
        if (_overlays.Count > 0) RemoveOverlay(_overlays[^1]);
    }

    internal void RemoveOverlay(OverlayHandle overlay)
    {
        if (!_overlays.Contains(overlay)) return;
        ClearFocusRestore(overlay);
        foreach (var other in _overlays)
            if (other != overlay && other.PreviousFocus == overlay.Component) other.PreviousFocus = overlay.PreviousFocus;
        _overlays.Remove(overlay);
        if (FocusedComponent == overlay.Component) SetFocus(TopOverlay()?.Component ?? overlay.PreviousFocus);
        if (_overlays.Count == 0) HideTerminalCursor();
        RequestRender();
    }

    internal void SetOverlayHidden(OverlayHandle overlay, bool hidden)
    {
        if (overlay.IsHidden == hidden) return;
        overlay.IsHidden = hidden;
        if (hidden)
        {
            ClearFocusRestore(overlay);
            if (FocusedComponent == overlay.Component) SetFocus(TopOverlay()?.Component ?? overlay.PreviousFocus);
        }
        else if (!overlay.Options.NonCapturing && IsOverlayShown(overlay))
        {
            overlay.Order = ++_overlayOrder;
            SetFocus(overlay.Component);
        }
        RequestRender();
    }

    internal void FocusOverlay(OverlayHandle overlay)
    {
        if (!IsOverlayShown(overlay)) return;
        overlay.Order = ++_overlayOrder;
        SetFocus(overlay.Component);
    }

    internal void UnfocusOverlay(OverlayHandle overlay, IComponent? target, bool hasTarget)
    {
        var isFocused = FocusedComponent == overlay.Component;
        var restore = _focusRestore?.Overlay == overlay ? _focusRestore : null;
        if (!isFocused && restore is null) return;
        if (restore?.BlockedBy is not null && restore.BlockedBy == FocusedComponent)
        {
            // Something else has the focus. Only change what happens when it gives the focus away.
            _focusRestore = hasTarget ? restore with { HasTarget = true, Target = target } : null;
            RequestRender();
            return;
        }
        ClearFocusRestore(overlay);
        if (isFocused || hasTarget)
        {
            var top = TopOverlay();
            SetFocus(hasTarget ? target : top is not null && top != overlay ? top.Component : overlay.PreviousFocus);
        }
        RequestRender();
    }

    /// <summary>An overlay keeps the focus when a control inside it is clicked.</summary>
    private protected IComponent ResolveMouseFocus(IComponent component)
    {
        for (var i = _overlays.Count - 1; i >= 0; i--)
            if (IsVisible(_overlays[i]) && Contains(_overlays[i].Component, component)) return _overlays[i].Component;
        return component;
    }

    /// <summary>Sends a mouse event to the topmost overlay at its position.</summary>
    private protected (bool Hit, MouseResult? Result) DispatchMouseToOverlay(MouseEvent e)
    {
        var overlay = _overlays.Where(overlay => IsVisible(overlay) && overlay.LastBounds?.Contains(e.ScreenX, e.ScreenY) == true).MaxBy(overlay => overlay.Order);
        if (overlay?.LastBounds is not { } bounds) return (false, null);
        var result = MouseDispatch.Dispatch(overlay.Component, e with
        {
            X = e.ScreenX - bounds.Column, Y = e.ScreenY - bounds.Row, Width = bounds.Width, Height = bounds.Height,
        });
        return (true, result is { Focus: true } ? result with { FocusTarget = overlay.Component as IFocusable } : result);
    }

    public override void Invalidate()
    {
        foreach (var root in MountedRoots) root.Invalidate();
        foreach (var overlay in _overlays) overlay.Component.Invalidate();
    }

    private protected string ResolveFakeCursors(string line) => LineComposer.ResolveFakeCursors(line, ShowHardwareCursor);

    /// <summary>Draws the overlays over the bottom screen of the lines.</summary>
    private protected string[] CompositeOverlays(string[] lines, int width, int height)
    {
        if (_overlays.Count == 0) return lines;
        var rendered = new List<(IReadOnlyList<string> Lines, OverlayBounds Bounds)>();
        var needed = Math.Max(lines.Length, height);
        foreach (var overlay in _overlays) overlay.LastBounds = null;
        foreach (var overlay in _overlays.Where(IsVisible).OrderBy(overlay => overlay.Order).ToArray())
        {
            var (overlayWidth, maxHeight) = overlay.Options.ResolveSize(width, height);
            IReadOnlyList<string> content = [.. overlay.Component.Render(overlayWidth).Take(maxHeight ?? int.MaxValue).Select(ResolveFakeCursors)];
            var bounds = overlay.Options.ResolvePosition(overlayWidth, content.Count, width, height);
            overlay.LastBounds = bounds;
            rendered.Add((content, bounds));
            needed = Math.Max(needed, bounds.Row + content.Count);
        }
        var result = new string[needed];
        Array.Fill(result, "");
        lines.CopyTo(result, 0);
        var viewportStart = needed - height;
        foreach (var (content, bounds) in rendered)
        {
            LineComposer.HideImagesUnder(result, bounds, viewportStart);
            for (var i = 0; i < content.Count; i++)
            {
                var row = viewportStart + bounds.Row + i;
                if (row >= 0 && row < needed) result[row] = LineComposer.Composite(result[row], content[i], bounds.Column, bounds.Width, width);
            }
        }
        return result;
    }

    /// <summary>Finds the cursor marker on the bottom screen and removes it.</summary>
    private protected static (int Row, int Column)? ExtractCursor(string[] lines, int height)
    {
        for (var row = lines.Length - 1; row >= Math.Max(0, lines.Length - height); row--)
        {
            var marker = lines[row].IndexOf(LineComposer.CursorMarker, StringComparison.Ordinal);
            if (marker < 0) continue;
            var column = AnsiText.VisibleWidth(lines[row][..marker]);
            lines[row] = lines[row].Replace(LineComposer.CursorMarker, "");
            return (row, column);
        }
        return null;
    }

    // ---- What the terminal reports ----

    [GeneratedRegex(@"^\x1b\[6;(\d+);(\d+)t$")]
    private static partial Regex CellSizeReport { get; }

    private void QueryCellSize()
    {
        if (IsRunning && TerminalCapabilities.Current.Images != ImageProtocol.None) Terminal.Write("\x1b[16t");
    }

    private bool ConsumeCellSize(string data)
    {
        if (!data.StartsWith("\x1b[6;", StringComparison.Ordinal)) return false;
        var match = CellSizeReport.Match(data);
        if (!match.Success) return false;
        if (int.TryParse(match.Groups[1].ValueSpan, out var height) && int.TryParse(match.Groups[2].ValueSpan, out var width) && height > 0 && width > 0)
        {
            TerminalImages.CellPixels = new(width, height);
            Invalidate();
            RequestRender();
        }
        return true;
    }

    private bool _schemeNotifications;

    /// <summary>Raised when the terminal switches between a dark and a light theme.</summary>
    public event Action<TerminalColorScheme>? ColorSchemeChanged;

    /// <summary>Asks the terminal to report changes of its theme.</summary>
    public void SetColorSchemeNotifications(bool enabled)
    {
        if (_schemeNotifications == enabled) return;
        _schemeNotifications = enabled;
        if (IsRunning) Terminal.Write(enabled ? "\x1b[?2031h" : "\x1b[?2031l");
    }

    private bool ConsumeSchemeReport(string data)
    {
        if (TerminalColorReplies.ParseScheme(data) is not { } scheme) return false;
        ColorSchemeChanged?.Invoke(scheme);
        return true;
    }

    private const int PaletteSize = 16;

    private sealed class ColorQuery
    {
        public readonly Dictionary<int, RgbColor?> Replies = [];
        public Action<TerminalColors>? Deliver;
        public IDisposable? Timer;

        public TerminalColors Result()
        {
            var palette = Enumerable.Range(0, PaletteSize).Select(index => Replies.GetValueOrDefault(index)).ToArray();
            return new(Replies.GetValueOrDefault(TerminalColorReplies.Foreground), Replies.GetValueOrDefault(TerminalColorReplies.Background),
                palette.All(color => color is not null) ? [.. palette.Select(color => color!.Value)] : null);
        }
    }

    // Terminals answer in order, so replies belong to the oldest query. Queries stay here after their timeout to collect late replies.
    private readonly Queue<ColorQuery> _colorQueries = [];

    /// <summary>Asks the terminal for its text color, background and palette.</summary>
    /// <param name="onLateReply">Gets the colors when they arrive after the timeout.</param>
    public Task<TerminalColors> QueryTerminalColorsAsync(TimeSpan timeout, Action<TerminalColors>? onLateReply = null)
    {
        var completion = new TaskCompletionSource<TerminalColors>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.Run(() =>
        {
            var query = new ColorQuery { Deliver = completion.SetResult };
            query.Timer = Dispatcher.Schedule(timeout, () =>
            {
                query.Deliver = onLateReply;
                completion.TrySetResult(query.Result());
            });
            _colorQueries.Enqueue(query);
            var request = new StringBuilder("\x1b]10;?\a\x1b]11;?\a");
            for (var i = 0; i < PaletteSize; i++) request.Append($"\x1b]4;{i};?\a");
            // All terminals answer this one, also those that ignore the others. So its reply ends the query.
            Terminal.Write(request.Append("\x1b[c").ToString());
        });
        return completion.Task;
    }

    private bool ConsumeColorReply(string data)
    {
        if (!_colorQueries.TryPeek(out var query)) return false;
        if (ProcessTerminal.DeviceAttributesReply.IsMatch(data))
        {
            _colorQueries.Dequeue();
            Complete();
            return true;
        }
        if (TerminalColorReplies.Parse(data) is not { } reply) return false;
        if (query.Deliver is not null && query.Replies.TryAdd(reply.Target, reply.Color) && query.Replies.Count == PaletteSize + 2) Complete();
        return true;

        void Complete()
        {
            var deliver = query.Deliver;
            query.Deliver = null;
            query.Timer?.Dispose();
            deliver?.Invoke(query.Result());
        }
    }
}
