using Microsoft.EntityFrameworkCore;
using MTC_System.Data;
using MTC_System.Models;

namespace MTC_System.Realtime;

/// <summary>
/// Keeps the aggregate broadcast status in sync after all targeted devices
/// have reported a terminal playback result.
/// </summary>
public static class BroadcastLifecycleStatusSynchronizer
{
    public static async Task SyncAfterPlaybackResultAsync(
        MyDbContext context,
        Broadcast broadcast,
        CancellationToken cancellationToken = default)
    {
        // A stop/pause or cancellation is an explicit administrator decision.
        if (broadcast.Status is "Tạm ngưng" or "Đã hủy" or "Đã kết thúc")
            return;

        var scheduleIds = await context.BroadcastSchedules
            .AsNoTracking()
            .Where(x => x.BroadcastId == broadcast.Id && !x.IsDeleted)
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);

        var targetDeviceIds = scheduleIds.Count == 0
            ? new List<Guid>()
            : await context.BroadcastDevices
                .AsNoTracking()
                .Where(x => scheduleIds.Contains(x.BroadcastScheduleId) && !x.IsDeleted && !x.IsPreempted)
                .Select(x => x.DeviceId)
                .Distinct()
                .ToListAsync(cancellationToken);

        // For immediate broadcasts (which have no schedule), use devices that
        // actually received a playback session. Falling back to every active
        // device in the facility can leave the aggregate stuck as "Đang phát"
        // because unrelated devices have no history for this broadcast.
        if (targetDeviceIds.Count == 0)
        {
            targetDeviceIds = await context.DevicePlayHistories
                .AsNoTracking()
                .Where(x => x.BroadcastId == broadcast.Id && !x.IsDeleted)
                .Select(x => x.DeviceId)
                .Distinct()
                .ToListAsync(cancellationToken);
        }

        if (targetDeviceIds.Count == 0)
            return;

        var latestHistories = await context.DevicePlayHistories
            .AsNoTracking()
            .Where(x => x.BroadcastId == broadcast.Id && targetDeviceIds.Contains(x.DeviceId) && !x.IsDeleted)
            .OrderByDescending(x => x.StartedAt)
            .Select(x => new { x.DeviceId, x.StartedAt, x.PlayResult })
            .ToListAsync(cancellationToken);

        var latestByDevice = latestHistories
            .GroupBy(x => x.DeviceId)
            .ToDictionary(x => x.Key, x => x.First());

        // Do not close the aggregate while any target is still playing, has
        // not reported, or remains offline awaiting dispatch recovery.
        if (targetDeviceIds.Any(id => !latestByDevice.ContainsKey(id)) ||
            latestByDevice.Values.Any(x => x.PlayResult is "Đang phát" or "Thiết bị offline"))
            return;

        var terminalResults = new[] { "Hoàn thành", "Thất bại", "Bị gián đoạn", "Bị ghi đè" };
        if (latestByDevice.Values.Any(x => !terminalResults.Contains(x.PlayResult, StringComparer.Ordinal)))
            return;

        // The API/UI contract uses "Đã kết thúc" for the aggregate final
        // state. Per-device success/failure remains available in play history.
        broadcast.Status = "Đã kết thúc";
        broadcast.UpdatedAt = DateTimeOffset.UtcNow;
    }
}
