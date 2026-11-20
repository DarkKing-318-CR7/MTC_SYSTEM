using System;
using System.Text.Json.Serialization;

namespace MTC_DeviceSimulator.Contracts;

public sealed class ActivateDeviceRequest
{
    [JsonPropertyName("deviceCode")]
    public string DeviceCode { get; set; } = string.Empty;

    [JsonPropertyName("qrToken")]
    public string? QrToken { get; set; }

    [JsonPropertyName("otp")]
    public string? Otp { get; set; }
}

public sealed class RefreshDeviceTokenRequest
{
    [JsonPropertyName("deviceCode")]
    public string DeviceCode { get; set; } = string.Empty;

    [JsonPropertyName("refreshToken")]
    public string RefreshToken { get; set; } = string.Empty;
}

public sealed class DeviceTokenResponse
{
    [JsonPropertyName("deviceId")]
    public Guid DeviceId { get; set; }

    [JsonPropertyName("deviceCode")]
    public string DeviceCode { get; set; } = string.Empty;

    [JsonPropertyName("tokenType")]
    public string TokenType { get; set; } = "Bearer";

    [JsonPropertyName("accessToken")]
    public string AccessToken { get; set; } = string.Empty;

    [JsonPropertyName("accessTokenExpiresAt")]
    public DateTimeOffset AccessTokenExpiresAt { get; set; }

    [JsonPropertyName("refreshToken")]
    public string RefreshToken { get; set; } = string.Empty;

    [JsonPropertyName("refreshTokenExpiresAt")]
    public DateTimeOffset RefreshTokenExpiresAt { get; set; }
}
