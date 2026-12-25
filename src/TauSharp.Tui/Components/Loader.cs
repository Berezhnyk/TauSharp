namespace TauSharp.Tui;

/// <param name="Frames">Animation frames, shown as they are. Empty hides the indicator.</param>
public sealed record LoaderIndicator(IReadOnlyList<string>? Frames = null, TimeSpan? Interval = null);

/// <summary>A message with a spinner. It runs from its creation until <see cref="Stop"/>.</summary>
public class Loader : Text, IDisposable
{
    private static readonly string[] DefaultFrames = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];

    private readonly TuiBase _tui;
    private readonly Func<string, string> _spinnerColor, _messageColor;
    private IReadOnlyList<string> _frames = DefaultFrames;
    private TimeSpan _interval;
    private bool _isCustom;
    private int _frame;
    private string _message;
    private IDisposable? _timer;
    private (IReadOnlyList<string> Source, IReadOnlyList<string> Lines)? _cache;

    public Loader(TuiBase tui, Func<string, string> spinnerColor, Func<string, string> messageColor, string message = "Loading...", LoaderIndicator? indicator = null)
        : base("", 1, 0)
    {
        (_tui, _spinnerColor, _messageColor, _message) = (tui, spinnerColor, messageColor, message);
        SetIndicator(indicator);
    }

    public void SetIndicator(LoaderIndicator? indicator)
    {
        _isCustom = indicator is not null;
        _frames = indicator?.Frames ?? DefaultFrames;
        _interval = indicator?.Interval is { } interval && interval > TimeSpan.Zero ? interval : TimeSpan.FromMilliseconds(80);
        _frame = 0;
        Start();
    }

    public void SetMessage(string message)
    {
        _message = message;
        Update();
    }

    public void Start()
    {
        Stop();
        Update();
        if (_frames.Count > 1)
            _timer = _tui.Dispatcher.ScheduleRepeating(_interval, () => { _frame = (_frame + 1) % _frames.Count; Update(); });
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    public override void Invalidate()
    {
        base.Invalidate();
        Update();
    }

    private void Update()
    {
        var frame = _frames.Count > 0 ? _frames[_frame] : "";
        if (frame.Length > 0) frame = (_isCustom ? frame : _spinnerColor(frame)) + " ";
        SetText(frame + _messageColor(_message));
        _tui.RequestRender();
    }

    public override IReadOnlyList<string> Render(int width)
    {
        var lines = base.Render(width);
        if (_cache is not { } cache || !ReferenceEquals(cache.Source, lines)) _cache = cache = (lines, ["", .. lines]);
        return cache.Lines;
    }

    public virtual void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }
}

/// <summary>A loader that the user can cancel with Escape.</summary>
public sealed class CancellableLoader(TuiBase tui, Func<string, string> spinnerColor, Func<string, string> messageColor, string message = "Loading...", LoaderIndicator? indicator = null)
    : Loader(tui, spinnerColor, messageColor, message, indicator), IFocusable
{
    private readonly CancellationTokenSource _cancellation = new();

    /// <summary>Cancelled when the user presses Escape.</summary>
    public CancellationToken CancellationToken => _cancellation.Token;
    public Action? OnCancel { get; set; }
    public bool Focused { get; set; }

    public bool HandleKey(KeyEvent key)
    {
        if (!Keybindings.Current.Matches(key, TuiKeybindings.SelectCancel)) return false;
        _cancellation.Cancel();
        OnCancel?.Invoke();
        return true;
    }
}
