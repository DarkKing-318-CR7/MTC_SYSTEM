using System;
using System.Text.Json.Serialization;

namespace MTC_DeviceSimulator.Models;

public sealed class SimulatorTelemetryDto
{
    [JsonPropertyName("volume")]
    public int Volume { get; set; } = 50;

    [JsonPropertyName("latitude")]
    public double Latitude { get; set; } = 10.762622;

    [JsonPropertyName("longitude")]
    public double Longitude { get; set; } = 106.660172;

    [JsonPropertyName("ipAddress")]
    public string IpAddress { get; set; } = "127.0.0.1";

    [JsonPropertyName("installationAddress")]
    public string InstallationAddress { get; set; } = "DEV4 Device Simulator";

    [JsonPropertyName("freeStorageBytes")]
    public long FreeStorageBytes { get; set; } = 1073741824;

    [JsonPropertyName("appVersion")]
    public string AppVersion { get; set; } = "dev4-simulator/1.0.0";

    [JsonPropertyName("heartbeatSeconds")]
    public int HeartbeatSeconds { get; set; } = 20;
}

public sealed class SimulatorStateDto
{
    [JsonPropertyName("deviceCode")]
    public string DeviceCode { get; set; } = string.Empty;

    [JsonPropertyName("deviceId")]
    public Guid? DeviceId { get; set; }

    [JsonPropertyName("isActivated")]
    public bool IsActivated { get; set; }

    [JsonPropertyName("isConnected")]
    public bool IsConnected { get; set; }

    [JsonPropertyName("connectionStatus")]
    public string ConnectionStatus { get; set; } = "Mất kết nối";

    [JsonPropertyName("lastHeartbeatAt")]
    public DateTimeOffset? LastHeartbeatAt { get; set; }

    [JsonPropertyName("tokenExpiresAt")]
    public DateTimeOffset? TokenExpiresAt { get; set; } // Note: Expiry timestamp only, NEVER token string!

    [JsonPropertyName("volume")]
    public int Volume { get; set; } = 50;

    [JsonPropertyName("playStatus")]
    public string PlayStatus { get; set; } = "Dừng phát bản tin";

    [JsonPropertyName("backendUrl")]
    public string BackendUrl { get; set; } = "http://localhost:5006";

    [JsonPropertyName("reconnectCount")]
    public int ReconnectCount { get; set; }

    [JsonPropertyName("telemetry")]
    public SimulatorTelemetryDto Telemetry { get; set; } = new();

    [JsonPropertyName("currentBroadcast")]
    public PlaybackState? CurrentBroadcast { get; set; }

    [JsonPropertyName("sessionNonce")]
    public string SessionNonce { get; set; } = string.Empty;
}

public sealed class ActivateRequestDto
{
    [JsonPropertyName("deviceCode")]
    public string DeviceCode { get; set; } = string.Empty;

    [JsonPropertyName("otp")]
    public string? Otp { get; set; }

    [JsonPropertyName("qrToken")]
    public string? QrToken { get; set; }

    [JsonPropertyName("backendUrl")]
    public string? BackendUrl { get; set; }

    [JsonPropertyName("sessionNonce")]
    public string? SessionNonce { get; set; }
}

public sealed class TelemetryUpdateRequestDto
{
    [JsonPropertyName("volume")]
    public int? Volume { get; set; }

    [JsonPropertyName("latitude")]
    public double? Latitude { get; set; }

    [JsonPropertyName("longitude")]
    public double? Longitude { get; set; }

    [JsonPropertyName("ipAddress")]
    public string? IpAddress { get; set; }

    [JsonPropertyName("installationAddress")]
    public string? InstallationAddress { get; set; }

    [JsonPropertyName("freeStorageBytes")]
    public long? FreeStorageBytes { get; set; }

    [JsonPropertyName("heartbeatSeconds")]
    public int? HeartbeatSeconds { get; set; }

    [JsonPropertyName("sessionNonce")]
    public string? SessionNonce { get; set; }
}

public sealed class PlayerEventDto
{
    [JsonPropertyName("eventType")]
    public string EventType { get; set; } = string.Empty; // ready, playing, paused, ended, error, buffering, timeupdate

    [JsonPropertyName("broadcastId")]
    public Guid? BroadcastId { get; set; }

    [JsonPropertyName("itemIndex")]
    public int? ItemIndex { get; set; }

    [JsonPropertyName("currentTime")]
    public double? CurrentTime { get; set; }

    [JsonPropertyName("duration")]
    public double? Duration { get; set; }

    [JsonPropertyName("mediaUrl")]
    public string? MediaUrl { get; set; }

    [JsonPropertyName("errorCode")]
    public string? ErrorCode { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("sessionNonce")]
    public string? SessionNonce { get; set; }
}
