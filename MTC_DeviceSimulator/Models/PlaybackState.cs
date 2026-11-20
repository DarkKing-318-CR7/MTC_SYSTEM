using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace MTC_DeviceSimulator.Models;

public sealed class PlaybackDescriptorItem
{
    [JsonPropertyName("mediaId")]
    public Guid MediaId { get; set; }

    [JsonPropertyName("mediaName")]
    public string MediaName { get; set; } = string.Empty;

    [JsonPropertyName("mediaType")]
    public string MediaType { get; set; } = "Video"; // Video, Audio, Image

    [JsonPropertyName("streamType")]
    public string StreamType { get; set; } = "HLS"; // HLS, Stream, External

    [JsonPropertyName("playbackUrl")]
    public string PlaybackUrl { get; set; } = string.Empty;

    [JsonPropertyName("displayOrder")]
    public int DisplayOrder { get; set; }

    [JsonPropertyName("durationSeconds")]
    public int DurationSeconds { get; set; }
}

public sealed class PlaybackState
{
    [JsonPropertyName("broadcastId")]
    public Guid BroadcastId { get; set; }

    [JsonPropertyName("broadcastCode")]
    public string BroadcastCode { get; set; } = string.Empty;

    [JsonPropertyName("broadcastName")]
    public string BroadcastName { get; set; } = string.Empty;

    [JsonPropertyName("scheduleId")]
    public Guid? ScheduleId { get; set; }

    [JsonPropertyName("timeSlotId")]
    public Guid? TimeSlotId { get; set; }

    [JsonPropertyName("occurrenceKey")]
    public string? OccurrenceKey { get; set; }

    [JsonPropertyName("currentMediaName")]
    public string CurrentMediaName { get; set; } = string.Empty;

    [JsonPropertyName("currentMediaType")]
    public string CurrentMediaType { get; set; } = "Video";

    [JsonPropertyName("currentStreamType")]
    public string CurrentStreamType { get; set; } = "HLS";

    [JsonPropertyName("currentMediaUrl")]
    public string CurrentMediaUrl { get; set; } = string.Empty;

    [JsonPropertyName("currentItemIndex")]
    public int CurrentItemIndex { get; set; }

    [JsonPropertyName("totalItems")]
    public int TotalItems { get; set; } = 1;

    [JsonPropertyName("playMode")]
    public string PlayMode { get; set; } = "Theo thứ tự";

    [JsonPropertyName("startedAt")]
    public DateTimeOffset? StartedAt { get; set; }

    [JsonPropertyName("expectedDurationSeconds")]
    public int ExpectedDurationSeconds { get; set; }

    [JsonPropertyName("elapsedSeconds")]
    public double ElapsedSeconds { get; set; }

    [JsonPropertyName("playerStatus")]
    public string PlayerStatus { get; set; } = "Idle"; // Idle, Loading, Buffering, Playing, Paused, Completed, Failed, Stopped

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("errorCode")]
    public string? ErrorCode { get; set; }

    [JsonPropertyName("items")]
    public List<PlaybackDescriptorItem> Items { get; set; } = new();
}
