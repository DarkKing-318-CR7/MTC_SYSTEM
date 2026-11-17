using System.Text.Json.Serialization;
using System.ComponentModel.DataAnnotations;

namespace MTC_System.Realtime;

public sealed class DeviceCommandEnvelope
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0";

    [JsonPropertyName("commandId")]
    public Guid CommandId { get; set; } = Guid.NewGuid();

    [JsonPropertyName("correlationId")]
    public Guid? CorrelationId { get; set; }

    [JsonPropertyName("deviceId")]
    public Guid DeviceId { get; set; }

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("issuedAt")]
    public DateTimeOffset IssuedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("expiresAt")]
    public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.UtcNow.AddMinutes(5);

    [JsonPropertyName("payload")]
    public object? Payload { get; set; }
}

public sealed class DeviceHeartbeatRequest
{
    [JsonPropertyName("sentAt")]
    public DateTimeOffset SentAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("volume")]
    public int? Volume { get; set; }

    [JsonPropertyName("playStatus")]
    public string? PlayStatus { get; set; }

    [JsonPropertyName("ipAddress")]
    public string? IpAddress { get; set; }

    [JsonPropertyName("latitude")]
    public double? Latitude { get; set; }

    [JsonPropertyName("longitude")]
    public double? Longitude { get; set; }

    [JsonPropertyName("installationAddress")]
    [StringLength(500)]
    public string? InstallationAddress { get; set; }

    [JsonPropertyName("freeStorageBytes")]
    public long? FreeStorageBytes { get; set; }

    [JsonPropertyName("appVersion")]
    public string? AppVersion { get; set; }
}

public sealed class DeviceCommandAckRequest
{
    [JsonPropertyName("commandId")]
    public Guid CommandId { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = "Success"; // Success, Failed, Rejected

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("executedAt")]
    public DateTimeOffset ExecutedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class PlaybackReportRequest
{
    [JsonPropertyName("broadcastId")]
    public Guid BroadcastId { get; set; }

    [JsonPropertyName("startedAt")]
    public DateTimeOffset StartedAt { get; set; }

    [JsonPropertyName("endedAt")]
    public DateTimeOffset EndedAt { get; set; }

    [JsonPropertyName("result")]
    public string Result { get; set; } = "Hoàn thành";

    [JsonPropertyName("errorCode")]
    public string? ErrorCode { get; set; }

    [JsonPropertyName("notes")]
    public string? Notes { get; set; }
}

public sealed class StartBroadcastCommandPayload
{
    [JsonPropertyName("broadcastId")]
    public Guid BroadcastId { get; set; }

    [JsonPropertyName("scheduleId")]
    public Guid ScheduleId { get; set; }

    [JsonPropertyName("timeSlotId")]
    public Guid TimeSlotId { get; set; }

    [JsonPropertyName("facilityId")]
    public Guid FacilityId { get; set; }

    [JsonPropertyName("broadcastCode")]
    public string BroadcastCode { get; set; } = string.Empty;

    [JsonPropertyName("broadcastName")]
    public string BroadcastName { get; set; } = string.Empty;

    [JsonPropertyName("mediaId")]
    public Guid? MediaId { get; set; }

    [JsonPropertyName("mediaType")]
    public string? MediaType { get; set; }

    [JsonPropertyName("streamType")]
    public string? StreamType { get; set; }

    [JsonPropertyName("mediaUrl")]
    public string? MediaUrl { get; set; }

    [JsonPropertyName("durationSeconds")]
    public int DurationSeconds { get; set; }

    [JsonPropertyName("checksum")]
    public string? Checksum { get; set; }

    [JsonPropertyName("playlistId")]
    public Guid? PlaylistId { get; set; }

    [JsonPropertyName("playMode")]
    public string? PlayMode { get; set; }

    [JsonPropertyName("playlistItems")]
    public List<PlaylistItemPayload>? PlaylistItems { get; set; }

    [JsonPropertyName("occurrenceKey")]
    public string OccurrenceKey { get; set; } = string.Empty;

    [JsonPropertyName("sentAt")]
    public DateTimeOffset SentAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class PlaylistItemPayload
{
    [JsonPropertyName("mediaId")]
    public Guid MediaId { get; set; }

    [JsonPropertyName("mediaName")]
    public string MediaName { get; set; } = string.Empty;

    [JsonPropertyName("mediaType")]
    public string MediaType { get; set; } = "Video";

    [JsonPropertyName("streamType")]
    public string StreamType { get; set; } = "HLS";

    [JsonPropertyName("mediaUrl")]
    public string MediaUrl { get; set; } = string.Empty;

    [JsonPropertyName("displayOrder")]
    public int DisplayOrder { get; set; }

    [JsonPropertyName("durationSeconds")]
    public int DurationSeconds { get; set; }

    [JsonPropertyName("checksum")]
    public string? Checksum { get; set; }
}
