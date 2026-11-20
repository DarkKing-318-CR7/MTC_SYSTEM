using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MTC_DeviceSimulator.Contracts;

public sealed class StartBroadcastCommandPayload
{
    [JsonPropertyName("broadcastId")]
    public Guid BroadcastId { get; set; }

    [JsonPropertyName("scheduleId")]
    public Guid? ScheduleId { get; set; }

    [JsonPropertyName("timeSlotId")]
    public Guid? TimeSlotId { get; set; }

    [JsonPropertyName("facilityId")]
    public Guid? FacilityId { get; set; }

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
    public string PlayMode { get; set; } = "Theo thứ tự"; // "Theo thứ tự", "Lặp lại"

    [JsonPropertyName("playlistItems")]
    public List<PlaylistItemPayload>? PlaylistItems { get; set; }

    [JsonPropertyName("occurrenceKey")]
    public string? OccurrenceKey { get; set; }

    [JsonPropertyName("sentAt")]
    public DateTimeOffset? SentAt { get; set; }

    public static StartBroadcastCommandPayload? FromJson(JsonElement? json)
    {
        if (!json.HasValue || json.Value.ValueKind != JsonValueKind.Object)
            return null;

        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        return JsonSerializer.Deserialize<StartBroadcastCommandPayload>(json.Value.GetRawText(), options);
    }
}

public sealed class PlaylistItemPayload
{
    [JsonPropertyName("mediaId")]
    public Guid MediaId { get; set; }

    [JsonPropertyName("mediaName")]
    public string MediaName { get; set; } = string.Empty;

    [JsonPropertyName("mediaType")]
    public string MediaType { get; set; } = "Video"; // "Video", "Audio", "Image"

    [JsonPropertyName("streamType")]
    public string StreamType { get; set; } = "HLS"; // "HLS", "Stream", "External"

    [JsonPropertyName("mediaUrl")]
    public string MediaUrl { get; set; } = string.Empty;

    [JsonPropertyName("displayOrder")]
    public int DisplayOrder { get; set; }

    [JsonPropertyName("durationSeconds")]
    public int DurationSeconds { get; set; }

    [JsonPropertyName("checksum")]
    public string? Checksum { get; set; }
}

public sealed class StopBroadcastCommandPayload
{
    [JsonPropertyName("broadcastId")]
    public Guid? BroadcastId { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    [JsonPropertyName("stoppedAt")]
    public DateTimeOffset? StoppedAt { get; set; }

    public static StopBroadcastCommandPayload? FromJson(JsonElement? json)
    {
        if (!json.HasValue || json.Value.ValueKind != JsonValueKind.Object)
            return null;

        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        return JsonSerializer.Deserialize<StopBroadcastCommandPayload>(json.Value.GetRawText(), options);
    }
}

public sealed class PlaybackReportRequest
{
    [JsonPropertyName("broadcastId")]
    public Guid BroadcastId { get; set; }

    [JsonPropertyName("endedAt")]
    public DateTimeOffset EndedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("result")]
    public string Result { get; set; } = "Hoàn thành"; // "Hoàn thành", "Thất bại"

    [JsonPropertyName("notes")]
    public string? Notes { get; set; }
}
