namespace TauSharp.Projects;

/// <summary>Five-field cron: minute, hour, day of month, month, day of week. Times are local.</summary>
public sealed class CronExpression
{
    private readonly bool[] _minutes, _hours, _days, _months, _weekdays;
    private readonly bool _anyDay, _anyWeekday;

    private CronExpression(string[] f)
    {
        _minutes = Field(f[0], 0, 59);
        _hours = Field(f[1], 0, 23);
        _days = Field(f[2], 1, 31);
        _months = Field(f[3], 1, 12);
        _weekdays = Field(f[4], 0, 7);
        _weekdays[0] |= _weekdays[7];
        _anyDay = f[2].StartsWith('*');
        _anyWeekday = f[4].StartsWith('*');
    }

    public static CronExpression Parse(string text)
    {
        var fields = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5) throw new ProjectException("A schedule needs five cron fields, such as \"0 9 * * 1-5\".");
        return new(fields);
    }

    /// <summary>The first matching time after <paramref name="after"/>, or null within four years.</summary>
    public DateTimeOffset? Next(DateTimeOffset after, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(after, zone).DateTime;
        var t = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0).AddMinutes(1);
        var end = t.AddYears(4).AddDays(1);
        while (t < end)
        {
            if (!_months[t.Month]) { t = new DateTime(t.Year, t.Month, 1).AddMonths(1); continue; }
            if (!DayMatches(t)) { t = t.Date.AddDays(1); continue; }
            if (!_hours[t.Hour]) { t = t.Date.AddHours(t.Hour + 1); continue; }
            if (!_minutes[t.Minute]) { t = t.AddMinutes(1); continue; }
            // A time skipped by the change to summer time runs an hour later, so a daily task isn't lost.
            var valid = zone.IsInvalidTime(t) ? t.AddHours(1) : t;
            var result = new DateTimeOffset(valid, zone.GetUtcOffset(valid));
            if (result > after) return result;
            t = t.AddMinutes(1);
        }
        return null;
    }

    // As in cron, when both day fields are restricted either one may match.
    private bool DayMatches(DateTime t)
    {
        bool day = _days[t.Day], weekday = _weekdays[(int)t.DayOfWeek];
        return _anyDay || _anyWeekday ? day && weekday : day || weekday;
    }

    private static bool[] Field(string text, int min, int max)
    {
        var set = new bool[max + 1];
        foreach (var part in text.Split(','))
        {
            var slash = part.Split('/');
            var step = 1;
            if (slash.Length > 2 || (slash.Length == 2 && (!int.TryParse(slash[1], out step) || step < 1))) throw Bad(text);
            int from, to;
            if (slash[0] == "*") (from, to) = (min, max);
            else
            {
                var range = slash[0].Split('-');
                if (range.Length > 2 || !int.TryParse(range[0], out from)) throw Bad(text);
                to = slash.Length == 2 ? max : from;
                if (range.Length == 2 && !int.TryParse(range[1], out to)) throw Bad(text);
            }
            if (from < min || to > max || from > to) throw Bad(text);
            for (var i = from; i <= to; i += step) set[i] = true;
        }
        return set;
    }

    private static ProjectException Bad(string field) => new($"\"{field}\" is not a valid cron field.");
}
