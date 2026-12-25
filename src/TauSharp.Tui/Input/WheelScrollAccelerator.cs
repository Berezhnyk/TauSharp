namespace TauSharp.Tui;

/// <summary>
/// Turns wheel events into line counts. By default a single notch moves one line and a fast spin up to six lines for each event.
/// macOS accelerates the wheel itself, so there every event is one line.
/// </summary>
/// <param name="lines">Fixed lines for each event. Null accelerates.</param>
public sealed class WheelScrollAccelerator(int? lines = null, bool? accelerate = null)
{
    private const int BurstGap = 5; // Closer events belong to one notch
    private const int GestureGap = 200; // A longer pause ends the gesture
    private const double ReferenceGap = 100; // This gap is one line for each event
    private const int MaxLines = 6;

    private readonly bool _accelerate = accelerate ?? !(OperatingSystem.IsMacOS() && !Env.IsSsh);
    private double _lastTime = double.NegativeInfinity;
    private int _lastDirection;
    private double _averageGap;
    private double _carry;

    /// <summary>Fixed lines for each event, or null to accelerate.</summary>
    public int? Lines
    {
        get;
        set
        {
            field = value;
            _lastTime = double.NegativeInfinity;
        }
    } = lines;

    /// <param name="direction">-1 or 1.</param>
    /// <param name="now">Time in milliseconds.</param>
    public int Next(int direction, double now)
    {
        if (Lines is { } fixedLines) return Math.Max(1, fixedLines);
        if (!_accelerate) return 1;
        var gap = now - _lastTime;
        var sameGesture = direction == _lastDirection && gap <= GestureGap;
        _lastTime = now;
        _lastDirection = direction;
        if (!sameGesture)
        {
            _averageGap = _carry = 0;
            return 1;
        }
        if (gap < BurstGap) return 1;
        _averageGap = _averageGap == 0 ? gap : (_averageGap + gap) / 2;
        var count = Math.Clamp(ReferenceGap / _averageGap, 1, MaxLines) + _carry;
        var whole = (int)count;
        _carry = count - whole;
        return whole;
    }
}
