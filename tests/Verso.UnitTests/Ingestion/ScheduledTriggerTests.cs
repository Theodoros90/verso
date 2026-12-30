using System.Text.Json;
using Verso.Application.Ingestion;
using Verso.Domain.Ingestion;

namespace Verso.UnitTests.Ingestion;

/// <summary>The Scheduled trigger's settings, run keys and watch state (ADR 0026). Synthetic values only.</summary>
public sealed class ScheduledTriggerTests
{
    private static JsonElement Config(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 1, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("""{ "cron": "0 1 * * *", "tz": "UTC" }""")]
    [InlineData("""{ "cron": "0 1 * * *", "tz": "UTC", "enabled": false }""")]
    [InlineData("""{ "cron": "0 1 * * *", "tz": "UTC", "enabled": "true" }""")]
    public void Parse_IsNullUnlessSwitchedOn_TheStepIsSimulated(string json) => Assert.Null(ScheduledTriggerSettings.Parse(Config(json)));

    [Fact]
    public void Parse_ReadsASwitchedOnStep()
    {
        var settings = ScheduledTriggerSettings.Parse(Config("""{ "cron": " 0 1 * * * ", "tz": "Europe/Nicosia", "enabled": true, "data": "{\"a\":1}" }"""))!;

        Assert.Equal("0 1 * * *", settings.Cron);
        Assert.Equal("Europe/Nicosia", settings.TimeZone);
        Assert.Equal("0 1 * * * | Europe/Nicosia", settings.Schedule);
        Assert.Equal("{\"a\":1}", settings.Data);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("""{ "reportType": "monthly", "n": 2 }""", true)]
    [InlineData("""{ "schedule": {} }""", false)] // reserved for the fire time
    [InlineData("[1,2]", false)]
    [InlineData("\"text\"", false)]
    [InlineData("{ not json", false)]
    public void ParseData_NeedsAJsonObjectWithoutTheReservedKey(string text, bool valid)
    {
        var (data, problem) = ScheduledTriggerSettings.ParseData(text);

        Assert.Equal(valid, problem is null);
        Assert.Equal(valid, data is not null);
    }

    [Fact]
    public void ParseData_RefusesTooLongText() =>
        Assert.NotNull(ScheduledTriggerSettings.ParseData("{\"a\":\"" + new string('x', ScheduledTriggerSettings.MaxDataChars) + "\"}").Problem);

    [Fact]
    public void RunKey_IsTheScheduledMinuteInUtc_SoTheSameTimeNeverStartsTwoRuns()
    {
        Assert.Equal("sched:202612010100", ScheduledTriggerKeys.RunKey(T0));
        Assert.Equal(ScheduledTriggerKeys.RunKey(T0), ScheduledTriggerKeys.RunKey(new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.FromHours(2)))); // the same instant
        Assert.NotEqual(ScheduledTriggerKeys.RunKey(T0), ScheduledTriggerKeys.RunKey(T0.AddMinutes(1)));
    }

    [Fact]
    public void Watch_RetriesTheSameTimeUntilTheNextScheduledTimeComes()
    {
        var watch = ScheduleWatch.Start(Guid.NewGuid(), "trigger", "nightly", "0 1 * * * | UTC", T0);

        var first = watch.Fail("schedule.run_not_started", T0, T0.AddSeconds(5), T0.AddMinutes(1), T0.AddDays(1));
        Assert.True(first);                       // an outage starts
        Assert.Equal(T0, watch.RetryOf);          // the same time is retried, so the run key stays
        Assert.Equal(T0.AddMinutes(1), watch.NextDueAt);

        Assert.False(watch.Fail("schedule.run_not_started", T0, T0.AddMinutes(1), T0.AddMinutes(2), T0.AddDays(1))); // still the same outage

        // The next scheduled time comes before the retry: the old time is given up.
        watch.Fail("schedule.run_not_started", T0, T0.AddMinutes(3), T0.AddMinutes(4), T0.AddMinutes(4));
        Assert.Null(watch.RetryOf);
        Assert.Equal(T0.AddMinutes(4), watch.NextDueAt);

        Assert.True(watch.Succeed(T0.AddMinutes(4), T0.AddDays(1))); // recovered
        Assert.Null(watch.FailingSince);
        Assert.Null(watch.LastCode);
        Assert.Equal(T0.AddDays(1), watch.NextDueAt);
    }

    [Fact]
    public void Watch_ANewPublishedScheduleDropsAPendingRetry()
    {
        var watch = ScheduleWatch.Start(Guid.NewGuid(), "trigger", "nightly", "0 1 * * * | UTC", T0);
        watch.Fail("schedule.run_not_started", T0, T0, T0.AddMinutes(1), T0.AddDays(1));

        watch.Reschedule("nightly", "0 2 * * * | UTC", T0.AddHours(1));

        Assert.Null(watch.RetryOf);
        Assert.Equal(T0.AddHours(1), watch.NextDueAt);
        Assert.Equal("0 2 * * * | UTC", watch.Schedule);
    }

    [Fact]
    public void Options_NeverRetryFasterThanTenSeconds() =>
        Assert.Equal(TimeSpan.FromSeconds(10), new ScheduledTriggerOptions { RetryInterval = TimeSpan.FromSeconds(1) }.EffectiveRetryInterval);
}
