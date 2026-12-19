using System.Globalization;

namespace Ollameter.Core.Tests;

public class GpuReadingTests
{
    [Fact]
    public void SurvivesTheTripBetweenProcesses()
    {
        var reading = new GpuReading(97, 21_474_836_480, 25_769_803_776, 312.457, 68);
        Assert.Equal("97;21474836480;25769803776;312.457;68", reading.ToLine());
        Assert.Equal(reading, GpuReading.Parse(reading.ToLine()));
    }

    [Fact]
    public void MissingReadingsStayMissing()
    {
        var reading = new GpuReading(0, null, null, null, null);
        Assert.Equal("0;;;;", reading.ToLine());
        Assert.Equal(reading, GpuReading.Parse("0;;;;"));
    }

    [Fact]
    public void DecimalsDoNotDependOnTheRegion()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal("5;1;2;16.5;40", new GpuReading(5, 1, 2, 16.5, 40).ToLine());
            Assert.Equal(16.5, GpuReading.Parse("5;1;2;16.5;40")!.Value.PowerWatts);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(";;;;")]
    [InlineData(";;;30;50")]
    [InlineData("97;1;2")]
    [InlineData("nonsense")]
    public void AnythingElseIsNoReading(string line) => Assert.Null(GpuReading.Parse(line));
}

public class RestartScheduleTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    /// <summary>Seconds until it may start again.</summary>
    private static int Delay(RestartSchedule schedule, DateTimeOffset now)
    {
        for (var seconds = 0; seconds < 1000; seconds++)
            if (schedule.MayStart(now.AddSeconds(seconds))) return seconds;
        return -1;
    }

    [Fact]
    public void RepeatedFailuresWaitLongerEachTime()
    {
        var schedule = new RestartSchedule();
        var now = Start;
        Assert.True(schedule.MayStart(now));
        var delays = new List<int>();
        for (var attempt = 0; attempt < 6; attempt++)
        {
            schedule.Started(now);
            schedule.Failed(now);
            delays.Add(Delay(schedule, now));
            now = now.AddSeconds(delays[^1]);
        }
        Assert.Equal([2, 5, 15, 60, 300, 300], delays);
    }

    [Fact]
    public void OneFailureAfterWorkingIsNotStruggling()
    {
        var schedule = new RestartSchedule();
        schedule.Started(Start);
        schedule.Failed(Start.AddHours(1));
        Assert.False(schedule.IsStruggling);
        schedule.Started(Start.AddHours(1).AddSeconds(2));
        schedule.Failed(Start.AddHours(1).AddSeconds(4));
        Assert.True(schedule.IsStruggling);
        // A helper that then runs for a while has recovered.
        var recovered = Start.AddHours(2);
        schedule.Started(recovered);
        schedule.Failed(recovered.AddMinutes(5));
        Assert.False(schedule.IsStruggling);
        Assert.Equal(2, Delay(schedule, recovered.AddMinutes(5)));
    }
}
