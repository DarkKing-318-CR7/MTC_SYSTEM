using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MTC_System.Data;
using MTC_System.Hubs;
using MTC_System.Models;

namespace MTC_System.Realtime;

public interface IBroadcastRealtimeDispatcher
{
    Task<int> DispatchBroadcastToDevicesAsync(
        Guid broadcastId,
        Guid? scheduleId = null,
        Guid? timeSlotId = null,
        DateTimeOffset? occurrenceTime = null,
        CancellationToken cancellationToken = default);

    Task<int> StopBroadcastsOutsideActiveSchedulesAsync(
        IReadOnlySet<Guid> activeScheduleIds,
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
        Guid? scheduleId = null,
        Guid? timeSlotId = null,
        DateTimeOffset? occurrenceTime = null,
        CancellationToken cancellationToken = default)
    {
        var broadcast = await _context.Broadcasts
            .Include(b => b.Schedules)
                .ThenInclude(s => s.BroadcastDevices)
            .Include(b => b.Schedules)
                .ThenInclude(s => s.TimeSlots)
            .FirstOrDefaultAsync(b => b.Id == broadcastId && !b.IsDeleted, cancellationToken);

        if (broadcast is null)
        {
            _logger.LogWarning("Broadcast {BroadcastId} not found.", broadcastId);
            return 0;
        }

        DateTimeOffset now;
        if (occurrenceTime.HasValue)
        {
            now = occurrenceTime.Value;
        }
        else
        {
            var tzSetting = await _context.SystemSettings
                .AsNoTracking()
                .Where(s => s.OrganizationId == broadcast.OrganizationId && !s.IsDeleted && s.SettingKey == "TIMEZONE")
                .Select(s => s.SettingValue)
                .FirstOrDefaultAsync(cancellationToken);
            var orgTz = ResolveTimeZone(tzSetting);
            now = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, orgTz);
        }

        // Target devices: explicit devices in schedules, or all active devices in the broadcast facility
        var targetDeviceIds = broadcast.Schedules
            .Where(s => !scheduleId.HasValue || s.Id == scheduleId.Value)
            .SelectMany(s => s.BroadcastDevices)
            .Where(bd => !bd.IsDeleted)
            .Select(bd => bd.DeviceId)
            .Distinct()
            .ToList();

        if (targetDeviceIds.Count == 0)
        {
            targetDeviceIds = await _context.Devices
                .Where(d => d.FacilityId == broadcast.FacilityId && d.ActiveStatus && !d.IsDeleted)
                .Select(d => d.Id)
                .ToListAsync(cancellationToken);
        }

        if (targetDeviceIds.Count == 0)
        {
            _logger.LogInformation("Broadcast {BroadcastId} has no eligible devices in facility {FacilityId}.", broadcastId, broadcast.FacilityId);
            return 0;
        }

        int dispatchedCount = 0;
        // P1 Fix: Định dạng dateKey theo giờ địa phương (local offset) của occurrence, tuyệt đối không gọi UtcDateTime
        var dateKey = now.ToString("yyyyMMdd");
        var activeScheduleId = scheduleId ?? broadcast.Schedules.FirstOrDefault()?.Id ?? Guid.Empty;
        var activeTimeSlotId = timeSlotId ?? broadcast.Schedules.SelectMany(s => s.TimeSlots).FirstOrDefault()?.Id ?? Guid.Empty;

        // P1 Fix: Trích xuất thông tin nội dung Media / Playlist thật theo DEVICE_REALTIME_CONTRACT.md
        Media? media = null;
        string? mediaType = null;
        string? streamType = null;
        string? mediaUrl = null;
        int durationSeconds = 0;
        Playlist? playlist = null;
        List<PlaylistItemPayload>? playlistItemsPayload = null;

