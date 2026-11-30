using System.Globalization;
using Verso.Application.Ingestion;

namespace Verso.UnitTests.Ingestion;

/// <summary>Verso's own five-field cron evaluator for the Database query input (ADR 0025).</summary>
public sealed class CronScheduleTests
{
    private static DateTimeOffset Utc(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static DateTimeOffset? Next(string cron, string after, string zone = "UTC")
    {
        var (schedule, problem) = CronSchedule.Parse(cron);
        Assert.Null(problem);
        return schedule!.Next(Utc(after), CronSchedule.Zone(zone)!);
    }

    [Theory]
    [InlineData("* * * * *", "2026-11-29T10:00:30Z", "2026-11-29T10:01:00Z")]        // strictly after, on the next whole minute
    [InlineData("*/15 * * * *", "2026-11-29T10:00:00Z", "2026-11-29T10:15:00Z")]
    [InlineData("*/15 * * * *", "2026-11-29T10:59:00Z", "2026-11-29T11:00:00Z")]
    [InlineData("0 7 * * 1-5", "2026-11-27T07:00:00Z", "2026-11-30T07:00:00Z")]       // Friday 07:00 -> Monday 07:00
    [InlineData("0 7 * * MON-FRI", "2026-11-28T12:00:00Z", "2026-11-30T07:00:00Z")]   // names
    [InlineData("30 1 1 JAN *", "2026-11-29T00:00:00Z", "2027-01-01T01:30:00Z")]
    [InlineData("0 0 * * 7", "2026-11-28T12:00:00Z", "2026-11-29T00:00:00Z")]          // 7 is Sunday too
    [InlineData("0 9 1,15 * *", "2026-11-02T00:00:00Z", "2026-11-15T09:00:00Z")]       // a list
    [InlineData("0 8-18/5 * * *", "2026-11-29T08:00:00Z", "2026-11-29T13:00:00Z")]     // a range with a step
    [InlineData("0 0 29 2 *", "2026-03-01T00:00:00Z", "2028-02-29T00:00:00Z")]         // the next leap day
    [InlineData("0 12 ? * *", "2026-11-29T00:00:00Z", "2026-11-29T12:00:00Z")]         // ? reads as *
    public void Next_FindsTheFirstScheduledMinuteStrictlyAfter(string cron, string after, string expected) =>
        Assert.Equal(Utc(expected), Next(cron, after));

    [Fact]
    public void BothDayFieldsLimited_EitherMatches()
    {
        // The 13th, or any Friday: 2026-11-29 is a Sunday, so the next is Friday 4 December, before 13 December.
        Assert.Equal(Utc("2026-12-04T00:00:00Z"), Next("0 0 13 * FRI", "2026-11-29T00:00:00Z"));
    }

    [Fact]
    public void TimesAreEvaluatedInTheStepsTimeZone()
    {
        // 07:00 in Nicosia in winter (UTC+2) is 05:00 UTC.
        Assert.Equal(Utc("2026-11-30T05:00:00Z"), Next("0 7 * * *", "2026-11-29T06:00:00Z", "Europe/Nicosia"));
    }

    [Fact]
    public void ALocalTimeSkippedByTheSpringClockChangeDoesNotFire()
    {
        // Europe/Nicosia moves from 03:00 to 04:00 on 29 March 2026: 03:30 doesn't exist that day, so the next is 30 March 03:30 (UTC+3).
        Assert.Equal(Utc("2026-03-30T00:30:00Z"), Next("30 3 * * *", "2026-03-28T23:00:00Z", "Europe/Nicosia"));
    }

    [Fact]
    public void ALocalTimeRepeatedInTheAutumnFiresOnce()
    {
        // Europe/Nicosia goes back from 04:00 to 03:00 on 25 October 2026: 03:30 happens twice; it fires at the first (UTC+3, 00:30 UTC), then the next day.
        var first = Next("30 3 * * *", "2026-10-24T22:00:00Z", "Europe/Nicosia");
        Assert.Equal(Utc("2026-10-25T00:30:00Z"), first);
        var (schedule, _) = CronSchedule.Parse("30 3 * * *");
        Assert.Equal(Utc("2026-10-26T01:30:00Z"), schedule!.Next(first!.Value, CronSchedule.Zone("Europe/Nicosia")!));
    }

    [Fact]
    public void AScheduleThatNeverComesRound_HasNoNext() => Assert.Null(Next("0 0 31 2 *", "2026-11-29T00:00:00Z"));

    [Theory]
    [InlineData("")]
    [InlineData("* * * *")]          // four fields
    [InlineData("* * * * * *")]      // six fields
    [InlineData("60 * * * *")]       // minute out of range
    [InlineData("* 24 * * *")]
    [InlineData("* * 0 * *")]
    [InlineData("* * * 13 *")]
    [InlineData("* * * * 8")]
    [InlineData("5-1 * * * *")]      // backwards
    [InlineData("*/0 * * * *")]      // step 0
    [InlineData("1,,2 * * * *")]     // empty list item
    [InlineData("* * L * *")]        // L, W and # are not supported
    [InlineData("* * 15W * *")]
    [InlineData("* * * * MON#2")]
    [InlineData("* * * FOO *")]
    public void Parse_RefusesWhatItDoesNotSupport(string cron)
    {
        var (schedule, problem) = CronSchedule.Parse(cron);
        Assert.Null(schedule);
        Assert.False(string.IsNullOrWhiteSpace(problem));
    }

    [Theory]
    [InlineData("0 7 * JUL WED")]    // the L of JUL and the W of WED are names, not the unsupported L / W
    [InlineData("0 7 * jul wed")]
    public void Parse_AcceptsNamesThatContainLOrW(string cron) => Assert.Null(CronSchedule.Parse(cron).Problem);

    [Theory]
    [InlineData("Europe/Nicosia")]
    [InlineData("Europe/Luxembourg")]
    [InlineData("UTC")]
    public void Zone_KnowsTheStepsTimeZones(string id) => Assert.NotNull(CronSchedule.Zone(id));

    [Fact]
    public void Zone_ReturnsNullForAnUnknownId() => Assert.Null(CronSchedule.Zone("Mars/Olympus"));
}
