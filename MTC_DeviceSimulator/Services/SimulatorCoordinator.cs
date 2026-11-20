using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Client;
using MTC_DeviceSimulator.Configuration;
using MTC_DeviceSimulator.Models;

namespace MTC_DeviceSimulator.Services;

public sealed class SimulatorCoordinator
{
    private const int MaxLogCount = 500;
    private readonly ConcurrentQueue<SimulatorLogEntry> _logs = new();
    private long _logIdCounter;
    private int _reconnectCount;
    private readonly string _sessionNonce = Guid.NewGuid().ToString("N");

    public SimulatorOptions Options { get; }
    public DeviceAuthClient AuthClient { get; }
    public DeviceRealtimeClient RealtimeClient { get; }
    public HeartbeatService HeartbeatService { get; }
    public PlaybackCoordinator PlaybackCoordinator { get; }
    public ProtectedMediaProxy MediaProxy { get; }
    public SimulatorEventStream EventStream { get; }

    public SimulatorCoordinator(
        SimulatorOptions options,
        DeviceAuthClient authClient,
        DeviceRealtimeClient realtimeClient,
        HeartbeatService heartbeatService,
        ProtectedMediaProxy mediaProxy,
        SimulatorEventStream eventStream)
    {
        Options = options;
        AuthClient = authClient;
        RealtimeClient = realtimeClient;
        HeartbeatService = heartbeatService;
        MediaProxy = mediaProxy;
        EventStream = eventStream;

        PlaybackCoordinator = new PlaybackCoordinator(
            authClient,
            realtimeClient,
            options,
            AddLog,
            (evt, data) => _ = EventStream.BroadcastAsync(evt, data));

        RealtimeClient.StateChanged += state =>
        {
            if (state == "Reconnected") Interlocked.Increment(ref _reconnectCount);
            AddLog(new SimulatorLogEntry
            {
                Level = state == "Connected" || state == "Reconnected" ? "SUCCESS" : "WARN",
                Category = "SIGNALR",
                Message = $"SignalR state transitioned to: {state}"
            });
            _ = EventStream.BroadcastAsync("state_update", GetStateDto());
        };
    }

    public bool ValidateNonce(string? nonce)
    {
        return !string.IsNullOrWhiteSpace(nonce) &&
               string.Equals(nonce.Trim(), _sessionNonce, StringComparison.Ordinal);
    }

    public void AddLog(SimulatorLogEntry entry)
    {
        entry.Id = Interlocked.Increment(ref _logIdCounter);
        if (entry.Timestamp == default) entry.Timestamp = DateTimeOffset.UtcNow;

        _logs.Enqueue(entry);
        while (_logs.Count > MaxLogCount && _logs.TryDequeue(out _)) { }

        _ = EventStream.BroadcastAsync("log_entry", entry);
    }

    public IReadOnlyList<SimulatorLogEntry> GetLogs(int count = 100)
    {
        return _logs.Reverse().Take(count).Reverse().ToList();
    }

    public void ClearLogs()
    {
        while (_logs.TryDequeue(out _)) { }
    }

    public SimulatorStateDto GetStateDto()
    {
        var isConnected = RealtimeClient.State == HubConnectionState.Connected;
        string connStatus = isConnected
            ? "Đang kết nối"
            : (RealtimeClient.State == HubConnectionState.Reconnecting ? "Đang kết nối lại" : "Mất kết nối");

        return new SimulatorStateDto
        {
            DeviceCode = Options.DeviceCode,
            DeviceId = AuthClient.DeviceId,
            IsActivated = AuthClient.DeviceId.HasValue,
            IsConnected = isConnected,
            ConnectionStatus = connStatus,
            LastHeartbeatAt = HeartbeatService.LastHeartbeatAt,
            TokenExpiresAt = AuthClient.AccessTokenExpiresAt,
            Volume = Options.Volume,
            PlayStatus = Options.PlayStatus,
            BackendUrl = Options.BaseUrl,
            ReconnectCount = _reconnectCount,
            SessionNonce = _sessionNonce,
            Telemetry = new SimulatorTelemetryDto
            {
                Volume = Options.Volume,
                Latitude = Options.Latitude,
                Longitude = Options.Longitude,
                IpAddress = Options.IpAddress,
                InstallationAddress = Options.InstallationAddress,
                FreeStorageBytes = Options.FreeStorageBytes,
                AppVersion = Options.AppVersion,
                HeartbeatSeconds = Options.HeartbeatSeconds
            },
            CurrentBroadcast = PlaybackCoordinator.CurrentState
        };
    }