        if (broadcast.MediaId.HasValue)
        {
            var candidateMedia = await _context.Media
                .AsNoTracking()
                .FirstOrDefaultAsync(m => m.Id == broadcast.MediaId.Value && !m.IsDeleted, cancellationToken);

            if (candidateMedia == null)
            {
                _logger.LogWarning("Broadcast {BroadcastId} references missing or deleted media {MediaId}. Skipping dispatch.",
                    broadcast.Id, broadcast.MediaId.Value);
            }
            else if (candidateMedia.OrganizationId != broadcast.OrganizationId)
            {
                _logger.LogWarning("Broadcast {BroadcastId} (Org {BrdOrg}) references media {MediaId} from different org {MediaOrg}. Skipping dispatch.",
                    broadcast.Id, broadcast.OrganizationId, candidateMedia.Id, candidateMedia.OrganizationId);
            }
            else if (candidateMedia.ApprovalStatus != "\u0110\u00e3 duy\u1ec7t")
            {
                _logger.LogWarning("Broadcast {BroadcastId} references media {MediaId} with unapproved status '{Status}'. Skipping dispatch.",
                    broadcast.Id, candidateMedia.Id, candidateMedia.ApprovalStatus);
            }
            else
            {
                bool isVideoOrHls = candidateMedia.FileType.Equals("Video", StringComparison.OrdinalIgnoreCase) || candidateMedia.HlsStatus != "NotRequired";
                if (isVideoOrHls)
                {
                    if (candidateMedia.HlsStatus == "Ready")
                    {
                        media = candidateMedia;
                        mediaType = candidateMedia.FileType;
                        streamType = "HLS";
                        mediaUrl = $"/api/media/{candidateMedia.Id}/hls/index.m3u8";
                        durationSeconds = candidateMedia.DurationSeconds > 0 ? candidateMedia.DurationSeconds : 30;
                    }
                    else
                    {
                        _logger.LogWarning("Broadcast {BroadcastId} references video media {MediaId} with HlsStatus '{HlsStatus}' (not Ready). Skipping dispatch.",
                            broadcast.Id, candidateMedia.Id, candidateMedia.HlsStatus);
                    }
                }
                else
                {
                    media = candidateMedia;
                    mediaType = candidateMedia.FileType;
                    if (!string.IsNullOrWhiteSpace(candidateMedia.Url))
                    {
                        streamType = "External";
                        mediaUrl = candidateMedia.Url;
                    }
                    else
                    {
                        streamType = "Stream";
                        mediaUrl = $"/api/media/{candidateMedia.Id}/stream";
                    }
                    durationSeconds = candidateMedia.DurationSeconds > 0 ? candidateMedia.DurationSeconds : 30;
                }
            }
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

                    playlistItemsPayload = new List<PlaylistItemPayload>();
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

                        if (itemMedia.OrganizationId != broadcast.OrganizationId)
                        {
                            _logger.LogWarning("PlaylistItem {ItemId} in Playlist {PlaylistId} media {MediaId} belongs to another organization. Skipping item.",
                                item.Id, playlist.Id, itemMedia.Id);
                            continue;
                        }

                        if (itemMedia.ApprovalStatus != "\u0110\u00e3 duy\u1ec7t")
                        {
                            _logger.LogWarning("PlaylistItem {ItemId} in Playlist {PlaylistId} media {MediaId} is '{Status}' (not 'Đã duyệt'). Skipping item.",
                                item.Id, playlist.Id, itemMedia.Id, itemMedia.ApprovalStatus);
                            continue;
                        }

                        string itemStreamType;
                        string itemUrl;
                        bool isVideoOrHls = itemMedia.FileType.Equals("Video", StringComparison.OrdinalIgnoreCase) || itemMedia.HlsStatus != "NotRequired";
                        if (isVideoOrHls)
                        {
                            if (itemMedia.HlsStatus != "Ready")
                            {
                                _logger.LogWarning("PlaylistItem {ItemId} in Playlist {PlaylistId} video media {MediaId} has HlsStatus '{HlsStatus}'. Skipping item.",
                                    item.Id, playlist.Id, itemMedia.Id, itemMedia.HlsStatus);
                                continue;
                            }
                            itemStreamType = "HLS";
                            itemUrl = $"/api/media/{itemMedia.Id}/hls/index.m3u8";
                        }
                        else if (!string.IsNullOrWhiteSpace(itemMedia.Url))
                        {
                            itemStreamType = "External";
                            itemUrl = itemMedia.Url;
                        }
                        else
                        {
                            itemStreamType = "Stream";
                            itemUrl = $"/api/media/{itemMedia.Id}/stream";
                        }

                        if (firstValidMedia == null)
                        {
                            firstValidMedia = itemMedia;
                        }

                        var itemDuration = item.DurationSeconds > 0
                            ? item.DurationSeconds
                            : (itemMedia.DurationSeconds > 0 ? itemMedia.DurationSeconds : 30);

                        calculatedTotalDuration += itemDuration;

                        playlistItemsPayload.Add(new PlaylistItemPayload
                        {
                            MediaId = item.MediaId,
                            MediaName = itemMedia.MediaName ?? "Media Item",
                            MediaType = itemMedia.FileType ?? "Video",
                            StreamType = itemStreamType,
                            MediaUrl = itemUrl,
                            DisplayOrder = item.DisplayOrder,
                            DurationSeconds = itemDuration,
                            Checksum = itemMedia.ChecksumSha256 ?? itemMedia.ChecksumMd5
                        });
                    }

