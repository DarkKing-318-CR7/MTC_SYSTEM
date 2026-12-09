namespace MTC_System.Common;

internal static class BroadcastTiming
{
    internal readonly record struct Slot(Guid? Id, TimeSpan Start, TimeSpan End);
    internal readonly record struct Window(Guid? SlotId, DateTimeOffset Start, DateTimeOffset End);

    internal static TimeZoneInfo ResolveScheduleTimeZone(string? legacyTimeZoneId)
    {
        if (legacyTimeZoneId is null)
            return TimeZoneInfo.Utc;
        if (!string.IsNullOrWhiteSpace(legacyTimeZoneId) &&
            TimeZoneInfo.TryFindSystemTimeZoneById(legacyTimeZoneId, out var zone))
            return zone;

        return TimeZoneInfo.TryFindSystemTimeZoneById("SE Asia Standard Time", out var defaultZone)
            ? defaultZone
            : TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh");
    }

    internal static IEnumerable<Window> GetWindows(
        DateTimeOffset start, DateTimeOffset end, string? repeatType, string? repeatDays,
        IReadOnlyList<Slot> slots, TimeZoneInfo zone, DateTime fromDay, DateTime throughDay,
        TimeZoneInfo? calendarZone = null)
    {
        start = TimeZoneInfo.ConvertTime(start, zone);
        end = TimeZoneInfo.ConvertTime(end, zone);
        DateTime first = start.Date > fromDay ? start.Date : fromDay;
        DateTime last = end.Date < throughDay ? end.Date : throughDay;

        for (DateTime day = first; day <= last; day = day.AddDays(1))
        {
            if (calendarZone is null && !IsDateMatchingRepeatRule(repeatType, repeatDays, InZone(day, zone)))
                continue;

            if (slots.Count == 0)
            {
                DateTimeOffset windowStart = day == start.Date ? start : InZone(day, zone);
                DateTimeOffset windowEnd = day == end.Date ? end : InZone(day.AddDays(1), zone);
                if (windowStart < windowEnd && MatchesCalendarRule(windowStart, calendarZone, repeatType, repeatDays))
                    yield return new Window(null, windowStart, windowEnd);
                continue;
            }

            foreach (var slot in slots)
            {
                var windowStart = InZone(day.Add(slot.Start), zone);
                var windowEnd = InZone(day.Add(slot.End).AddDays(slot.End < slot.Start ? 1 : 0), zone);
                // Lịch có múi giờ địa phương dùng các mốc chính xác để một khung giờ qua đêm
                // chỉ phát một lần trong phạm vi yêu cầu.
                if (calendarZone is not null && (windowStart < start || windowEnd > end ||
                    !MatchesCalendarRule(windowStart, calendarZone, repeatType, repeatDays)))
                    continue;
                if (windowStart < windowEnd)
                    yield return new Window(slot.Id, windowStart, windowEnd);
            }
        }
    }

    private static bool MatchesCalendarRule(
        DateTimeOffset start, TimeZoneInfo? calendarZone, string? repeatType, string? repeatDays) =>
        calendarZone is null || IsDateMatchingRepeatRule(repeatType, repeatDays, TimeZoneInfo.ConvertTime(start, calendarZone));

    internal static TimeZoneInfo? ResolveCalendarTimeZone(string? timeZoneId) =>
        timeZoneId is null ? null : TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);

    /// <summary>
    /// Kiểm tra 4 kiểu chu kỳ lặp:
    /// 1. "Không lặp": chỉ phát trong khoảng StartDate - EndDate
    /// 2. "Lặp hàng ngày" / "Hàng ngày": lặp tất cả các ngày
    /// 3. "Lặp theo tuần" / "Theo tuần" vào các thứ (2,3,4,5,6,7,CN)
    /// 4. "Lặp theo tháng" / "Theo tháng" vào các ngày cụ thể (1,15,28)
    /// </summary>
    internal static bool IsDateMatchingRepeatRule(string? repeatType, string? repeatDays, DateTimeOffset date)
    {
        var type = repeatType?.Trim() ?? "Không lặp";

        if (type.Equals("Không lặp", StringComparison.OrdinalIgnoreCase))
            return true;

        if (type.Equals("Hàng ngày", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("Lặp hàng ngày", StringComparison.OrdinalIgnoreCase))
            return true;

        if (type.Equals("Theo tuần", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("Lặp theo tuần", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(repeatDays))
                return true;

            var dayOfWeek = date.DayOfWeek;
            var vnDayCode = dayOfWeek switch
            {
                DayOfWeek.Monday => "2",
                DayOfWeek.Tuesday => "3",
                DayOfWeek.Wednesday => "4",
                DayOfWeek.Thursday => "5",
                DayOfWeek.Friday => "6",
                DayOfWeek.Saturday => "7",
                DayOfWeek.Sunday => "CN",
                _ => ""
            };

            var days = repeatDays.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return days.Contains(vnDayCode, StringComparer.OrdinalIgnoreCase) ||
                   days.Contains(dayOfWeek.ToString(), StringComparer.OrdinalIgnoreCase);
        }

        if (type.Equals("Theo tháng", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("Lặp theo tháng", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(repeatDays))
                return true;

            var dayOfMonth = date.Day.ToString();
            var days = repeatDays.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return days.Contains(dayOfMonth);
        }

        return true;
    }

    private static DateTimeOffset InZone(DateTime date, TimeZoneInfo zone) =>
        new(date, zone.GetUtcOffset(date));
}
