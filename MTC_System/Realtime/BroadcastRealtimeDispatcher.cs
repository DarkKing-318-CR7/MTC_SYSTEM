using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MTC_System.Data;
using MTC_System.Hubs;
using MTC_System.Models;
using MTC_System.Services;

namespace MTC_System.Realtime;

public interface IBroadcastRealtimeDispatcher
{
    Task<int> DispatchBroadcastToDevicesAsync(
        Guid broadcastId,
        Guid? scheduleId,
        Guid? timeSlotId,
        DateTimeOffset occurrenceTime,
        IReadOnlyCollection<Guid> targetDeviceIds,
        CancellationToken cancellationToken = default);

    Task<int> StopInactiveOccurrencesAsync(
        IReadOnlySet<string> selectedKeys,
        IReadOnlySet<string> activeKeys,
        IReadOnlySet<(Guid BroadcastId, Guid DeviceId)> pausedDevices,
        CancellationToken cancellationToken = default);
}

public sealed class BroadcastRealtimeDispatcher : IBroadcastRealtimeDispatcher
{
    private readonly MyDbContext _context;
    private readonly IHubContext<DeviceHub> _hubContext;
    private readonly IDeviceConnectionManager _connectionManager;
    private readonly IDeviceCommandManager _commandManager;
    private readonly IDispatchOccurrenceManager _occurrenceManager;
    private readonly ILogger<BroadcastRealtimeDispatcher> _logger;

    public BroadcastRealtimeDispatcher(
        MyDbContext context,
        IHubContext<DeviceHub> hubContext,
        IDeviceConnectionManager connectionManager,
        IDeviceCommandManager commandManager,
        IDispatchOccurrenceManager occurrenceManager,
        ILogger<BroadcastRealtimeDispatcher> logger)
    {
        _context = context;
        _hubContext = hubContext;
        _connectionManager = connectionManager;
        _commandManager = commandManager;
        _occurrenceManager = occurrenceManager;
        _logger = logger;
    }

