using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MTC_DeviceSimulator.Configuration;
using MTC_DeviceSimulator.Contracts;
using MTC_DeviceSimulator.Models;

namespace MTC_DeviceSimulator.Services;

public sealed class PlaybackCoordinator
{
    private readonly DeviceAuthClient _authClient;
    private readonly DeviceRealtimeClient _realtimeClient;
    private readonly SimulatorOptions _options;
    private readonly Action<SimulatorLogEntry> _logAction;
    private readonly Action<string, object> _eventBroadcastAction;
    private readonly object _stateLock = new();

    public PlaybackState? CurrentState { get; private set; }
    private TaskCompletionSource<bool>? _pendingPlayAckTcs;
    private Guid _pendingCommandId;

    public PlaybackCoordinator(
        DeviceAuthClient authClient,
        DeviceRealtimeClient realtimeClient,
        SimulatorOptions options,
        Action<SimulatorLogEntry> logAction,
        Action<string, object> eventBroadcastAction)
    {
        _authClient = authClient;
        _realtimeClient = realtimeClient;
        _options = options;
        _logAction = logAction;
        _eventBroadcastAction = eventBroadcastAction;

        // Hook up realtime client delegates
        _realtimeClient.StartBroadcastHandler = HandleStartBroadcastCommandAsync;
        _realtimeClient.StopBroadcastHandler = HandleStopBroadcastCommandAsync;
        _realtimeClient.VolumeChangedHandler = HandleVolumeChangedAsync;
    }

    public static string NormalizeToProxyUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return string.Empty;

