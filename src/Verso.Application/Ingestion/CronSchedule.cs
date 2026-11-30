using System.Globalization;

namespace Verso.Application.Ingestion;

/// <summary>
/// A five-field cron expression (minute, hour, day of month, month, day of week), Verso's own small evaluator (ADR 0025; no package).
/// Supports numbers, <c>*</c>, ranges <c>a-b</c>, steps <c>*/n</c>, <c>a-b/n</c> and <c>a/n</c>, lists, month names JAN–DEC and day names
/// SUN–SAT (0 and 7 are Sunday); <c>?</c> reads as <c>*</c>. When both day fields are limited, either matching is enough (classic cron).
/// <c>L</c>, <c>W</c> and <c>#</c> are refused.
/// </summary>
public sealed class CronSchedule
{
    private static readonly string[] MonthNames = ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"];
    private static readonly string[] DayNames = ["SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT"];

    /// <summary>How far ahead <see cref="Next"/> looks (covers 29 February with a day-of-week limit).</summary>
    private const int MaxDaysAhead = 366 * 8;

    private readonly bool[] _minutes;
    private readonly bool[] _hours;
    private readonly bool[] _daysOfMonth;
    private readonly bool[] _months;
    private readonly bool[] _daysOfWeek;
    private readonly bool _dayOfMonthLimited;
    private readonly bool _dayOfWeekLimited;

    private CronSchedule(bool[] minutes, bool[] hours, bool[] daysOfMonth, bool[] months, bool[] daysOfWeek, bool dayOfMonthLimited, bool dayOfWeekLimited)
    {
        _minutes = minutes;
        _hours = hours;
        _daysOfMonth = daysOfMonth;
        _months = months;
        _daysOfWeek = daysOfWeek;
        _dayOfMonthLimited = dayOfMonthLimited;
        _dayOfWeekLimited = dayOfWeekLimited;
    }

    /// <summary>Reads an expression. Returns the first problem in words for the person writing the step.</summary>
    public static (CronSchedule? Schedule, string? Problem) Parse(string? text)
    {
        var fields = (text ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5)
        {
            return (null, "A cron expression has five fields: minute, hour, day of month, month and day of week, such as 0 7 * * 1-5.");
        }

        var minutes = Field(fields[0], 0, 59, null, "minute");
        var hours = Field(fields[1], 0, 23, null, "hour");
        var days = Field(fields[2], 1, 31, null, "day of month");
        var months = Field(fields[3], 1, 12, MonthNames, "month");
        var weekdays = Field(fields[4], 0, 7, DayNames, "day of week");
        if ((minutes.Problem ?? hours.Problem ?? days.Problem ?? months.Problem ?? weekdays.Problem) is { } problem)
        {
            return (null, problem);
        }

        var dow = new bool[7];
        for (var i = 0; i <= 7; i++)
        {
            dow[i % 7] |= weekdays.Values![i];
        }

        return (new CronSchedule(minutes.Values!, hours.Values!, days.Values!, months.Values!, dow, Limited(fields[2]), Limited(fields[4])), null);
    }

    private static bool Limited(string field) => !(field.StartsWith('*') || field == "?");

    private static (bool[]? Values, string? Problem) Field(string text, int min, int max, string[]? names, string label)
    {
        // L and W also appear in names (JUL, WED), so they are refused only where no name explains them.
        if (text.Contains('#', StringComparison.Ordinal)
            || (text.IndexOfAny(['L', 'l', 'W', 'w']) >= 0 && (names is null || !names.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase)))))
        {
            return (null, "L, W and # are not supported in a cron expression.");
        }

        var values = new bool[max + 1];
        foreach (var part in text.Split(','))
        {
            if (part.Length == 0)
            {
                return (null, $"The {label} field has an empty list item.");
            }

            var slash = part.IndexOf('/', StringComparison.Ordinal);
            var range = slash < 0 ? part : part[..slash];
            var step = 1;
            if (slash >= 0 && (!int.TryParse(part[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out step) || step < 1 || step > max))
            {
                return (null, $"The {label} field has a step that isn't a positive whole number: '{Short(part)}'.");
            }

            int from, to;
            if (range is "*" or "?")
            {
                (from, to) = (min, max);
            }
            else
            {
                var dash = range.IndexOf('-', StringComparison.Ordinal);
                var first = Value(dash < 0 ? range : range[..dash], min, max, names);
                var last = dash < 0 ? (slash >= 0 ? max : first) : Value(range[(dash + 1)..], min, max, names);
                if (first is null || last is null)
                {
                    return (null, $"The {label} field has a value outside {min}–{max}: '{Short(part)}'.");
                }

                if (first > last)
                {
                    return (null, $"The {label} field has a range that runs backwards: '{Short(part)}'.");
                }

                (from, to) = (first.Value, last.Value);
            }

            for (var v = from; v <= to; v += step)
            {
                values[v] = true;
            }
        }

        return (values, null);
    }

    private static int? Value(string text, int min, int max, string[]? names)
    {
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
        {
            return n >= min && n <= max ? n : null;
        }

        if (names is not null)
        {
            var index = Array.FindIndex(names, s => s.Equals(text, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                return names.Length == 12 ? index + 1 : index; // months are 1-based, days 0-based
            }
        }

        return null;
    }

    private static string Short(string s) => s.Length > 20 ? s[..20] + "…" : s;

    /// <summary>
    /// The first scheduled time strictly after <paramref name="after"/>, evaluated in <paramref name="zone"/>; null when none exists in the next years
    /// (such as 31 February). A local time skipped by a clock change does not fire; a local time that happens twice fires at its first occurrence only.
    /// </summary>
    public DateTimeOffset? Next(DateTimeOffset after, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = TimeZoneInfo.ConvertTime(after, zone).DateTime;
        var start = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0, DateTimeKind.Unspecified).AddMinutes(1);
        for (var day = 0; day < MaxDaysAhead; day++)
        {
            var date = start.Date.AddDays(day);
            if (!_months[date.Month] || !DayMatches(date))
            {
                continue;
            }

            for (var hour = 0; hour < 24; hour++)
            {
                if (!_hours[hour])
                {
                    continue;
                }

                for (var minute = 0; minute < 60; minute++)
                {
                    if (!_minutes[minute])
                    {
                        continue;
                    }

                    var candidate = date.AddHours(hour).AddMinutes(minute);
                    if (candidate < start || zone.IsInvalidTime(candidate))
                    {
                        continue;
                    }

                    var offset = zone.IsAmbiguousTime(candidate) ? zone.GetAmbiguousTimeOffsets(candidate).Max() : zone.GetUtcOffset(candidate);
                    var instant = new DateTimeOffset(candidate, offset);
                    if (instant > after)
                    {
                        return instant.ToUniversalTime();
                    }
                }
            }
        }

        return null;
    }

    private bool DayMatches(DateTime date)
    {
        var dom = _daysOfMonth[date.Day];
        var dow = _daysOfWeek[(int)date.DayOfWeek];
        return (_dayOfMonthLimited, _dayOfWeekLimited) switch
        {
            (true, true) => dom || dow,
            (true, false) => dom,
            (false, true) => dow,
            _ => true,
        };
    }

    /// <summary>The time zone for an id of the step's list (IANA ids, such as Europe/Nicosia), or null when this machine doesn't know it.</summary>
    public static TimeZoneInfo? Zone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        if (id == "UTC")
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windows) && TryFind(windows, out var zone) ? zone : null;
        }
    }

    private static bool TryFind(string id, out TimeZoneInfo? zone)
    {
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(id);
            return true;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            zone = null;
            return false;
        }
    }
}