    public async Task<int> DispatchBroadcastToDevicesAsync(
        Guid broadcastId,
        Guid? scheduleId,
        Guid? timeSlotId,
        DateTimeOffset occurrenceTime,
        IReadOnlyCollection<Guid> targetDeviceIds,
        CancellationToken cancellationToken = default)
    {
        if (targetDeviceIds.Count == 0)
            return 0;

        var broadcast = await _context.Broadcasts.AsNoTracking().FirstOrDefaultAsync(b => b.Id == broadcastId &&
            !b.IsDeleted && Broadcast.ApprovedStatuses.Contains(b.Status) && b.Status != "Tạm ngưng", cancellationToken);
        if (broadcast is null)
            return 0;

        var now = DateTimeOffset.UtcNow;
        int dispatchedCount = 0;
        var activeScheduleId = scheduleId ?? Guid.Empty;
        var activeTimeSlotId = timeSlotId ?? Guid.Empty;
        // P1 Fix: Trích xuất thông tin nội dung Media / Playlist thật theo DEVICE_REALTIME_CONTRACT.md
        Media? media = null;
        int durationSeconds = 0;
        Playlist? playlist = null;
        List<object>? playlistItemsPayload = null;
        object? templatePayload = null;

        if (broadcast.MediaId.HasValue)
        {
            media = await _context.Media.AsNoTracking().FirstOrDefaultAsync(m => m.Id == broadcast.MediaId.Value && !m.IsDeleted, cancellationToken);
            if (media?.DurationSeconds > 0)
                durationSeconds = media.DurationSeconds;
        }
        else if (broadcast.PlaylistId.HasValue)
        {
            playlist = await _context.Playlists
                .AsNoTracking()
                .Include(p => p.Items)
                .FirstOrDefaultAsync(p => p.Id == broadcast.PlaylistId.Value && !p.IsDeleted, cancellationToken);

            if (playlist != null && playlist.Items.Count > 0)
            {
                var activeItems = playlist.Items.Where(i => !i.IsDeleted).OrderBy(i => i.DisplayOrder).ToList();
                if (activeItems.Count > 0)
                {
                    var mediaIds = activeItems.Select(i => i.MediaId).Distinct().ToList();
                    var mediaDict = await _context.Media
                        .AsNoTracking()
                        .Where(m => mediaIds.Contains(m.Id) && !m.IsDeleted)
                        .ToDictionaryAsync(m => m.Id, cancellationToken);

                    playlistItemsPayload = new List<object>();
                    int calculatedTotalDuration = 0;
                    Media? firstValidMedia = null;

                    foreach (var item in activeItems)
                    {
                        if (!mediaDict.TryGetValue(item.MediaId, out var itemMedia) || itemMedia == null || itemMedia.IsDeleted)
                        {
                            // P1 Fix: Bỏ qua item trỏ đến media đã bị xóa hoặc không tồn tại, tuyệt đối không tạo URL giả 404
                            _logger.LogWarning("PlaylistItem {ItemId} in Playlist {PlaylistId} references deleted or missing media {MediaId}. Skipping item.",
                                item.Id, playlist.Id, item.MediaId);
                            continue;
                        }

                        if (firstValidMedia == null)
                        {
                            firstValidMedia = itemMedia;
                        }

                        var itemUrl = !string.IsNullOrWhiteSpace(itemMedia.Url)
                            ? itemMedia.Url
                            : $"/api/media/{item.MediaId}/stream";

                        var itemDuration = item.DurationSeconds > 0
                            ? item.DurationSeconds
                            : (itemMedia.DurationSeconds > 0 ? itemMedia.DurationSeconds : 30);

                        calculatedTotalDuration += itemDuration;

                        playlistItemsPayload.Add(new
                        {
                            mediaId = item.MediaId,
                            mediaName = itemMedia.MediaName ?? "Media Item",
                            displayOrder = item.DisplayOrder,
                            durationSeconds = itemDuration,
                            mediaUrl = itemUrl,
                            checksum = itemMedia.ChecksumSha256 ?? itemMedia.ChecksumMd5
                        });
                    }

                    if (playlistItemsPayload.Count > 0)
                    {
                        durationSeconds = calculatedTotalDuration;
                        media = firstValidMedia;

                    }
                    else
                    {
                        playlistItemsPayload = null;
                    }
                }
            }
        }

        else if (broadcast.TemplateId is Guid templateId)
        {
            var template = await _context.Templates.AsNoTracking().Include(item => item.Zones.Where(zone => !zone.IsDeleted))
                .FirstOrDefaultAsync(item => item.Id == templateId && !item.IsDeleted && item.IsActive, cancellationToken);
            if (template is not null)
            {
                var mediaIds = template.Zones.Where(zone => zone.MediaId.HasValue).Select(zone => zone.MediaId!.Value).ToArray();
                var mediaById = await _context.Media.AsNoTracking()
                    .Where(source => mediaIds.Contains(source.Id) && !source.IsDeleted && source.ApprovalStatus == "Đã duyệt")
                    .ToDictionaryAsync(source => source.Id, cancellationToken);

                var zones = new List<object>();
                foreach (var zone in template.Zones.OrderBy(zone => zone.ZIndex))
                {
                    if (zone.MediaId is not Guid sourceId || !mediaById.TryGetValue(sourceId, out var source))
                        continue;
                    durationSeconds = Math.Max(durationSeconds, source.DurationSeconds);
                    zones.Add(new
                    {
                        zone.Id, zone.ZoneName, zone.X, zone.Y, zone.WidthPercent, zone.HeightPercent, zone.ZIndex,
                        mediaId = sourceId,
                        mediaType = source.FileType,
                        mediaUrl = !string.IsNullOrWhiteSpace(source.Url) ? source.Url : $"/api/media/{sourceId}/stream"
                    });
                }
                if (zones.Count > 0)
                    templatePayload = new { template.Id, template.Width, template.Height, template.LayoutConfigJson, zones };
            }
        }

        // P1 Fix: Kiểm tra chặt chẽ nội dung phát sóng hợp lệ.
        // Nếu bản tin không có media hợp lệ và không có playlist với ít nhất 1 media còn hoạt động,
        // TUYỆT ĐỐI KHÔNG dispatch, không chiếm khóa occurrence, không gửi lệnh giả tới thiết bị!
        bool hasPlayableContent = media != null || playlistItemsPayload is { Count: > 0 } || templatePayload is not null;
        if (!hasPlayableContent)
        {
            _logger.LogWarning("Broadcast {BroadcastId} has no playable media or valid playlist items. Skipping dispatch.", broadcastId);
            return 0;
        }

        string? mediaUrl = media is null ? null : !string.IsNullOrWhiteSpace(media.Url)
            ? media.Url
            : $"/api/media/{media.Id}/stream";

        if (durationSeconds <= 0)
        {
            durationSeconds = 30;
        }

        foreach (var deviceId in targetDeviceIds)
        {
            // Idempotency Occurrence Key: unique per broadcast, schedule, timeslot, date, and device
            var occurrenceKey = OccurrenceKey(broadcast.Id, scheduleId, timeSlotId, occurrenceTime, deviceId);

            // 1. Kiểm tra CSDL xem occurrence này đã được điều phối thành công ("Đang phát" hoặc "Hoàn thành") hay chưa
            var alreadyDispatchedInDb = await _context.DevicePlayHistories
                .AnyAsync(h => h.BroadcastId == broadcast.Id &&
                               h.DeviceId == deviceId &&
                               (h.PlayResult == "Đang phát" || h.PlayResult == "Hoàn thành" || h.PlayResult == "Thành công") &&
                               h.Notes != null &&
                               h.Notes.StartsWith("OccurrenceKey=" + occurrenceKey + ";"),
                          cancellationToken);

            if (alreadyDispatchedInDb)
            {
                _logger.LogInformation("Occurrence {OccurrenceKey} was already successfully dispatched/completed in database. Skipping duplicate dispatch.", occurrenceKey);
                continue;
            }

            bool isOnline = _connectionManager.TryGetConnectionId(deviceId, out var connectionId) && !string.IsNullOrEmpty(connectionId);

            if (!isOnline)
            {
                // P1 – Thiết bị đang offline:
                // Ghi nhận trạng thái "Thiết bị offline" vào CSDL nếu chưa có để phục vụ audit/báo cáo,
                // TUYỆT ĐỐI KHÔNG khóa vĩnh viễn occurrence để khi thiết bị online lại trong khung giờ, scheduler sẽ khôi phục và phát lại!
                var offlineHistoryExists = await _context.DevicePlayHistories
                    .AnyAsync(h => h.BroadcastId == broadcast.Id &&
                                   h.DeviceId == deviceId &&
                                   h.PlayResult == "Thiết bị offline" &&
                                   h.Notes != null &&
                                   h.Notes.StartsWith("OccurrenceKey=" + occurrenceKey + ";"),
                              cancellationToken);

                if (!offlineHistoryExists)
                {
                    _context.DevicePlayHistories.Add(new DevicePlayHistory
                    {
                        DeviceId = deviceId,
                        BroadcastId = broadcast.Id,
                        BroadcastScheduleId = activeScheduleId != Guid.Empty ? activeScheduleId : null,
                        StartedAt = now.UtcDateTime,
                        PlayResult = "Thiết bị offline",
                        Notes = $"OccurrenceKey={occurrenceKey}; Status=DeviceOffline"
                    });
                }

                _logger.LogInformation("Device {DeviceId} is offline for occurrence {OccurrenceKey}. Saved offline state and retained turn for slot recovery.", deviceId, occurrenceKey);
                continue;
            }

            // Thiết bị đang online: Thực hiện chiếm khóa nguyên tử in-memory
            if (!_occurrenceManager.TryClaim(occurrenceKey))
            {
                _logger.LogInformation("Occurrence {OccurrenceKey} was already claimed in-memory. Skipping duplicate dispatch.", occurrenceKey);
                continue;
            }

            var commandId = Guid.NewGuid();
            _commandManager.RegisterCommand(commandId, deviceId, "StartBroadcast", "Pending");

            var envelope = new DeviceCommandEnvelope
            {
                CommandId = commandId,
                DeviceId = deviceId,
                Type = "StartBroadcast",
                Payload = new
                {
                    broadcastId = broadcast.Id,
                    scheduleId = activeScheduleId,
                    timeSlotId = activeTimeSlotId,
                    facilityId = broadcast.FacilityId,
                    broadcastCode = broadcast.BroadcastCode,
                    broadcastName = broadcast.BroadcastName,
                    mediaUrl = mediaUrl,
                    durationSeconds = durationSeconds,
                    checksum = media?.ChecksumSha256 ?? media?.ChecksumMd5,
                    playlistId = broadcast.PlaylistId,
                    playMode = playlist?.PlayMode ?? "Theo thứ tự",
                    playlistItems = playlistItemsPayload,
                    templateId = broadcast.TemplateId,
                    template = templatePayload,
                    occurrenceKey = occurrenceKey,
                    sentAt = now
                }
            };

            // P1 Fix: Bọc try-catch quanh SendAsync; nếu gửi thất bại thì giải phóng khóa để scheduler có thể thử lại
            try
            {
                await _hubContext.Clients.Client(connectionId!).SendAsync("ReceiveCommand", envelope, cancellationToken);
                _commandManager.MarkSent(commandId);
                dispatchedCount++;

                var device = await _context.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && !d.IsDeleted, cancellationToken);
                if (device is not null)
                {
                    device.PlayStatus = "Đang phát bản tin";
                    device.UpdatedAt = DateTimeOffset.UtcNow;
                }
                if (scheduleId.HasValue)
                {
                    var assignment = await _context.BroadcastDevices.FirstOrDefaultAsync(item =>
                        item.BroadcastScheduleId == scheduleId && item.DeviceId == deviceId && !item.IsDeleted, cancellationToken);
                    if (assignment is not null)
                    {
                        assignment.DeviceStatus = "Đang phát";
                        assignment.UpdatedAt = now;
                    }
                }

                // Nếu trước đó đã ghi nhận "Thiết bị offline" cho occurrence này, nâng cấp bản ghi sang "Đang phát"
                var existingOfflineHistory = await _context.DevicePlayHistories
                    .FirstOrDefaultAsync(h => h.BroadcastId == broadcast.Id &&
                                              h.DeviceId == deviceId &&
                                              h.PlayResult == "Thiết bị offline" &&
                                              h.Notes != null &&
                                              h.Notes.StartsWith("OccurrenceKey=" + occurrenceKey + ";"),
                                         cancellationToken);

                if (existingOfflineHistory != null)
                {
                    existingOfflineHistory.StartedAt = now.UtcDateTime;
                    existingOfflineHistory.PlayResult = "Đang phát";
                    existingOfflineHistory.Notes = $"OccurrenceKey={occurrenceKey}; CommandId={commandId}; Status=SentRealtime(RecoveredOnline)";
                }
                else
                {
                    _context.DevicePlayHistories.Add(new DevicePlayHistory
                    {
                        DeviceId = deviceId,
                        BroadcastId = broadcast.Id,
                        BroadcastScheduleId = activeScheduleId != Guid.Empty ? activeScheduleId : null,
                        StartedAt = now.UtcDateTime,
                        PlayResult = "Đang phát",
                        Notes = $"OccurrenceKey={occurrenceKey}; CommandId={commandId}; Status=SentRealtime"
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to send command to device {DeviceId} via SignalR. Releasing occurrence claim {OccurrenceKey}.", deviceId, occurrenceKey);
                _occurrenceManager.Release(occurrenceKey);
                _commandManager.ProcessAck(commandId, deviceId, "Failed", ex.Message);
            }
        }

        if (dispatchedCount > 0 || _context.ChangeTracker.HasChanges())
        {
            await _context.SaveChangesAsync(cancellationToken);
        }

        _logger.LogInformation("Dispatched broadcast {BroadcastId} to {Count} online device(s) out of {Total} target(s).",
            broadcastId, dispatchedCount, targetDeviceIds.Count);

        return dispatchedCount;
    }

    internal static string OccurrenceKey(Guid broadcastId, Guid? scheduleId, Guid? slotId, DateTimeOffset start, Guid deviceId) =>
        $"OCC:{broadcastId}:{scheduleId ?? Guid.Empty}:{slotId ?? Guid.Empty}:{start:yyyyMMdd}:{deviceId}";

    private static string? ReadOccurrenceKey(string? notes)
    {
        const string prefix = "OccurrenceKey=";
        if (notes is null || !notes.StartsWith(prefix, StringComparison.Ordinal))
            return null;
        var end = notes.IndexOf(';', prefix.Length);
        return end < 0 ? notes[prefix.Length..] : notes[prefix.Length..end];
    }

    public async Task<int> StopInactiveOccurrencesAsync(
        IReadOnlySet<string> selectedKeys,
        IReadOnlySet<string> activeKeys,
        IReadOnlySet<(Guid BroadcastId, Guid DeviceId)> pausedDevices,
        CancellationToken cancellationToken = default)
    {
        var running = await _context.DevicePlayHistories.Where(history =>
            !history.IsDeleted && history.PlayResult == "Đang phát" && history.Notes != null &&
            history.Notes.StartsWith("OccurrenceKey=")).ToListAsync(cancellationToken);
        var ended = running.Select(history => (History: history, Key: ReadOccurrenceKey(history.Notes)!))
            .Where(item => !selectedKeys.Contains(item.Key)).ToList();
        var stillRunning = running.Where(history => selectedKeys.Contains(ReadOccurrenceKey(history.Notes)!))
            .Select(history => history.DeviceId).ToHashSet();
        var now = DateTimeOffset.UtcNow;
        var interruptedKeys = new HashSet<string>();
        foreach (var item in ended)
        {
            var history = item.History;
            bool overwritten = activeKeys.Contains(item.Key);
            bool interrupted = overwritten || pausedDevices.Contains((history.BroadcastId, history.DeviceId));
            if (interrupted)
                interruptedKeys.Add(item.Key);
            history.EndedAt = now;
            history.PlayResult = overwritten ? "Bị ghi đè" : interrupted ? "Bị gián đoạn" : "Hoàn thành";
            history.Notes += $"; StopReason={(interrupted ? "Interrupted" : "ScheduleEnded")}; StoppedAt={now:O}";

            if (history.BroadcastScheduleId.HasValue)
            {
                var assignment = await _context.BroadcastDevices.FirstOrDefaultAsync(device =>
                    device.BroadcastScheduleId == history.BroadcastScheduleId && device.DeviceId == history.DeviceId &&
                    !device.IsDeleted, cancellationToken);
                if (assignment is not null && !assignment.IsPreempted)
                {
                    assignment.DeviceStatus = interrupted ? "Tạm ngưng" : "Đã kết thúc";
                    assignment.UpdatedAt = now;
                }
            }
        }

        int count = 0;
        foreach (var group in ended.GroupBy(item => item.History.DeviceId).Where(group => !stillRunning.Contains(group.Key)))
        {
            var deviceId = group.Key;
            var history = group.OrderByDescending(item => item.History.StartedAt).First().History;
            var device = await _context.Devices.FirstOrDefaultAsync(item => item.Id == deviceId && !item.IsDeleted, cancellationToken);
            if (device is null)
                continue;

            bool sent = false;
            if (_connectionManager.TryGetConnectionId(deviceId, out var connectionId) && !string.IsNullOrEmpty(connectionId))
            {
                var commandId = Guid.NewGuid();
                _commandManager.RegisterCommand(commandId, deviceId, "StopBroadcast", "Pending");
                try
                {
                    await _hubContext.Clients.Client(connectionId).SendAsync("ReceiveCommand", new DeviceCommandEnvelope
                    {
                        CommandId = commandId,
                        DeviceId = deviceId,
                        Type = "StopBroadcast",
                        Payload = new { broadcastId = history.BroadcastId, reason = history.PlayResult, stoppedAt = now }
                    }, cancellationToken);
                    _commandManager.MarkSent(commandId);
                    sent = true;
                }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                {
                    _commandManager.ProcessAck(commandId, deviceId, "Failed", error.Message);
                    _logger.LogWarning(error, "Không thể gửi lệnh dừng phát đến thiết bị {DeviceId}.", deviceId);
                    foreach (var item in group)
                    {
                        interruptedKeys.Remove(item.Key);
                        var entry = _context.Entry(item.History);
                        entry.CurrentValues.SetValues(entry.OriginalValues);
                        entry.State = EntityState.Unchanged;
                    }
                    continue;
                }
            }

            device.PlayStatus = "Dừng phát bản tin";
            device.UpdatedAt = now;
            _context.DeviceActivityLogs.Add(new DeviceActivityLog
            {
                DeviceId = deviceId,
                ActionType = "StopBroadcast",
                Result = sent ? "Đã gửi" : "Thiết bị offline",
                ActionDetail = $"{history.BroadcastId}: {history.PlayResult}"
            });
            count++;
        }

        await _context.SaveChangesAsync(cancellationToken);
        foreach (var key in interruptedKeys)
            _occurrenceManager.Release(key);

        return count;
    }
}
