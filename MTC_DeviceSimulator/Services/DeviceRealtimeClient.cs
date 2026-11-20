using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Client;
using MTC_DeviceSimulator.Configuration;
using MTC_DeviceSimulator.Contracts;

namespace MTC_DeviceSimulator.Services;

public sealed class DeviceRealtimeClient : IAsyncDisposable
{
    private readonly DeviceAuthClient _authClient;
    private readonly SimulatorOptions _options;
    private HubConnection? _hubConnection;
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private bool _isDisposed;

    // Events and callbacks for extensibility & testing
    public event Func<DeviceCommandEnvelope, Task>? CommandReceived;
    public event Func<DeviceCommandAckRequest, Task>? CommandAcked;
    public event Action<string>? StateChanged;

    public Func<DeviceCommandEnvelope, Task<bool>>? StartBroadcastHandler { get; set; }
    public Func<DeviceCommandEnvelope, Task<bool>>? StopBroadcastHandler { get; set; }
    public Func<int, Task<bool>>? VolumeChangedHandler { get; set; }

    public HubConnectionState State => _hubConnection?.State ?? HubConnectionState.Disconnected;
    public string? ConnectionId => _hubConnection?.ConnectionId;

    public DeviceRealtimeClient(DeviceAuthClient authClient, SimulatorOptions options)
    {
        _authClient = authClient;
        _options = options;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            if (_hubConnection != null)
            {
                if (_hubConnection.State == HubConnectionState.Connected)
                {
                    return;
                }

                // Clean up previous inactive connection before instantiating new one
                try
                {
                    await _hubConnection.DisposeAsync();
                }
                catch { }
                _hubConnection = null;
            }

            var hubUrl = $"{_options.BaseUrl.TrimEnd('/')}/hubs/device";
            Console.WriteLine($"[SIGNALR] Initializing HubConnection to: {hubUrl}");

            _hubConnection = new HubConnectionBuilder()
                .WithUrl(hubUrl, httpOptions =>
                {
                    httpOptions.AccessTokenProvider = async () =>
                    {
                        var token = await _authClient.GetValidAccessTokenAsync(cancellationToken);
                        return token;
                    };
                })
                .WithAutomaticReconnect(new[]
                {
                    TimeSpan.Zero,
                    TimeSpan.FromSeconds(2),
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(10),
                    TimeSpan.FromSeconds(30)
                })
                .Build();

            _hubConnection.Reconnecting += error =>
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"[SIGNALR] Reconnecting... Reason: {error?.Message ?? "Transport closed"}");
                Console.ResetColor();
                StateChanged?.Invoke("Reconnecting");
                return Task.CompletedTask;
            };

            _hubConnection.Reconnected += async newConnId =>
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"[SIGNALR] Reconnected! ConnectionId: {newConnId}");
                Console.ResetColor();
                StateChanged?.Invoke("Reconnected");

                // Immediately send heartbeat upon reconnected
                await SendInitialHeartbeatAsync();
            };

            _hubConnection.Closed += error =>
            {
                Console.ForegroundColor = ConsoleColor.DarkYellow;
                Console.WriteLine($"[SIGNALR] Connection closed. Reason: {error?.Message ?? "Normal closure"}");
                Console.ResetColor();
                StateChanged?.Invoke("Closed");
                return Task.CompletedTask;
            };

            // Register ReceiveCommand handler
            _hubConnection.On<DeviceCommandEnvelope>("ReceiveCommand", async envelope =>
            {
                await HandleReceiveCommandAsync(envelope);
            });

            Console.WriteLine("[SIGNALR] Connecting to DeviceHub...");
            await _hubConnection.StartAsync(cancellationToken);

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"[SIGNALR SUCCESS] Connected! ConnectionId: {_hubConnection.ConnectionId}");
            Console.ResetColor();
            StateChanged?.Invoke("Connected");

            // Send initial heartbeat immediately
            await SendInitialHeartbeatAsync();
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            if (_hubConnection != null)
            {
                Console.WriteLine("[SIGNALR] Disconnecting from DeviceHub cleanly...");
                try
                {
                    await _hubConnection.StopAsync(cancellationToken);
                }
                catch { }

                try
                {
                    await _hubConnection.DisposeAsync();
                }
                catch { }

                _hubConnection = null;
                Console.WriteLine("[SIGNALR] Disconnected and connection disposed.");
                StateChanged?.Invoke("Disconnected");
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<bool> SendHeartbeatAsync(DeviceHeartbeatRequest request, CancellationToken cancellationToken = default)
    {
        if (_hubConnection == null || _hubConnection.State != HubConnectionState.Connected)
        {
            Console.WriteLine($"[HEARTBEAT SKIPPED] Cannot send heartbeat; SignalR state is '{State}'.");
            return false;
        }

        try
        {
            var success = await _hubConnection.InvokeAsync<bool>("SendHeartbeat", request, cancellationToken);
            if (success)
            {
                Console.WriteLine($"[HEARTBEAT SUCCESS] Sent at {request.SentAt:HH:mm:ss}, Volume: {request.Volume}, Status: {request.PlayStatus}");
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("[HEARTBEAT REJECTED] Server returned false for SendHeartbeat.");
                Console.ResetColor();
            }
            return success;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[HEARTBEAT ERROR] Error sending heartbeat: {ex.Message}");
            Console.ResetColor();
            return false;
        }
    }

    public async Task<bool> AcknowledgeCommandAsync(DeviceCommandAckRequest request, CancellationToken cancellationToken = default)
    {
        if (_hubConnection == null || _hubConnection.State != HubConnectionState.Connected)
        {
            Console.WriteLine($"[ACK SKIPPED] Cannot send ACK; SignalR state is '{State}'.");
            return false;
        }

        try
        {
            var success = await _hubConnection.InvokeAsync<bool>("AcknowledgeCommand", request, cancellationToken);
            Console.WriteLine($"[ACK SENT] CommandId: {request.CommandId}, Status: {request.Status}, ServerAck: {success}");
            if (CommandAcked != null)
            {
                await CommandAcked.Invoke(request);
            }
            return success;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[ACK ERROR] Failed to send ACK: {ex.Message}");
            Console.ResetColor();
            return false;
        }
    }

    public async Task<bool> ReportPlaybackResultAsync(PlaybackReportRequest request, CancellationToken cancellationToken = default)
    {
        if (_hubConnection == null || _hubConnection.State != HubConnectionState.Connected)
        {
            Console.WriteLine($"[REPORT SKIPPED] Cannot send playback report via Hub; SignalR state is '{State}'. Attempting REST fallback...");
            return await ReportPlaybackResultRestFallbackAsync(request, cancellationToken);
        }

        try
        {
            Console.WriteLine($"[PLAYBACK REPORT] Reporting to Hub: BroadcastId={request.BroadcastId}, Result={request.Result}, EndedAt={request.EndedAt:O}");
            var success = await _hubConnection.InvokeAsync<bool>("ReportPlaybackResult", request, cancellationToken);
            Console.WriteLine($"[PLAYBACK REPORT SENT] Result: {request.Result}, ServerAck: {success}");
            return success;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"[PLAYBACK REPORT HUB ERROR] Hub invocation failed: {ex.Message}. Falling back to REST API...");
            Console.ResetColor();
            return await ReportPlaybackResultRestFallbackAsync(request, cancellationToken);
        }
    }

    private async Task<bool> ReportPlaybackResultRestFallbackAsync(PlaybackReportRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var token = await _authClient.GetValidAccessTokenAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(token)) return false;

            using var httpClient = new System.Net.Http.HttpClient { BaseAddress = new Uri(_options.BaseUrl) };
            httpClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

            var resp = await httpClient.PostAsJsonAsync("/api/device-auth/playback-result", request, cancellationToken);
            Console.WriteLine($"[PLAYBACK REPORT REST] Server returned: {resp.StatusCode}");
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[PLAYBACK REPORT REST ERROR] REST report failed: {ex.Message}");
            Console.ResetColor();
            return false;
        }
    }

    private async Task HandleReceiveCommandAsync(DeviceCommandEnvelope envelope)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"\n[COMMAND RECEIVED] ID: {envelope.CommandId}, Type: '{envelope.Type}', IssuedAt: {envelope.IssuedAt:O}");
        Console.ResetColor();

        if (CommandReceived != null)
        {
            await CommandReceived.Invoke(envelope);
        }

        switch (envelope.Type.ToLowerInvariant())
        {
            case "setvolume":
                await HandleSetVolumeAsync(envelope);
                break;

            case "reboot":
                await HandleRebootAsync(envelope);
                break;

            case "startbroadcast":
                if (StartBroadcastHandler != null)
                {
                    await StartBroadcastHandler(envelope);
                }
                else
                {
                    Console.WriteLine($"[COMMAND] Broadcast control simulation for '{envelope.Type}'. Logging ACK as Success.");
                    await AcknowledgeCommandAsync(new DeviceCommandAckRequest
                    {
                        CommandId = envelope.CommandId,
                        Status = "Success",
                        ExecutedAt = DateTimeOffset.UtcNow
                    });
                }
                break;

            case "stopbroadcast":
                if (StopBroadcastHandler != null)
                {
                    await StopBroadcastHandler(envelope);
                }
                else
                {
                    Console.WriteLine($"[COMMAND] Broadcast control simulation for '{envelope.Type}'. Logging ACK as Success.");
                    await AcknowledgeCommandAsync(new DeviceCommandAckRequest
                    {
                        CommandId = envelope.CommandId,
                        Status = "Success",
                        ExecutedAt = DateTimeOffset.UtcNow
                    });
                }
                break;

            default:
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"[COMMAND UNRECOGNIZED] Command '{envelope.Type}' is not supported. Sending Rejected ACK.");
                Console.ResetColor();
                await AcknowledgeCommandAsync(new DeviceCommandAckRequest
                {
                    CommandId = envelope.CommandId,
                    Status = "Rejected",
                    ErrorMessage = $"Command type '{envelope.Type}' is not supported by this simulator.",
                    ExecutedAt = DateTimeOffset.UtcNow
                });
                break;
        }
    }

    private async Task HandleSetVolumeAsync(DeviceCommandEnvelope envelope)
    {
        try
        {
            int? newVolume = null;
            if (envelope.Payload.HasValue && envelope.Payload.Value.ValueKind == JsonValueKind.Object)
            {
                if (envelope.Payload.Value.TryGetProperty("volume", out var volProp) && volProp.TryGetInt32(out var parsedVol))
                {
                    newVolume = parsedVol;
                }
            }

            if (!newVolume.HasValue || newVolume.Value < 0 || newVolume.Value > 100)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"[COMMAND ERROR] Invalid volume value: {newVolume}");
                Console.ResetColor();
                await AcknowledgeCommandAsync(new DeviceCommandAckRequest
                {
                    CommandId = envelope.CommandId,
                    Status = "Failed",
                    ErrorMessage = "Volume must be between 0 and 100",
                    ExecutedAt = DateTimeOffset.UtcNow
                });
                return;
            }

            _options.Volume = newVolume.Value;
            if (VolumeChangedHandler != null)
            {
                await VolumeChangedHandler(newVolume.Value);
            }
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"[COMMAND SUCCESS] Device volume updated to: {_options.Volume}%");
            Console.ResetColor();

            await AcknowledgeCommandAsync(new DeviceCommandAckRequest
            {
                CommandId = envelope.CommandId,
                Status = "Success",
                ExecutedAt = DateTimeOffset.UtcNow
            });

            // Send updated heartbeat right after ACK
            await SendInitialHeartbeatAsync();
        }
        catch (Exception ex)
        {
            await AcknowledgeCommandAsync(new DeviceCommandAckRequest
            {
                CommandId = envelope.CommandId,
                Status = "Failed",
                ErrorMessage = ex.Message,
                ExecutedAt = DateTimeOffset.UtcNow
            });
        }
    }

    private async Task HandleRebootAsync(DeviceCommandEnvelope envelope)
    {
        Console.ForegroundColor = ConsoleColor.Magenta;
        Console.WriteLine("[COMMAND] Executing simulated Reboot lifecycle...");
        Console.ResetColor();

        // 1. Send ACK Success first
        await AcknowledgeCommandAsync(new DeviceCommandAckRequest
        {
            CommandId = envelope.CommandId,
            Status = "Success",
            ExecutedAt = DateTimeOffset.UtcNow
        });

        // 2. Simulate controlled reboot in background (disconnect, wait 2s, reconnect)
        _ = Task.Run(async () =>
        {
            try
            {
                Console.WriteLine("[REBOOT SIMULATION] Simulating hardware restart (disconnecting transport)...");
                await StopAsync();

                await Task.Delay(2000);

                Console.WriteLine("[REBOOT SIMULATION] Hardware restarted. Reconnecting to DeviceHub...");
                await StartAsync();
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[REBOOT SIMULATION ERROR] {ex.Message}");
                Console.ResetColor();
            }
        });
    }

    private async Task SendInitialHeartbeatAsync()
    {
        var hb = new DeviceHeartbeatRequest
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
        await SendHeartbeatAsync(hb);
    }

    public async ValueTask DisposeAsync()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        if (_hubConnection != null)
        {
            try
            {
                await _hubConnection.DisposeAsync();
            }
            catch { }
            _hubConnection = null;
        }
        _connectionLock.Dispose();
    }
}
