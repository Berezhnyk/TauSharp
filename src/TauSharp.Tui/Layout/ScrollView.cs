namespace TauSharp.Tui;

public enum ScrollbarMode
{
    Hidden,
    /// <summary>Shows for a moment after scrolling, and while the mouse is over it.</summary>
    Auto,
    Always,
}

public sealed record ScrollViewOptions
{
    /// <summary>Stays at the end while content is added, until the user scrolls up.</summary>
    public bool FollowEnd { get; init; }
    /// <summary>The view that keys scroll.</summary>
    public bool Primary { get; init; }
    /// <summary>Does not scroll the view around this one when this one is at its end.</summary>
    public bool ContainOverscroll { get; init; }
    public ScrollbarMode Scrollbar { get; init; }
    public Func<string, string> ScrollbarTrackStyle { get; init; } = text => $"\x1b[90m{text}\x1b[39m";
    public Func<string, string> ScrollbarThumbStyle { get; init; } = text => $"\x1b[37m{text}\x1b[39m";
    public TimeSpan ScrollbarHideDelay { get; init; } = TimeSpan.FromSeconds(1);
}

/// <summary>What a scroll view needs from the interface that shows it.</summary>
/// <param name="RequestLayout">Draws again after the content changed, and not only its position.</param>
internal sealed record ScrollHost(Action RequestRender, IUiDispatcher Dispatcher, Action RequestLayout);

/// <summary>Shows a part of a higher component. Scrolls only in fullscreen mode, as part of the layout root.</summary>
public sealed class ScrollView(IComponent child, ScrollViewOptions? options = null) : Container(child)
{
    private readonly IComponent _child = child;
    private ScrollHost? _host;
    private int _contentHeight;
    private bool _followSuppressed; // At the end, but not following it
    // Kept only while not following, to find the top row again after a change of the width.
    private ChildLines? _content;
    // The place that the last change of the width scrolled to. Finding a new one at each width would drift up when resizing back and forth.
    private ChildLines.Anchor? _resizeAnchor;
    private bool _barShown;
    private IDisposable? _barTimer;

    public ScrollViewOptions Options { get; } = options ?? new();
    internal IComponent Child => _child;
    public int ScrollTop { get; private set; }
    public int ViewportHeight { get; private set; }
    public bool IsFollowingEnd { get; private set; } = options?.FollowEnd ?? false;
    public ScrollbarMode Scrollbar { get; private set; } = options?.Scrollbar ?? ScrollbarMode.Hidden;
    internal bool IsScrollbarActive { get; private set; }
    internal bool IsScrollbarVisible => Scrollbar switch
    {
        ScrollbarMode.Always => ViewportHeight > 0,
        ScrollbarMode.Auto => _contentHeight > ViewportHeight && _barShown,
        _ => false,
    };

    private int MaxScrollTop => Math.Max(0, _contentHeight - ViewportHeight);

    public void SetScrollbar(ScrollbarMode mode)
    {
        if (mode == Scrollbar) return;
        Scrollbar = mode;
        if (mode != ScrollbarMode.Auto) HideBar();
        else if (IsScrollbarActive) ShowBar();
        _host?.RequestRender();
    }

    internal int ContentWidth(int width) => Scrollbar == ScrollbarMode.Always && width > 1 ? width - 1 : width;

    private void ShowBar()
    {
        if (Scrollbar != ScrollbarMode.Auto || _contentHeight <= ViewportHeight) return;
        HideBar();
        _barShown = true;
        if (!IsScrollbarActive) _barTimer = _host?.Dispatcher.Schedule(Options.ScrollbarHideDelay, () => { HideBar(); _host.RequestRender(); });
    }

    private void HideBar()
    {
        _barShown = false;
        _barTimer?.Dispose();
        _barTimer = null;
    }

    /// <summary>The mouse is over the scrollbar, or drags it.</summary>
    internal void SetScrollbarActive(bool active)
    {
        if (active == IsScrollbarActive) return;
        IsScrollbarActive = active;
        ShowBar();
        _host?.RequestRender();
    }

    private void MoveTo(int top, bool following, bool suppressed, bool showBar = false)
    {
        var moved = top != ScrollTop;
        if (!moved && following == IsFollowingEnd && suppressed == _followSuppressed) return;
        (ScrollTop, IsFollowingEnd, _followSuppressed) = (top, following, suppressed);
        if (moved)
        {
            _resizeAnchor = null;
            showBar = true;
        }
        if (showBar) ShowBar();
        _host?.RequestRender();
    }

