using System;
using System.Text.Json.Serialization;

namespace MTC_DeviceSimulator.Models;

public sealed class SimulatorLogEntry
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("timestamp")]
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("level")]
    public string Level { get; set; } = "INFO"; // "INFO", "SUCCESS", "WARN", "ERROR"

    [JsonPropertyName("category")]
    public string Category { get; set; } = "GENERAL";

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
}
