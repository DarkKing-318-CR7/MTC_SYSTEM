using Microsoft.EntityFrameworkCore;
using MTC_System.Common;
using MTC_System.Data;
using MTC_System.Models;
using MTC_System.Services;

namespace MTC_System.Realtime;

public sealed class BroadcastSchedulerHostedService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<BroadcastSchedulerHostedService> _logger;
    private readonly SemaphoreSlim _checkGate = new(1);

    public BroadcastSchedulerHostedService(IServiceScopeFactory scopeFactory, ILogger<BroadcastSchedulerHostedService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                await CheckAndDispatchActiveBroadcastsAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogError(exception, "Không thể đồng bộ lịch phát bản tin.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task<int> CheckAndDispatchActiveBroadcastsAsync(CancellationToken cancellationToken = default)
    {
        await _checkGate.WaitAsync(cancellationToken);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<MyDbContext>();
            var dispatcher = scope.ServiceProvider.GetRequiredService<IBroadcastRealtimeDispatcher>();
            return await SynchronizeAsync(context, dispatcher, cancellationToken);
        }
        finally
        {
            _checkGate.Release();
        }
    }

    private static async Task<int> SynchronizeAsync(
        MyDbContext context, IBroadcastRealtimeDispatcher dispatcher, CancellationToken cancellationToken)
    {
        var facilities = await context.Facilities.AsNoTracking().Where(facility => !facility.IsDeleted && facility.IsActive)
            .ToDictionaryAsync(facility => facility.Id, cancellationToken);
        var devices = await context.Devices.AsNoTracking()
            .Where(device => !device.IsDeleted && device.ActiveStatus && device.IsActivated)
            .Select(device => new { device.Id, device.FacilityId, device.OrganizationId }).ToListAsync(cancellationToken);
        var devicesById = devices.ToDictionary(device => device.Id);
        var devicesByFacility = devices.ToLookup(device => device.FacilityId);
        var broadcasts = await context.Broadcasts.AsNoTracking()
            .Include(broadcast => broadcast.Schedules.Where(schedule => !schedule.IsDeleted))
                .ThenInclude(schedule => schedule.TimeSlots.Where(slot => !slot.IsDeleted))
            .Include(broadcast => broadcast.Schedules.Where(schedule => !schedule.IsDeleted))
                .ThenInclude(schedule => schedule.BroadcastDevices.Where(device => !device.IsDeleted))
            .Where(broadcast => !broadcast.IsDeleted && Broadcast.ApprovedStatuses.Contains(broadcast.Status))
            .AsSplitQuery().ToListAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow;
        var candidates = new List<DeviceWindow>();
        var pausedKeys = new HashSet<(Guid, Guid)>();
        foreach (var broadcast in broadcasts)
        {
            if (!facilities.TryGetValue(broadcast.FacilityId, out var facility) ||
                facility.OrganizationId != broadcast.OrganizationId ||
                !HasActiveLineage(facility, facilities))
                continue;

            var windows = GetCurrentWindows(broadcast, now).ToArray();
            if (broadcast.Status != "Tạm ngưng" && broadcast.Schedules.Count > 0)
            {
                string next = windows.Length > 0 ? "Đang phát" : GetWaitingStatus(broadcast, now);
                if (next != broadcast.Status)
                {
                    // Preserve a concurrent pause or cancellation.
                    int changed = await context.Broadcasts.Where(item => item.Id == broadcast.Id &&
                            !item.IsDeleted && item.Status == broadcast.Status && item.UpdatedAt == broadcast.UpdatedAt)
                        .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, next)
                            .SetProperty(item => item.UpdatedAt, now), cancellationToken);
                    if (changed == 0)
                        continue;
                }
            }
            else if (broadcast.Status == "Đang phát" && broadcast.Schedules.Count == 0)
            {
                await context.Broadcasts.Where(item => item.Id == broadcast.Id && item.Status == "Đang phát")
                    .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, "Đã kết thúc")
                        .SetProperty(item => item.UpdatedAt, now), cancellationToken);
            }

            foreach (var window in windows)
            {
                var assignments = window.Schedule.BroadcastDevices;
                var deviceIds = assignments is { Count: > 0 }
                    ? assignments.Select(device => device.DeviceId)
                    : devicesByFacility[broadcast.FacilityId].Select(device => device.Id);
                foreach (var deviceId in deviceIds.Distinct())
                {
                    if (!devicesById.TryGetValue(deviceId, out var device) ||
                        device.OrganizationId != broadcast.OrganizationId ||
                        !IsWithinFacility(device.FacilityId, broadcast.FacilityId, facilities))
                        continue;
                    if (broadcast.Status == "Tạm ngưng")
                        pausedKeys.Add((broadcast.Id, deviceId));
                    else
                        candidates.Add(new DeviceWindow(window, deviceId));
                }
            }
        }

        var selected = new List<DeviceWindow>();
        var preemptions = new Dictionary<(Guid ScheduleId, Guid DeviceId), DeviceWindow>();
        var notifications = new HashSet<(Guid LosingId, Guid WinnerId)>();
        foreach (var group in candidates.GroupBy(candidate => candidate.DeviceId))
        {
            var ordered = group.OrderBy(item => item.Window.Broadcast.ApprovedAt ?? item.Window.Broadcast.CreatedAt)
                .ThenBy(item => item.Window.Window.Start).ThenBy(item => item.Window.Broadcast.Id).ToArray();
            var winner = ordered[0];
            foreach (var candidate in ordered.Skip(1))
                if (CanOverride(candidate, winner, facilities))
                    winner = candidate;
            selected.Add(winner);
            foreach (var lost in ordered.Where(item => CanOverride(winner, item, facilities)))
            {
                if (lost.Window.Schedule.Id != winner.Window.Schedule.Id)
                    preemptions[(lost.Window.Schedule.Id, lost.DeviceId)] = winner;
            }
        }

        var knownPreemptions = await ReadPreemptionsAsync(context, preemptions.Keys, cancellationToken);
        var broadcastById = broadcasts.ToDictionary(broadcast => broadcast.Id);
        foreach (var assignment in knownPreemptions)
        {
            var key = (assignment.BroadcastScheduleId, assignment.DeviceId);
            if (preemptions.TryGetValue(key, out var winner))
            {
                if (assignment.IsPreempted && assignment.PreemptedByBroadcastId == winner.Window.Broadcast.Id)
                    continue;

                var losingBroadcast = candidates.First(item => item.Window.Schedule.Id == key.BroadcastScheduleId).Window.Broadcast;
                notifications.Add((losingBroadcast.Id, winner.Window.Broadcast.Id));
                assignment.IsPreempted = true;
                assignment.PreemptedByBroadcastId = winner.Window.Broadcast.Id;
                assignment.DeviceStatus = "Tạm ngưng";
            }
            else
            {
                assignment.IsPreempted = false;
                assignment.PreemptedByBroadcastId = null;
                assignment.DeviceStatus = "Chờ phát";
            }
            assignment.UpdatedAt = now;
        }

        foreach (var (losingId, winningId) in notifications)
        {
            var loser = broadcastById[losingId];
            var winner = broadcastById[winningId];
            if (loser.CreatedBy is Guid recipient)
                BroadcastNotifications.Add(context, loser, recipient, "NTF-09", "Bản tin bị ghi đè phát sóng",
                    $"Bản tin {loser.BroadcastName} bị ghi đè bởi bản tin {winner.BroadcastName} của cơ sở {facilities[winner.FacilityId].FacilityName}.");
        }

        if (context.ChangeTracker.HasChanges())
            await context.SaveChangesAsync(cancellationToken);

        var selectedKeys = selected.Select(item => item.Key).ToHashSet();
        var plannedKeys = candidates.Select(item => item.Key).ToHashSet();
        await dispatcher.StopInactiveOccurrencesAsync(selectedKeys, plannedKeys, pausedKeys, cancellationToken);

        int sent = 0;
        foreach (var group in selected.GroupBy(item => item.Window))
        {
            var window = group.Key;
            sent += await dispatcher.DispatchBroadcastToDevicesAsync(window.Broadcast.Id, window.Schedule.Id,
                window.Window.SlotId, window.Window.Start, group.Select(item => item.DeviceId).ToArray(), cancellationToken);
        }

        return sent;
    }

    private static async Task<List<BroadcastDevice>> ReadPreemptionsAsync(MyDbContext context,
        IEnumerable<(Guid ScheduleId, Guid DeviceId)> current, CancellationToken cancellationToken)
    {
        var scheduleIds = current.Select(key => key.ScheduleId).Distinct().ToArray();
        var candidates = await context.BroadcastDevices.Where(assignment =>
            !assignment.IsDeleted && (assignment.IsPreempted || scheduleIds.Contains(assignment.BroadcastScheduleId)))
            .ToListAsync(cancellationToken);
        var pairs = current.ToHashSet();
        return candidates.Where(assignment => assignment.IsPreempted ||
            pairs.Contains((assignment.BroadcastScheduleId, assignment.DeviceId))).ToList();
    }

    private static bool CanOverride(DeviceWindow other, DeviceWindow candidate, IReadOnlyDictionary<Guid, Facility> facilities)
    {
        var next = other.Window.Broadcast;
        var current = candidate.Window.Broadcast;
        if (next.Id == current.Id)
            return false;
        if ((next.ApprovedAt ?? next.CreatedAt) <= (current.ApprovedAt ?? current.CreatedAt))
            return false;

        // Áp dụng cùng giới hạn với lúc duyệt, kể cả khi cả hai lịch đã được duyệt.
        if (next.FacilityId != current.FacilityId &&
            IsWithinFacility(next.FacilityId, current.FacilityId, facilities))
            return false;

        return BroadcastService.IsPriority(next) ||
            (next.AllowScheduleOverwrite && next.FacilityId != current.FacilityId &&
             IsWithinFacility(current.FacilityId, next.FacilityId, facilities));
    }

    private static bool HasActiveLineage(Facility facility, IReadOnlyDictionary<Guid, Facility> facilities) =>
        IsWithinFacility(facility.Id, null, facilities);

    private static bool IsWithinFacility(Guid facilityId, Guid? ancestorId, IReadOnlyDictionary<Guid, Facility> facilities)
    {
        var visited = new HashSet<Guid>();
        for (Guid? id = facilityId; id.HasValue;)
        {
            if (!visited.Add(id.Value) || !facilities.TryGetValue(id.Value, out var branch))
                return false;
            if (id == ancestorId)
                return true;
            id = branch.ParentId;
        }
        return !ancestorId.HasValue;
    }

    private static BroadcastTiming.Slot[] Slots(BroadcastSchedule schedule) =>
        schedule.TimeSlots.Select(slot => new BroadcastTiming.Slot(slot.Id, slot.StartTime, slot.EndTime)).ToArray();

    private static IEnumerable<BroadcastTiming.Window> GetWindows(
        BroadcastSchedule schedule, TimeZoneInfo zone, DateTime fromDay, DateTime throughDay) =>
        BroadcastTiming.GetWindows(schedule.StartDate, schedule.EndDate, schedule.RepeatType, schedule.RepeatDays,
            Slots(schedule), zone, fromDay, throughDay, BroadcastTiming.ResolveCalendarTimeZone(schedule.TimeZoneId));

    private static IEnumerable<ScheduledWindow> GetCurrentWindows(Broadcast broadcast, DateTimeOffset now)
    {
        foreach (var schedule in broadcast.Schedules)
        {
            // Giữ ngày địa phương của lịch cũ trong khóa lượt phát đã lưu.
            var zone = BroadcastTiming.ResolveScheduleTimeZone(schedule.LegacyTimeZoneId);
            var day = TimeZoneInfo.ConvertTime(now, zone).Date;
            foreach (var window in GetWindows(schedule, zone, day.AddDays(-1), day))
            {
                if (window.Start <= now && now < window.End)
                    yield return new ScheduledWindow(broadcast, schedule, window);
            }
        }
    }

    private static string GetWaitingStatus(Broadcast broadcast, DateTimeOffset now)
    {
        DateTimeOffset? next = null;
        bool hadPastWindow = broadcast.Status is "Đang phát" or "Chờ phát";
        foreach (var schedule in broadcast.Schedules)
        {
            var zone = BroadcastTiming.ResolveScheduleTimeZone(schedule.LegacyTimeZoneId);
            var localDate = TimeZoneInfo.ConvertTime(now, zone).Date;
            var firstDay = TimeZoneInfo.ConvertTime(schedule.StartDate, zone).Date;
            var lastDay = TimeZoneInfo.ConvertTime(schedule.EndDate, zone).Date;
            var day = firstDay > localDate ? firstDay : localDate;
            // All supported repeat patterns repeat within a month.
            var searchEnd = day.AddDays(62);
            foreach (var window in GetWindows(schedule, zone, day, searchEnd < lastDay ? searchEnd : lastDay))
            {
                if (window.Start > now && (!next.HasValue || window.Start < next.Value))
                    next = window.Start;
            }

            if (!hadPastWindow && firstDay <= localDate)
            {
                var back = localDate.AddDays(-62);
                hadPastWindow = GetWindows(schedule, zone, firstDay > back ? firstDay : back, localDate)
                    .Any(window => window.End <= now);
            }
        }

        if (!next.HasValue)
            return "Đã kết thúc";
        if (next.Value - now <= TimeSpan.FromMinutes(15))
            return "Sắp tới lịch";
        return hadPastWindow ? "Chờ phát" : "Chưa phát";
    }

    private sealed record ScheduledWindow(Broadcast Broadcast, BroadcastSchedule Schedule, BroadcastTiming.Window Window);
    private sealed record DeviceWindow(ScheduledWindow Window, Guid DeviceId)
    {
        public string Key => BroadcastRealtimeDispatcher.OccurrenceKey(Window.Broadcast.Id, Window.Schedule.Id,
            Window.Window.SlotId, Window.Window.Start, DeviceId);
    }
}
