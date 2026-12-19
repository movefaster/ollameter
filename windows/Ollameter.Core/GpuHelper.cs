using System.Globalization;

namespace Ollameter.Core;

/// <summary>One look at the GPUs. Readings a PC can't give are null.</summary>
public readonly record struct GpuReading(double? Utilization, ulong? MemoryInUse, ulong? MemoryTotal, double? PowerWatts, double? Temperature)
{
    /// <summary>True when there's neither load nor memory, which a working GPU always reports.</summary>
    public bool IsEmpty => Utilization is null && MemoryInUse is null;

    /// <summary>The line the GPU helper answers with.</summary>
    public string ToLine() => string.Join(
        ';', Text(Utilization), MemoryInUse?.ToString(CultureInfo.InvariantCulture), MemoryTotal?.ToString(CultureInfo.InvariantCulture),
        Text(PowerWatts), Text(Temperature));

    public static GpuReading? Parse(string line)
    {
        var fields = line.Split(';');
        if (fields.Length != 5) return null;
        var reading = new GpuReading(Number(fields[0]), Bytes(fields[1]), Bytes(fields[2]), Number(fields[3]), Number(fields[4]));
        return reading.IsEmpty ? null : reading;
    }

    private static string? Text(double? value) => value?.ToString("R", CultureInfo.InvariantCulture);

    private static double? Number(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;

    private static ulong? Bytes(string text) =>
        ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
}

/// <summary>
/// When to start the GPU helper again after it stops. It's soon after the first failure, since a graphics driver
/// that has reset is usually back within seconds, and then less and less often.
/// </summary>
public sealed class RestartSchedule
{
    private static readonly TimeSpan[] Delays =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];
    /// <summary>A helper that ran this long was working, so its failure counts as a first one.</summary>
    private static readonly TimeSpan Steady = TimeSpan.FromMinutes(1);

    private int failures;
    private DateTimeOffset startedAt;
    private DateTimeOffset nextStart = DateTimeOffset.MinValue;

    /// <summary>True once it has failed twice in a row, so it may be gone for a while.</summary>
    public bool IsStruggling => failures >= 2;

    public bool MayStart(DateTimeOffset now) => now >= nextStart;

    public void Started(DateTimeOffset now) => startedAt = now;

    public void Failed(DateTimeOffset now)
    {
        if (now - startedAt >= Steady) failures = 0;
        nextStart = now + Delays[Math.Min(failures, Delays.Length - 1)];
        failures += 1;
    }
}
