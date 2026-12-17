namespace Search.Contracts;

public enum CalendarDatePeriod { Today, ThisWeek, ThisMonth, ThisYear }
public enum FileDateAnchor { Today, WeekStart, WeekEnd, MonthStart, MonthEnd, YearStart, YearEnd }
public enum FileTimeAnchor { DayStart, DayEnd, Now, HourStart, HourEnd, MinuteStart, MinuteEnd }
public enum FileDateOffsetUnit { Days, Weeks, Months, Years }
public enum FileTimeOffsetUnit { Seconds, Minutes, Hours }

public sealed record RelativeFileDatePoint(
    FileDateAnchor Date, int DateOffset, FileDateOffsetUnit DateUnit,
    FileTimeAnchor Time, int TimeOffset, FileTimeOffsetUnit TimeUnit);

public sealed record FileDatePoint(DateTimeOffset? Fixed = null, RelativeFileDatePoint? Relative = null);

public sealed record CustomFileDateRange(FileDatePoint? From, FileDatePoint? Through)
{
    public bool IsValid() => (From is not null || Through is not null) && Valid(From) && Valid(Through);

    private static bool Valid(FileDatePoint? point)
    {
        if (point is null) return true;
        if (point.Relative is not { } relative) return point.Fixed.HasValue;
        return point.Fixed is null && Enum.IsDefined(relative.Date) && Enum.IsDefined(relative.Time) &&
            Enum.IsDefined(relative.DateUnit) && Enum.IsDefined(relative.TimeUnit);
    }
}

public static class FileDateRange
{
    public static bool IsValid(ScanRequest request)
    {
        if (!Enum.IsDefined(request.DateKind)) return false;
        var modified = request.DateKind == FileDateKind.Modified;
        if (modified ? request.DateAfter is not null || request.DateBefore is not null
            : request.ModifiedAfter is not null || request.ModifiedBefore is not null) return false;
        var start = modified ? request.ModifiedAfter : request.DateAfter;
        var end = modified ? request.ModifiedBefore : request.DateBefore;
        if (start > end) return false;
        if (request.CustomDateRange is { } custom)
            return request.RecentDays is null && request.DatePeriod is null && custom.IsValid() &&
                Matches(custom.From, start) && Matches(custom.Through, end);
        if (request.RecentDays is { } days)
            return request.DatePeriod is null && days is >= 1 and <= 36500 && start is { } first && end is { } last &&
                (last.Date - first.Date).Days + 1 == days;
        if (request.DatePeriod is not { } period) return true;
        if (!Enum.IsDefined(period) || start is null || end is null) return false;
        var dates = CalendarDays(period, start.Value.Date);
        return start.Value.Date == dates.Start && end.Value.Date == dates.End;
    }

    private static bool Matches(FileDatePoint? point, DateTimeOffset? frozen) => point is null
        ? frozen is null : frozen.HasValue && (point.Fixed is null || point.Fixed == frozen);

    public static (DateTime Start, DateTime End) CalendarDays(CalendarDatePeriod period, DateTime date)
    {
        date = date.Date;
        return period switch
        {
            CalendarDatePeriod.Today => (date, date),
            CalendarDatePeriod.ThisWeek => Week(date),
            CalendarDatePeriod.ThisMonth => (new(date.Year, date.Month, 1), new(date.Year, date.Month, DateTime.DaysInMonth(date.Year, date.Month))),
            CalendarDatePeriod.ThisYear => (new(date.Year, 1, 1), new(date.Year, 12, 31)),
            _ => throw new ArgumentOutOfRangeException(nameof(period))
        };
    }

    private static (DateTime Start, DateTime End) Week(DateTime date)
    {
        var start = date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
        return (start, start.AddDays(Math.Min(6, (DateTime.MaxValue.Date - start).Days)));
    }
}
