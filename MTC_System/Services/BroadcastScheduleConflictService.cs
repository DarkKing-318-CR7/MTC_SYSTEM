using Microsoft.EntityFrameworkCore;
using MTC_System.Common;
using MTC_System.Data;
using MTC_System.DTOs;
using MTC_System.Models;

namespace MTC_System.Services;

public sealed class BroadcastScheduleConflictService(MyDbContext context)
{
    public async Task<ConflictCheckResultDto> CheckAsync(
        Guid organizationId,
        Guid facilityId,
        List<Guid> targetDeviceIds,
        DateTimeOffset startDate,
        DateTimeOffset endDate,
        string? repeatType,
        string? repeatDays,
        List<CreateBroadcastTimeSlotDto> newTimeSlots,
        Guid? excludeBroadcastId,
        Guid? excludeScheduleId,
        string? legacyTimeZoneId = null,
        TimeZoneInfo? calendarZone = null)
    {
        var result = new ConflictCheckResultDto();
        var broadcastMode = await GetBroadcastModeAsync(organizationId);
        result.BroadcastMode = broadcastMode;

        var facility = await context.Facilities.AsNoTracking().FirstOrDefaultAsync(f => f.Id == facilityId);
        result.FacilityName = facility?.FacilityName;

        if (targetDeviceIds.Count == 0)
            return result;

        newTimeSlots ??= [];

        var zone = BroadcastTiming.ResolveScheduleTimeZone(legacyTimeZoneId);
        var localStart = TimeZoneInfo.ConvertTime(startDate, zone).Date;
        var localEnd = TimeZoneInfo.ConvertTime(endDate, zone).Date;
        var newSlots = newTimeSlots.Select(slot => new BroadcastTiming.Slot(null, slot.StartTime, slot.EndTime)).ToArray();
        var newWindows = BroadcastTiming.GetWindows(startDate, endDate, repeatType, repeatDays,
            newSlots, zone, localStart, localEnd, calendarZone).OrderBy(window => window.Start).ToArray();
        if (newWindows.Length == 0)
            return result;

        var windowStart = newWindows[0].Start.ToUniversalTime();
        var windowEnd = newWindows.Max(window => window.End).ToUniversalTime();
        // Khoảng truy vấn đủ rộng để tìm cả lịch cũ khác múi giờ và khung phát qua đêm.
        var from = windowStart.AddDays(-2);
        var through = windowEnd.AddDays(2);

        var existingSchedulesQuery = context.BroadcastSchedules
            .AsNoTracking()
            .Where(s => !s.IsDeleted &&
                        s.BroadcastId != (excludeBroadcastId ?? Guid.Empty) &&
                        (!excludeScheduleId.HasValue || s.Id != excludeScheduleId.Value) &&
                        s.StartDate < through && s.EndDate >= from)
            .Join(context.Broadcasts.Where(b => !b.IsDeleted &&
                                                 b.OrganizationId == organizationId &&
                                                 Broadcast.ApprovedStatuses.Contains(b.Status)),
                  s => s.BroadcastId,
                  b => b.Id,
                  (s, b) => new { Schedule = s, Broadcast = b });

        var existingSchedules = await existingSchedulesQuery
            .Select(x => new
            {
                x.Schedule.Id,
                x.Schedule.BroadcastId,
                x.Broadcast.BroadcastCode,
                x.Broadcast.BroadcastName,
                x.Broadcast.BroadcastType,
                x.Broadcast.Priority,
                x.Broadcast.FacilityId,
                x.Schedule.StartDate,
                x.Schedule.EndDate,
                x.Schedule.LegacyTimeZoneId,
                x.Schedule.TimeZoneId,
                x.Schedule.RepeatType,
                x.Schedule.RepeatDays,
                TimeSlots = x.Schedule.TimeSlots.Where(t => !t.IsDeleted).Select(t => new { t.StartTime, t.EndTime }).ToList(),
                DeviceIds = x.Schedule.BroadcastDevices.Where(d => !d.IsDeleted).Select(d => d.DeviceId).ToList()
            })
            .ToListAsync();

        if (!existingSchedules.Any())
        {
            result.HasConflict = false;
            result.SummaryMessage = "Không phát hiện xung đột lịch phát nào. Lịch phát sóng sẵn sàng!";
            return result;
        }

        var devicesMap = await (
            from device in context.Devices.AsNoTracking()
            join deviceFacility in context.Facilities.AsNoTracking() on device.FacilityId equals deviceFacility.Id
            where targetDeviceIds.Contains(device.Id) && device.OrganizationId == organizationId && !device.IsDeleted
            select new { device.Id, device.DeviceName, device.DeviceCode, device.FacilityId, deviceFacility.FacilityName })
            .ToDictionaryAsync(device => device.Id);

        var conflictingItems = new List<ConflictingBroadcastItemDto>();

        foreach (var sch in existingSchedules)
        {
            // Lịch cũ chưa gắn thiết bị cụ thể: coi như phát trên toàn bộ thiết bị của cơ sở chứa bản tin.
            var overlappingDevices = sch.DeviceIds.Count > 0
                ? targetDeviceIds.Intersect(sch.DeviceIds).ToList()
                : targetDeviceIds.Where(id => devicesMap.TryGetValue(id, out var device) && device.FacilityId == sch.FacilityId).ToList();
            if (overlappingDevices.Count == 0)
                continue;

            var existingSlots = sch.TimeSlots.Select(slot => new BroadcastTiming.Slot(null, slot.StartTime, slot.EndTime)).ToArray();
            var existingZone = BroadcastTiming.ResolveScheduleTimeZone(sch.LegacyTimeZoneId);
            var firstDay = TimeZoneInfo.ConvertTime(windowStart, existingZone).Date.AddDays(-1);
            var lastDay = TimeZoneInfo.ConvertTime(windowEnd, existingZone).Date;
            var existingWindows = BroadcastTiming.GetWindows(sch.StartDate, sch.EndDate, sch.RepeatType, sch.RepeatDays,
                existingSlots, existingZone, firstDay, lastDay, BroadcastTiming.ResolveCalendarTimeZone(sch.TimeZoneId))
                .OrderBy(window => window.Start).ToArray();
            DateTimeOffset? nearestConflictTime = null;
            int nearestConflictDurationMinutes = 0;
            BroadcastTiming.Window matchedWindow = default;

            // Hai con trỏ trên hai danh sách cửa sổ đã sắp xếp: luôn tiến con trỏ có End nhỏ hơn nên không bỏ sót giao nhau.
            int left = 0;
            int right = 0;
            while (left < newWindows.Length && right < existingWindows.Length)
            {
                var proposed = newWindows[left];
                var existing = existingWindows[right];
                var overlapStart = proposed.Start > existing.Start ? proposed.Start : existing.Start;
                var overlapEnd = proposed.End < existing.End ? proposed.End : existing.End;
                if (overlapStart < overlapEnd)
                {
                    nearestConflictTime = overlapStart.ToUniversalTime();
                    nearestConflictDurationMinutes = Math.Max(1, (int)(overlapEnd - overlapStart).TotalMinutes);
                    matchedWindow = existing;
                    break;
                }

                if (proposed.End <= existing.End)
                    left++;
                else
                    right++;
            }

            if (nearestConflictTime.HasValue)
            {
                foreach (var devId in overlappingDevices)
                {
                    if (!devicesMap.TryGetValue(devId, out var devInfo))
                        continue;

                    conflictingItems.Add(new ConflictingBroadcastItemDto
                    {
                        BroadcastId = sch.BroadcastId,
                        BroadcastCode = sch.BroadcastCode,
                        BroadcastName = sch.BroadcastName,
                        BroadcastType = sch.BroadcastType,
                        Priority = sch.Priority,
                        DeviceId = devId,
                        DeviceName = devInfo.DeviceName,
                        DeviceCode = devInfo.DeviceCode,
                        FacilityName = devInfo.FacilityName,
                        StartTime = matchedWindow.Start.UtcDateTime.TimeOfDay,
                        EndTime = matchedWindow.End.UtcDateTime.TimeOfDay,
                        ConflictStartDate = nearestConflictTime.Value,
                        ConflictEndDate = nearestConflictTime.Value.AddMinutes(nearestConflictDurationMinutes),
                        ConflictDurationMinutes = nearestConflictDurationMinutes,
                        NearestConflictTime = nearestConflictTime,
                        NearestConflictDurationMinutes = nearestConflictDurationMinutes
                    });
                }
            }
        }

        if (!conflictingItems.Any())
        {
            result.HasConflict = false;
            result.SummaryMessage = "Không phát hiện xung đột lịch phát nào. Lịch phát sóng sẵn sàng!";
            return result;
        }

        result.HasConflict = true;
        result.ConflictingBroadcasts = conflictingItems;

        var distinctBroadcastNames = conflictingItems.DistinctBy(c => c.BroadcastId)
            .Select(c => c.BroadcastName).ToList();
        result.TotalConflictingBroadcasts = distinctBroadcastNames.Count;

        // 1. Chế độ Theo cơ sở: báo số thiết bị của cơ sở trùng lịch và các bản tin liên quan.
        if (broadcastMode == SystemSettingKeys.DefaultBroadcastMode)
        {
            var distinctDeviceCount = conflictingItems.Select(c => c.DeviceId).Distinct().Count();
            result.SummaryMessage = $"Cơ sở '{facility?.FacilityName ?? "Chỉ định"}' có {distinctDeviceCount} thiết bị trùng lịch phát với {distinctBroadcastNames.Count} bản tin: " +
                                    $"{string.Join(", ", distinctBroadcastNames.Select(n => $"'{n}'"))}. " +
                                    $"Vui lòng kiểm tra lại khung giờ hoặc sử dụng nút [Ghi đè]!";
        }
        // 2. Chế độ Theo thiết bị: báo tên thiết bị trùng, kèm thời điểm và thời lượng trùng gần nhất (theo giờ của tổ chức).
        else
        {
            var groupedByDevice = conflictingItems
                .GroupBy(c => new { c.DeviceId, c.DeviceName, c.DeviceCode })
                .Select(g =>
                {
                    var earliest = g.OrderBy(x => x.NearestConflictTime).First();
                    var bNames = string.Join(", ", g.DistinctBy(x => x.BroadcastId).Select(x => $"'{x.BroadcastName}'"));
                    return $"Thiết bị '{g.Key.DeviceName ?? g.Key.DeviceCode}' trùng với {g.Select(x => x.BroadcastId).Distinct().Count()} bản tin ({bNames}) lúc {earliest.NearestConflictTime:dd/MM/yyyy HH:mm} UTC (thời lượng trùng: {earliest.NearestConflictDurationMinutes} phút)";
                })
                .ToList();

            result.SummaryMessage = $"Phát hiện trùng lịch trên các thiết bị: {string.Join("; ", groupedByDevice)}. " +
                                    $"Vui lòng kiểm tra lại khung giờ hoặc sử dụng nút [Ghi đè]!";
        }

        return result;
    }

    internal async Task<string> GetBroadcastModeAsync(Guid organizationId)
    {
        var value = await context.SystemSettings
            .AsNoTracking()
            .Where(s => s.OrganizationId == organizationId && s.SettingKey == SystemSettingKeys.BroadcastMode && !s.IsDeleted)
            .Select(s => s.SettingValue)
            .FirstOrDefaultAsync();

        // Giá trị lạ hoặc rỗng không được làm hỏng logic phía sau: dùng mặc định.
        return value == SystemSettingKeys.DeviceBroadcastMode
            ? SystemSettingKeys.DeviceBroadcastMode
            : SystemSettingKeys.DefaultBroadcastMode;
    }
}