    public async Task<bool> ActivateAsync(ActivateRequestDto dto, CancellationToken cancellationToken = default)
    {
        AddLog(new SimulatorLogEntry
        {
            Level = "INFO",
            Category = "AUTH",
            Message = $"Initiating device activation for code: '{dto.DeviceCode}'"
        });

        var success = await AuthClient.ActivateWithCredentialsAsync(
            dto.DeviceCode,
            dto.Otp,
            dto.QrToken,
            dto.BackendUrl,
            cancellationToken);

        if (success)
        {
            AddLog(new SimulatorLogEntry
            {
                Level = "SUCCESS",
                Category = "AUTH",
                Message = $"Device successfully activated! DeviceId: {AuthClient.DeviceId}, ExpiresAt: {AuthClient.AccessTokenExpiresAt:O}"
            });

            // Automatically connect SignalR and start heartbeat
            await ConnectAsync(cancellationToken);
        }
        else
        {
            AddLog(new SimulatorLogEntry
            {
                Level = "ERROR",
                Category = "AUTH",
                Message = "Activation failed. Please verify device code and OTP/QR token."
            });
        }

        await EventStream.BroadcastAsync("state_update", GetStateDto(), cancellationToken);
        return success;
    }

    public async Task<bool> ConnectAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            AddLog(new SimulatorLogEntry
            {
                Level = "INFO",
                Category = "SIGNALR",
                Message = $"Connecting to SignalR Hub at {Options.BaseUrl}/hubs/device..."
            });

            await RealtimeClient.StartAsync(cancellationToken);
            HeartbeatService.Start();

            AddLog(new SimulatorLogEntry
            {
                Level = "SUCCESS",
                Category = "SIGNALR",
                Message = $"SignalR connected successfully! ConnectionId: {RealtimeClient.ConnectionId}"
            });

            await EventStream.BroadcastAsync("state_update", GetStateDto(), cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            AddLog(new SimulatorLogEntry
            {
                Level = "ERROR",
                Category = "SIGNALR",
                Message = $"Connection failed: {ex.Message}"
            });
            await EventStream.BroadcastAsync("state_update", GetStateDto(), cancellationToken);
            return false;
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        AddLog(new SimulatorLogEntry
        {
            Level = "WARN",
            Category = "SIGNALR",
            Message = "Simulating network disconnection (stopping SignalR transport & heartbeats)..."
        });

        HeartbeatService.Stop();
        await RealtimeClient.StopAsync(cancellationToken);

        await EventStream.BroadcastAsync("state_update", GetStateDto(), cancellationToken);
    }

    public async Task<bool> ReconnectAsync(CancellationToken cancellationToken = default)
    {
        AddLog(new SimulatorLogEntry
        {
            Level = "INFO",
            Category = "SIGNALR",
            Message = "Re-establishing SignalR connection..."
        });

        await DisconnectAsync(cancellationToken);
        await Task.Delay(500, cancellationToken);
        return await ConnectAsync(cancellationToken);
    }

    public async Task UpdateTelemetryAsync(TelemetryUpdateRequestDto dto, CancellationToken cancellationToken = default)
    {
        if (dto.Volume.HasValue && dto.Volume.Value >= 0 && dto.Volume.Value <= 100)
            Options.Volume = dto.Volume.Value;
        if (dto.Latitude.HasValue)
            Options.Latitude = dto.Latitude.Value;
        if (dto.Longitude.HasValue)
            Options.Longitude = dto.Longitude.Value;
        if (!string.IsNullOrWhiteSpace(dto.IpAddress))
            Options.IpAddress = dto.IpAddress.Trim();
        if (!string.IsNullOrWhiteSpace(dto.InstallationAddress))
            Options.InstallationAddress = dto.InstallationAddress.Trim();
        if (dto.FreeStorageBytes.HasValue)
            Options.FreeStorageBytes = dto.FreeStorageBytes.Value;
        if (dto.HeartbeatSeconds.HasValue && dto.HeartbeatSeconds.Value > 0)
            Options.HeartbeatSeconds = dto.HeartbeatSeconds.Value;

        AddLog(new SimulatorLogEntry
        {
            Level = "INFO",
            Category = "TELEMETRY",
            Message = $"Telemetry updated: Vol={Options.Volume}%, IP={Options.IpAddress}, Interval={Options.HeartbeatSeconds}s"
        });

        // Trigger immediate heartbeat to sync with backend
        if (RealtimeClient.State == HubConnectionState.Connected)
        {
            await RealtimeClient.SendHeartbeatAsync(new Contracts.DeviceHeartbeatRequest
            {
                SentAt = DateTimeOffset.UtcNow,
                Volume = Options.Volume,
                PlayStatus = Options.PlayStatus,
                IpAddress = Options.IpAddress,
                Latitude = Options.Latitude,
                Longitude = Options.Longitude,
                InstallationAddress = Options.InstallationAddress,
                FreeStorageBytes = Options.FreeStorageBytes,
                AppVersion = Options.AppVersion
            }, cancellationToken);
        }

        await EventStream.BroadcastAsync("state_update", GetStateDto(), cancellationToken);
    }

    public async Task ClearSessionAsync(CancellationToken cancellationToken = default)
    {
        AddLog(new SimulatorLogEntry
        {
            Level = "WARN",
            Category = "AUTH",
            Message = "Clearing session memory, credentials, and disconnecting..."
        });

        await DisconnectAsync(cancellationToken);
        AuthClient.ClearSession();
        Options.DeviceCode = string.Empty;

        await EventStream.BroadcastAsync("state_update", GetStateDto(), cancellationToken);
    }
}
