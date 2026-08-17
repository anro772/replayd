namespace Replayd.Services.Fps;

/// <summary>
/// Converts a monotonically-increasing counter into a rate, measured across a sliding window.
///
/// The window is what makes the reading steady. ETW delivers present events in ~1s bursts, so
/// differencing consecutive samples gives alternating double-rate and zero. Measuring between the
/// two ends of a window at least as long as the burst interval spans whole bursts either way, so
/// the rate comes out flat.
/// </summary>
public sealed class RateWindow
{
    private readonly List<(long t, long c)> _history = new(32);
    private readonly int _windowMs;

    public RateWindow(int windowMs) => _windowMs = windowMs;

    /// <summary>Discard history — call when the counter's subject changes (e.g. a different process).</summary>
    public void Reset() => _history.Clear();

    /// <summary>Record a cumulative counter reading at time <paramref name="tMs"/>.</summary>
    public void Add(long tMs, long cumulative)
    {
        _history.Add((tMs, cumulative));

        // Keep exactly one sample older than the window. Dropping every out-of-window sample would
        // shrink the span toward zero and make the rate jumpy again.
        int cut = 0;
        while (cut + 1 < _history.Count && tMs - _history[cut + 1].t >= _windowMs) cut++;
        if (cut > 0) _history.RemoveRange(0, cut);
    }

    /// <summary>
    /// Rate per second across the current window. False when there isn't yet enough history —
    /// report nothing rather than a zero the caller would have to explain away.
    /// </summary>
    public bool TryRate(out int rate, double minSpanSeconds = 0.2)
    {
        rate = 0;
        if (_history.Count < 2) return false;

        var oldest = _history[0];
        var newest = _history[^1];
        double span = (newest.t - oldest.t) / 1000.0;
        if (span < minSpanSeconds) return false;

        rate = (int)Math.Round((newest.c - oldest.c) / span);
        return true;
    }
}
