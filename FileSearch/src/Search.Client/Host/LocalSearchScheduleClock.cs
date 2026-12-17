using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Search.Client;

public enum LocalScheduleTickState { Disabled, Waiting, Due, Missed, Busy, Exhausted }
public sealed record LocalScheduleTick(LocalScheduleTickState State, DateTimeOffset? OccurrenceUtc,
    DateTimeOffset? NextUtc, string? CommandId);

// Pure clock policy. The application owns the timer and submission lifecycle;
// closing the application leaves no timer, service or system task behind.
public static class LocalSearchScheduleClock
{
    public static readonly TimeSpan MaximumLateness = TimeSpan.FromMinutes(1);

    public static DateTimeOffset? InitialCursor(LocalSearchSchedule value, DateTimeOffset sessionStartedUtc)
    {
        var schedule = LocalSearchScheduleContract.Copy(value);
        return schedule.FirstUtc >= sessionStartedUtc ? schedule.FirstUtc : After(schedule, sessionStartedUtc);
    }

    public static LocalScheduleTick Evaluate(LocalSearchSchedule value, DateTimeOffset? cursorUtc,
        DateTimeOffset nowUtc, DateTimeOffset sessionStartedUtc, bool slotAvailable)
    {
        var schedule = LocalSearchScheduleContract.Copy(value);
        if (nowUtc < sessionStartedUtc) throw new ArgumentException("应用会话时间顺序无效。");
        if (!schedule.Enabled) return new(LocalScheduleTickState.Disabled, null, cursorUtc, null);
        if (cursorUtc is not { } cursor) return new(LocalScheduleTickState.Exhausted, null, null, null);
        if (cursor < schedule.FirstUtc || (cursor - schedule.FirstUtc).Ticks % Period(schedule) != 0 ||
            schedule.EveryDays is null && cursor != schedule.FirstUtc) throw new ArgumentException("计划游标不属于本定义。");
        if (nowUtc < cursor) return new(LocalScheduleTickState.Waiting, null, cursor, null);
        var next = After(schedule, nowUtc);
        if (cursor < sessionStartedUtc || nowUtc - cursor > MaximumLateness)
            return new(LocalScheduleTickState.Missed, cursor, next, null);
        if (!slotAvailable) return new(LocalScheduleTickState.Busy, cursor, next, null);
        var command = "schedule-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            "FileSearch.LocalOccurrence.v1|" + schedule.Id + "|" + cursor.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)))).ToLowerInvariant();
        return new(LocalScheduleTickState.Due, cursor, next, command);
    }

    private static long Period(LocalSearchSchedule schedule) => TimeSpan.TicksPerDay * (schedule.EveryDays ?? 1);
    private static DateTimeOffset? After(LocalSearchSchedule schedule, DateTimeOffset instant)
    {
        if (schedule.FirstUtc > instant) return schedule.FirstUtc;
        if (schedule.EveryDays is null) return null;
        var period = Period(schedule);
        var elapsed = instant.UtcTicks - schedule.FirstUtc.UtcTicks;
        var steps = elapsed / period + 1;
        if (steps > (DateTimeOffset.MaxValue.UtcTicks - schedule.FirstUtc.UtcTicks) / period) return null;
        return new DateTimeOffset(schedule.FirstUtc.UtcTicks + steps * period, TimeSpan.Zero);
    }
}
