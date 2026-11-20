using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Client;
using MTC_DeviceSimulator.Configuration;
using MTC_DeviceSimulator.Contracts;

namespace MTC_DeviceSimulator.Services;

public sealed class HeartbeatService
{
    private readonly DeviceRealtimeClient _realtimeClient;
    private readonly SimulatorOptions _options;
    private CancellationTokenSource? _cts;
    private Task? _runningTask;

    public DateTimeOffset? LastHeartbeatAt { get; private set; }

    public HeartbeatService(DeviceRealtimeClient realtimeClient, SimulatorOptions options)
    {
        _realtimeClient = realtimeClient;
        _options = options;
    }

    public void Start()
    {
        Stop();
        _cts = new CancellationTokenSource();
        _runningTask = RunAsync(_cts.Token);
    }

    public void Stop()
    {
        if (_cts != null)
        {
            _cts.Cancel();
            _cts.Dispose();
            _cts = null;
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, _options.HeartbeatSeconds));
        Console.WriteLine($"[HEARTBEAT SERVICE] Started periodic heartbeat every {interval.TotalSeconds}s.");

        using var timer = new PeriodicTimer(interval);
        while (!cancellationToken.IsCancellationRequested && await timer.WaitForNextTickAsync(cancellationToken))
        {
            try
            {
                if (_realtimeClient.State != HubConnectionState.Connected)
                {
                    Console.WriteLine($"[HEARTBEAT SERVICE] SignalR connection state is '{_realtimeClient.State}'; skipping heartbeat tick.");
                    continue;
                }

                var request = new DeviceHeartbeatRequest
                {
                    SentAt = DateTimeOffset.UtcNow,
                    Volume = _options.Volume,
                    PlayStatus = _options.PlayStatus,
                    IpAddress = _options.IpAddress,
                    Latitude = _options.Latitude,
                    Longitude = _options.Longitude,
                    InstallationAddress = _options.InstallationAddress,
                    FreeStorageBytes = _options.FreeStorageBytes,
                    AppVersion = _options.AppVersion
                };

                var success = await _realtimeClient.SendHeartbeatAsync(request, cancellationToken);
                if (success)
                {
                    LastHeartbeatAt = DateTimeOffset.UtcNow;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[HEARTBEAT SERVICE ERROR] Exception in heartbeat loop: {ex.Message}");
                Console.ResetColor();
            }
        }

        Console.WriteLine("[HEARTBEAT SERVICE] Heartbeat loop terminated.");
    }
}