    /// <summary>
    /// Adds content above what the child shows now. It is called once, before the reader leaves the end, so that a long transcript can start
    /// with its last part. The child must be a <see cref="Container"/>.
    /// </summary>
    public Action? LoadEarlier { get; set; }

    /// <summary>Loads the earlier content and keeps the visible rows in place. Returns whether there was any.</summary>
    public bool Reveal()
    {
        if (LoadEarlier is not { } load) return false;
        LoadEarlier = null;
        var width = (_child as Container)?.RenderedLines?.Width;
        load();
        if (width is { } w)
        {
            var height = ((Container)_child).RenderChildLines(w).Height;
            ScrollTop += Math.Max(0, height - _contentHeight);
            _contentHeight = height;
            (_content, _resizeAnchor) = (null, null);
        }
        _host?.RequestLayout();
        return true;
    }

    /// <param name="disableFollow">Does not follow the end from now on, even when this is the end.</param>
    public void ScrollTo(int top, bool disableFollow = false)
    {
        if (top < MaxScrollTop)
        {
            var before = ScrollTop;
            if (Reveal()) top += ScrollTop - before;
        }
        top = Math.Clamp(top, 0, MaxScrollTop);
        var atEnd = top == MaxScrollTop;
        MoveTo(top, Options.FollowEnd && atEnd && !disableFollow, atEnd && disableFollow);
    }

    /// <summary>Scrolls by a number of lines, and returns how many were left at the end of the content.</summary>
    public int ScrollBy(int lines)
    {
        if (lines == 0) return 0;
        if (lines < 0) Reveal();
        var start = IsFollowingEnd ? MaxScrollTop : ScrollTop;
        var top = (int)Math.Clamp((long)start + lines, 0, MaxScrollTop);
        MoveTo(top, Options.FollowEnd && top == MaxScrollTop, false);
        return lines - (top - start);
    }

    public void ScrollToStart()
    {
        Reveal();
        MoveTo(0, Options.FollowEnd && MaxScrollTop == 0, false, showBar: true);
    }

    public void ScrollToEnd() => MoveTo(MaxScrollTop, Options.FollowEnd, false, showBar: true);

    internal void UpdateLayout(int contentHeight, int viewportHeight, ScrollHost host)
    {
        (_contentHeight, ViewportHeight, _host) = (contentHeight, viewportHeight, host);
        var previous = _content;
        // A component that adds rows around its children makes their lines useless here.
        var content = _child is Container { RenderedLines: { } lines } && lines.Height == contentHeight ? lines : null;
        ChildLines.Anchor? anchor = null;
        if (IsFollowingEnd) ScrollTop = MaxScrollTop;
        else
        {
            var top = ScrollTop;
            // After a change of the width the same row number shows other content, so look for the text that was at the top.
            if (content is not null && previous is not null && content.Width != previous.Width)
            {
                anchor = _resizeAnchor ?? previous.AnchorAt(top);
                if (anchor is not null && content.RowOf(anchor) is { } row) top = row;
                else anchor = null;
            }
            ScrollTop = Math.Clamp(top, 0, MaxScrollTop);
            // The reader is still at that text, even when the end is in view now.
            if (anchor is not null && ScrollTop == MaxScrollTop) _followSuppressed = true;
        }
        if (ScrollTop < MaxScrollTop) _followSuppressed = false;
        if (Options.FollowEnd && ScrollTop == MaxScrollTop && !_followSuppressed) IsFollowingEnd = true;

        if (IsFollowingEnd) (_content, _resizeAnchor) = (null, null);
        else
        {
            _content = content;
            if (anchor is not null) _resizeAnchor = anchor;
            else if (content != previous) _resizeAnchor = null;
        }
        if (_contentHeight <= ViewportHeight) HideBar();
        // The last part alone may not fill the screen.
        if (LoadEarlier is not null && _contentHeight < ViewportHeight * 2) host.Dispatcher.Post(() => Reveal());
    }

    public override void AddChild(IComponent component) => throw SingleChild();
    public override void InsertChild(int index, IComponent component) => throw SingleChild();
    public override void RemoveChild(IComponent component) => throw SingleChild();
    public override void Clear() => throw SingleChild();
    private static NotSupportedException SingleChild() => new("A scroll view always has exactly one child.");

    public override IReadOnlyList<string> Render(int width)
    {
        var contentWidth = ContentWidth(width);
        var lines = _child.Render(contentWidth);
        return contentWidth == width ? lines : [.. lines.Select(line => line + " ")];
    }
}