                    if (playlistItemsPayload.Count > 0)
                    {
                        durationSeconds = calculatedTotalDuration;
                        media = firstValidMedia;
                        mediaType = firstValidMedia?.FileType ?? "Playlist";
                        streamType = (firstValidMedia?.FileType.Equals("Video", StringComparison.OrdinalIgnoreCase) == true && firstValidMedia?.HlsStatus == "Ready") ? "HLS" : "Stream";
                        mediaUrl = !string.IsNullOrWhiteSpace(firstValidMedia?.Url)
                            ? firstValidMedia.Url
                            : ((firstValidMedia?.FileType.Equals("Video", StringComparison.OrdinalIgnoreCase) == true && firstValidMedia?.HlsStatus == "Ready")
                                ? $"/api/media/{firstValidMedia.Id}/hls/index.m3u8"
                                : $"/api/media/{firstValidMedia?.Id}/stream");
                    }
                    else
                    {
                        playlistItemsPayload = null;
                        media = null;
                    }
                }
            }
        }

        // P1 Fix: Kiểm tra chặt chẽ nội dung phát sóng hợp lệ.
        // Nếu bản tin không có media hợp lệ và không có playlist với ít nhất 1 media còn hoạt động,
        // TUYỆT ĐỐI KHÔNG dispatch, không chiếm khóa occurrence, không gửi lệnh giả tới thiết bị!
        bool hasPlayableContent = media != null || (playlistItemsPayload != null && playlistItemsPayload.Count > 0);
        if (!hasPlayableContent)
        {
            _logger.LogWarning("Broadcast {BroadcastId} has no playable media or valid playlist items. Skipping dispatch.", broadcastId);
            return 0;
        }

        if (string.IsNullOrWhiteSpace(mediaUrl))
        {
            mediaUrl = !string.IsNullOrWhiteSpace(media?.Url)
                ? media.Url
                : $"/api/media/{media!.Id}/stream";
        }

        if (durationSeconds <= 0)
        {
            durationSeconds = media?.DurationSeconds > 0 ? media.DurationSeconds : 30;
        }

        foreach (var deviceId in targetDeviceIds)
        {
            // Idempotency Occurrence Key: unique per broadcast, schedule, timeslot, date, and device
            var occurrenceKey = $"OCC:{broadcast.Id}:{activeScheduleId}:{activeTimeSlotId}:{dateKey}:{deviceId}";

            // 1. Kiểm tra CSDL xem occurrence này đã được điều phối thành công ("Đang phát" hoặc "Hoàn thành") hay chưa
            var alreadyDispatchedInDb = await _context.DevicePlayHistories
                .AnyAsync(h => h.BroadcastId == broadcast.Id &&
                               h.DeviceId == deviceId &&
                               (h.PlayResult == "Đang phát" || h.PlayResult == "Hoàn thành" || h.PlayResult == "Thành công") &&
                               h.Notes != null &&
                               h.Notes.Contains(occurrenceKey),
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
                                   h.Notes.Contains(occurrenceKey),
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
                Payload = new StartBroadcastCommandPayload
                {
                    BroadcastId = broadcast.Id,
                    ScheduleId = activeScheduleId,
                    TimeSlotId = activeTimeSlotId,
                    FacilityId = broadcast.FacilityId,
                    BroadcastCode = broadcast.BroadcastCode,
                    BroadcastName = broadcast.BroadcastName,
                    MediaId = broadcast.MediaId.HasValue ? broadcast.MediaId.Value : (Guid?)null,
                    MediaType = mediaType,
                    StreamType = streamType,
                    MediaUrl = mediaUrl,
                    DurationSeconds = durationSeconds,
                    Checksum = media?.ChecksumSha256 ?? media?.ChecksumMd5,
                    PlaylistId = broadcast.PlaylistId,
                    PlayMode = playlist?.PlayMode ?? "Theo thứ tự",
                    PlaylistItems = playlistItemsPayload,
                    OccurrenceKey = occurrenceKey,
                    SentAt = now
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

                // Nếu trước đó đã ghi nhận "Thiết bị offline" cho occurrence này, nâng cấp bản ghi sang "Đang phát"
                var existingOfflineHistory = await _context.DevicePlayHistories
                    .FirstOrDefaultAsync(h => h.BroadcastId == broadcast.Id &&
                                              h.DeviceId == deviceId &&
                                              h.PlayResult == "Thiết bị offline" &&
                                              h.Notes != null &&
                                              h.Notes.Contains(occurrenceKey),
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

    public async Task<int> StopBroadcastsOutsideActiveSchedulesAsync(
        IReadOnlySet<Guid> activeScheduleIds,
        CancellationToken cancellationToken = default)
    {
        var runningHistories = await _context.DevicePlayHistories
            .Where(x => !x.IsDeleted && x.PlayResult == "Đang phát" && x.BroadcastScheduleId.HasValue)
            .OrderBy(x => x.StartedAt)
            .ToListAsync(cancellationToken);

        var expired = runningHistories
            .Where(x => !activeScheduleIds.Contains(x.BroadcastScheduleId!.Value))
            .ToList();
        if (expired.Count == 0)
            return 0;

        var stillActiveDeviceIds = runningHistories
            .Where(x => activeScheduleIds.Contains(x.BroadcastScheduleId!.Value))
            .Select(x => x.DeviceId)
            .ToHashSet();
        var expiredDeviceIds = expired.Select(x => x.DeviceId).Distinct().ToList();
        var devicesToStop = await _context.Devices
            .Where(x => expiredDeviceIds.Contains(x.Id) && !x.IsDeleted)
            .ToListAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow;
        foreach (var history in expired)
        {
            history.EndedAt = now;
            history.PlayResult = "Hoàn thành";
            history.Notes = $"{history.Notes}; StopReason=ScheduleEnded; StoppedAt={now:O}";
        }

        var stoppedCount = 0;
        foreach (var device in devicesToStop.Where(x => !stillActiveDeviceIds.Contains(x.Id)))
        {
            var commandId = Guid.NewGuid();
            _commandManager.RegisterCommand(commandId, device.Id, "StopBroadcast", "Pending");
            var sent = false;
            if (_connectionManager.TryGetConnectionId(device.Id, out var connectionId) && !string.IsNullOrEmpty(connectionId))
            {
                await _hubContext.Clients.Client(connectionId).SendAsync("ReceiveCommand", new DeviceCommandEnvelope
                {
                    CommandId = commandId,
                    DeviceId = device.Id,
                    Type = "StopBroadcast",
                    Payload = new { reason = "ScheduleEnded", stoppedAt = now }
                }, cancellationToken);
                _commandManager.MarkSent(commandId);
                sent = true;
            }

            device.PlayStatus = "Dừng phát bản tin";
            device.UpdatedAt = now;
            _context.DeviceActivityLogs.Add(new DeviceActivityLog
            {
                DeviceId = device.Id,
                ActionType = "StopBroadcast",
                Result = sent ? "Đã gửi" : "Thiết bị offline",
                ActionDetail = $"{{\"commandId\":\"{commandId}\",\"reason\":\"ScheduleEnded\",\"sentRealtime\":{sent.ToString().ToLower()}}}"
            });
            stoppedCount++;
        }

        await _context.SaveChangesAsync(cancellationToken);
        return stoppedCount;
    }

    private static TimeZoneInfo ResolveTimeZone(string? tzString)
    {
        if (string.IsNullOrWhiteSpace(tzString))
            tzString = "SE Asia Standard Time";

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(tzString);
        }
        catch (TimeZoneNotFoundException)
        {
            try
            {
                if (tzString.Equals("SE Asia Standard Time", StringComparison.OrdinalIgnoreCase) ||
                    tzString.Contains("07:00") || tzString.Contains("Bangkok") || tzString.Contains("Hanoi") || tzString.Contains("Vietnam"))
                {
                    return TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh");
                }
                return TimeZoneInfo.CreateCustomTimeZone("UTC+07:00", TimeSpan.FromHours(7), "SE Asia Standard Time", "SE Asia Standard Time");
            }
            catch
            {
                return TimeZoneInfo.CreateCustomTimeZone("UTC+07:00", TimeSpan.FromHours(7), "SE Asia Standard Time", "SE Asia Standard Time");
            }
        }
    }
}