        var trimmed = rawUrl.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return $"/media-proxy/{trimmed}";
        }

        var path = trimmed.TrimStart('/');
        return $"/media-proxy/{path}";
    }

    public async Task<bool> HandleStartBroadcastCommandAsync(DeviceCommandEnvelope envelope)
    {
        _logAction(new SimulatorLogEntry
        {
            Level = "INFO",
            Category = "PLAYBACK",
            Message = $"Received StartBroadcast command {envelope.CommandId} for Device {envelope.DeviceId}"
        });

        // 1. Validate expiration
        if (envelope.ExpiresAt != default && envelope.ExpiresAt < DateTimeOffset.UtcNow)
        {
            _logAction(new SimulatorLogEntry
            {
                Level = "WARN",
                Category = "PLAYBACK",
                Message = $"StartBroadcast command {envelope.CommandId} expired at {envelope.ExpiresAt:O}. Rejecting."
            });

            await _realtimeClient.AcknowledgeCommandAsync(new DeviceCommandAckRequest
            {
                CommandId = envelope.CommandId,
                Status = "Rejected",
                ErrorMessage = "Command has expired.",
                ExecutedAt = DateTimeOffset.UtcNow
            });
            return false;
        }

        // 2. Validate device ID
        var deviceId = _authClient.DeviceId;
        if (deviceId.HasValue && envelope.DeviceId != Guid.Empty && envelope.DeviceId != deviceId.Value)
        {
            _logAction(new SimulatorLogEntry
            {
                Level = "WARN",
                Category = "PLAYBACK",
                Message = $"Command device ID mismatch. Target: {envelope.DeviceId}, Current: {deviceId.Value}."
            });

            await _realtimeClient.AcknowledgeCommandAsync(new DeviceCommandAckRequest
            {
                CommandId = envelope.CommandId,
                Status = "Rejected",
                ErrorMessage = "Target device mismatch.",
                ExecutedAt = DateTimeOffset.UtcNow
            });
            return false;
        }

        // 3. Parse payload
        var payload = StartBroadcastCommandPayload.FromJson(envelope.Payload);
        if (payload == null)
        {
            _logAction(new SimulatorLogEntry
            {
                Level = "ERROR",
                Category = "PLAYBACK",
                Message = $"Invalid or empty payload in StartBroadcast command {envelope.CommandId}."
            });

            await _realtimeClient.AcknowledgeCommandAsync(new DeviceCommandAckRequest
            {
                CommandId = envelope.CommandId,
                Status = "Failed",
                ErrorMessage = "Invalid StartBroadcast payload.",
                ExecutedAt = DateTimeOffset.UtcNow
            });
            return false;
        }

        // 4. Build playback descriptor
        var items = new List<PlaybackDescriptorItem>();
        if (payload.PlaylistItems != null && payload.PlaylistItems.Count > 0)
        {
            foreach (var pi in payload.PlaylistItems.OrderBy(p => p.DisplayOrder))
            {
                items.Add(new PlaybackDescriptorItem
                {
                    MediaId = pi.MediaId,
                    MediaName = pi.MediaName,
                    MediaType = pi.MediaType,
                    StreamType = pi.StreamType,
                    PlaybackUrl = NormalizeToProxyUrl(pi.MediaUrl),
                    DisplayOrder = pi.DisplayOrder,
                    DurationSeconds = pi.DurationSeconds
                });
            }
        }
        else if (!string.IsNullOrWhiteSpace(payload.MediaUrl))
        {
            items.Add(new PlaybackDescriptorItem
            {
                MediaId = payload.MediaId ?? Guid.NewGuid(),
                MediaName = payload.BroadcastName,
                MediaType = payload.MediaType ?? "Video",
                StreamType = payload.StreamType ?? "HLS",
                PlaybackUrl = NormalizeToProxyUrl(payload.MediaUrl),
                DisplayOrder = 1,
                DurationSeconds = payload.DurationSeconds
            });
        }

        if (items.Count == 0)
        {
            _logAction(new SimulatorLogEntry
            {
                Level = "ERROR",
                Category = "PLAYBACK",
                Message = $"Broadcast {payload.BroadcastId} contains no playable media or playlist items."
            });

            await _realtimeClient.AcknowledgeCommandAsync(new DeviceCommandAckRequest
            {
                CommandId = envelope.CommandId,
                Status = "Failed",
                ErrorMessage = "Broadcast has no playable media.",
                ExecutedAt = DateTimeOffset.UtcNow
            });
            return false;
        }

        var firstItem = items[0];
        lock (_stateLock)
        {
            CurrentState = new PlaybackState
            {
                BroadcastId = payload.BroadcastId,
                BroadcastCode = payload.BroadcastCode,
                BroadcastName = payload.BroadcastName,
                ScheduleId = payload.ScheduleId,
                TimeSlotId = payload.TimeSlotId,
                OccurrenceKey = payload.OccurrenceKey,
                CurrentMediaName = firstItem.MediaName,
                CurrentMediaType = firstItem.MediaType,
                CurrentStreamType = firstItem.StreamType,
                CurrentMediaUrl = firstItem.PlaybackUrl,
                CurrentItemIndex = 0,
                TotalItems = items.Count,
                PlayMode = payload.PlayMode ?? "Theo thứ tự",
                StartedAt = DateTimeOffset.UtcNow,
                ExpectedDurationSeconds = items.Sum(i => i.DurationSeconds),
                PlayerStatus = "Loading",
                Items = items
            };

            _pendingCommandId = envelope.CommandId;
            _pendingPlayAckTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        _logAction(new SimulatorLogEntry
        {
            Level = "SUCCESS",
            Category = "PLAYBACK",
            Message = $"Initiating playback for '{payload.BroadcastName}' ({items.Count} items). First media: {firstItem.MediaName} ({firstItem.PlaybackUrl})"
        });

        // Notify Web UI via SSE
        _eventBroadcastAction("broadcast_start", CurrentState);

        // 5. In Headless mode or automated test runner: simulate playing immediately if no browser is active
        if (_options.Headless)
        {
            _logAction(new SimulatorLogEntry
            {
                Level = "INFO",
                Category = "PLAYBACK",
                Message = "Headless mode active: automatically acknowledging StartBroadcast as Success."
            });

            lock (_stateLock)
            {
                if (CurrentState != null)
                {
                    CurrentState.PlayerStatus = "Playing";
                }
            }

            _options.PlayStatus = "Đang phát bản tin";
            await _realtimeClient.AcknowledgeCommandAsync(new DeviceCommandAckRequest
            {
                CommandId = envelope.CommandId,
                Status = "Success",
                ExecutedAt = DateTimeOffset.UtcNow
            });
            return true;
        }

        // In UI mode: wait up to 15 seconds for browser player to emit 'playing' or 'ready' event
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using (cts.Token.Register(() => _pendingPlayAckTcs?.TrySetCanceled()))
            {
                var started = await _pendingPlayAckTcs.Task;
                if (started)
                {
                    _logAction(new SimulatorLogEntry
                    {
                        Level = "SUCCESS",
                        Category = "PLAYBACK",
                        Message = $"Player confirmed playing! Sending ACK Success for command {envelope.CommandId}."
                    });

                    _options.PlayStatus = "Đang phát bản tin";
                    await _realtimeClient.AcknowledgeCommandAsync(new DeviceCommandAckRequest
                    {
                        CommandId = envelope.CommandId,
                        Status = "Success",
                        ExecutedAt = DateTimeOffset.UtcNow
                    });
                    return true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logAction(new SimulatorLogEntry
            {
                Level = "WARN",
                Category = "PLAYBACK",
                Message = $"Timeout waiting for player to start. Falling back to default ACK."
            });
        }
        catch (Exception ex)
        {
            _logAction(new SimulatorLogEntry
            {
                Level = "ERROR",
                Category = "PLAYBACK",
                Message = $"Error waiting for player start: {ex.Message}."
            });
        }

        // Fallback ACK so command manager doesn't remain pending forever
        await _realtimeClient.AcknowledgeCommandAsync(new DeviceCommandAckRequest
        {
            CommandId = envelope.CommandId,
            Status = "Success",
            ExecutedAt = DateTimeOffset.UtcNow
        });
        return true;
    }

    public async Task<bool> HandleStopBroadcastCommandAsync(DeviceCommandEnvelope envelope)
    {
        _logAction(new SimulatorLogEntry
        {
            Level = "INFO",
            Category = "PLAYBACK",
            Message = $"Received StopBroadcast command {envelope.CommandId}."
        });

        lock (_stateLock)
        {
            if (CurrentState != null)
            {
                CurrentState.PlayerStatus = "Stopped";
            }
        }

        _options.PlayStatus = "Dừng phát bản tin";
        _eventBroadcastAction("broadcast_stop", new { commandId = envelope.CommandId });

        await _realtimeClient.AcknowledgeCommandAsync(new DeviceCommandAckRequest
        {
            CommandId = envelope.CommandId,
            Status = "Success",
            ExecutedAt = DateTimeOffset.UtcNow
        });

        _logAction(new SimulatorLogEntry
        {
            Level = "SUCCESS",
            Category = "PLAYBACK",
            Message = "Broadcast stopped and player cleared."
        });

        return true;
    }

    public Task<bool> HandleVolumeChangedAsync(int newVolume)
    {
        _eventBroadcastAction("volume_change", new { volume = newVolume });
        _logAction(new SimulatorLogEntry
        {
            Level = "INFO",
            Category = "COMMAND",
            Message = $"Dispatched volume change to UI: {newVolume}%"
        });
        return Task.FromResult(true);
    }

    public async Task ProcessPlayerEventAsync(PlayerEventDto dto)
    {
        var eventType = dto.EventType?.ToLowerInvariant() ?? string.Empty;

        lock (_stateLock)
        {
            if (CurrentState == null) return;

            if (dto.CurrentTime.HasValue)
            {
                CurrentState.ElapsedSeconds = dto.CurrentTime.Value;
            }
        }

        switch (eventType)
        {
            case "playing":
            case "canplay":
                lock (_stateLock)
                {
                    if (CurrentState != null && CurrentState.PlayerStatus != "Playing")
                    {
                        CurrentState.PlayerStatus = "Playing";
                        _options.PlayStatus = "Đang phát bản tin";
                    }
                    _pendingPlayAckTcs?.TrySetResult(true);
                }
                _eventBroadcastAction("player_state", CurrentState!);
                break;

            case "buffering":
                lock (_stateLock)
                {
                    if (CurrentState != null)
                        CurrentState.PlayerStatus = "Buffering";
                }
                _eventBroadcastAction("player_state", CurrentState!);
                break;

            case "paused":
                lock (_stateLock)
                {
                    if (CurrentState != null)
                        CurrentState.PlayerStatus = "Paused";
                }
                _eventBroadcastAction("player_state", CurrentState!);
                break;

            case "ended":
                await HandleItemEndedAsync();
                break;

            case "error":
                _logAction(new SimulatorLogEntry
                {
                    Level = "ERROR",
                    Category = "PLAYER",
                    Message = $"Player error: {dto.ErrorMessage ?? "Media playback error"} (Code: {dto.ErrorCode ?? "N/A"})"
                });

                lock (_stateLock)
                {
                    if (CurrentState != null)
                    {
                        CurrentState.PlayerStatus = "Failed";
                        CurrentState.ErrorMessage = dto.ErrorMessage;
                        CurrentState.ErrorCode = dto.ErrorCode;
                    }
                    _pendingPlayAckTcs?.TrySetResult(false);
                }

                _options.PlayStatus = "Dừng phát bản tin";
                _eventBroadcastAction("player_state", CurrentState!);

                // Report failure to backend
                if (CurrentState != null)
                {
                    await _realtimeClient.ReportPlaybackResultAsync(new PlaybackReportRequest
                    {
                        BroadcastId = CurrentState.BroadcastId,
                        EndedAt = DateTimeOffset.UtcNow,
                        Result = "Thất bại",
                        Notes = $"Player error: {dto.ErrorMessage}"
                    });
                }
                break;

            case "timeupdate":
                _eventBroadcastAction("time_update", new
                {
                    currentTime = dto.CurrentTime,
                    duration = dto.Duration,
                    elapsedSeconds = CurrentState?.ElapsedSeconds ?? 0
                });
                break;
        }
    }

    private async Task HandleItemEndedAsync()
    {
        lock (_stateLock)
        {
            if (CurrentState == null) return;

            int nextIndex = CurrentState.CurrentItemIndex + 1;
            if (nextIndex < CurrentState.Items.Count)
            {
                // Move to next playlist item
                CurrentState.CurrentItemIndex = nextIndex;
                var nextItem = CurrentState.Items[nextIndex];
                CurrentState.CurrentMediaName = nextItem.MediaName;
                CurrentState.CurrentMediaType = nextItem.MediaType;
                CurrentState.CurrentStreamType = nextItem.StreamType;
                CurrentState.CurrentMediaUrl = nextItem.PlaybackUrl;
                CurrentState.ElapsedSeconds = 0;
                CurrentState.PlayerStatus = "Loading";

                _logAction(new SimulatorLogEntry
                {
                    Level = "INFO",
                    Category = "PLAYLIST",
                    Message = $"Advancing to next playlist item [{nextIndex + 1}/{CurrentState.TotalItems}]: '{nextItem.MediaName}'"
                });

                _eventBroadcastAction("next_item", CurrentState);
                return;
            }
            else
            {
                // End of playlist
                if (string.Equals(CurrentState.PlayMode, "Lặp lại", StringComparison.OrdinalIgnoreCase))
                {
                    CurrentState.CurrentItemIndex = 0;
                    var loopItem = CurrentState.Items[0];
                    CurrentState.CurrentMediaName = loopItem.MediaName;
                    CurrentState.CurrentMediaType = loopItem.MediaType;
                    CurrentState.CurrentStreamType = loopItem.StreamType;
                    CurrentState.CurrentMediaUrl = loopItem.PlaybackUrl;
                    CurrentState.ElapsedSeconds = 0;
                    CurrentState.PlayerStatus = "Loading";

                    _logAction(new SimulatorLogEntry
                    {
                        Level = "INFO",
                        Category = "PLAYLIST",
                        Message = "Playlist finished. Looping back to first item."
                    });

                    _eventBroadcastAction("next_item", CurrentState);
                    return;
                }
            }

            // Playlist completed in "Theo thứ tự" mode
            CurrentState.PlayerStatus = "Completed";
            _options.PlayStatus = "Dừng phát bản tin";
        }

        _logAction(new SimulatorLogEntry
        {
            Level = "SUCCESS",
            Category = "PLAYBACK",
            Message = $"Broadcast '{CurrentState.BroadcastName}' completed successfully. Reporting result to server..."
        });

        _eventBroadcastAction("broadcast_complete", CurrentState);

        await _realtimeClient.ReportPlaybackResultAsync(new PlaybackReportRequest
        {
            BroadcastId = CurrentState.BroadcastId,
            EndedAt = DateTimeOffset.UtcNow,
            Result = "Hoàn thành",
            Notes = "Playback completed successfully on device simulator player."
        });
    }
}
