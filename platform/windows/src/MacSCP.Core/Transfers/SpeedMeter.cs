namespace MacSCP.Core.Transfers;

/// <summary>
/// Speed from a short sliding window, so it follows the current rate. Times are seconds, passed in. The first
/// sample is the baseline: a transfer resumed at 4 GB does not report a 4 GB burst.
/// </summary>
public sealed class SpeedMeter(double window = 3)
{
    private readonly List<(double Time, long Bytes)> _samples = [];

    public void Record(long totalBytes, double time)
    {
        if (_samples.Count > 0 && (time < _samples[^1].Time || totalBytes < _samples[^1].Bytes)) return;
        _samples.Add((time, totalBytes));
        int old = 0;
        while (_samples.Count - old > 2 && _samples[old + 1].Time <= time - window) old++;
        _samples.RemoveRange(0, old);
    }

    public double BytesPerSecond(double now)
    {
        if (_samples.Count < 2 || now - _samples[^1].Time >= window) return 0;   // Nothing for a whole window: stalled.
        double span = _samples[^1].Time - _samples[0].Time;
        return span > 0 ? (_samples[^1].Bytes - _samples[0].Bytes) / span : 0;
    }

    public TimeSpan? Remaining(long bytes, double now) =>
        BytesPerSecond(now) is > 0 and var speed ? TimeSpan.FromSeconds(Math.Min(bytes / speed, 8640000)) : null;

    public void Reset() => _samples.Clear();
}
