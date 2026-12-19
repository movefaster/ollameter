namespace Ollameter.Core;

/// <summary>
/// The generation speeds behind the window's 60-second chart. A server that only reports a request's speed once
/// it has finished has that stretch filled in afterwards.
/// </summary>
public sealed class SpeedHistory(int limit)
{
    private readonly List<(DateTimeOffset At, double Value)> samples = [];

    public List<double> Values => samples.Select(sample => sample.Value).ToList();

    public void Add(double value, DateTimeOffset at)
    {
        samples.Add((at, value));
        if (samples.Count > limit) samples.RemoveRange(0, samples.Count - limit);
    }

    /// <summary>Sets every sample in a stretch of time, or the one just after it if the stretch fell between samples.</summary>
    public void Fill(DateTimeOffset from, DateTimeOffset to, double value)
    {
        var filled = false;
        for (var index = 0; index < samples.Count; index++)
        {
            var at = samples[index].At;
            if (at < from) continue;
            if (at > to && filled) return;
            samples[index] = (at, value);
            filled = true;
            if (at > to) return;
        }
    }
}
