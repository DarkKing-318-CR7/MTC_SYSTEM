using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MTC_DeviceSimulator.Contracts;

public sealed class DeviceCommandEnvelope
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0";

    [JsonPropertyName("commandId")]
    public Guid CommandId { get; set; }

    [JsonPropertyName("correlationId")]
    public Guid? CorrelationId { get; set; }

    [JsonPropertyName("deviceId")]
    public Guid DeviceId { get; set; }

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("issuedAt")]
    public DateTimeOffset IssuedAt { get; set; }

    [JsonPropertyName("expiresAt")]
    public DateTimeOffset ExpiresAt { get; set; }

    [JsonPropertyName("payload")]
    public JsonElement? Payload { get; set; }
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
