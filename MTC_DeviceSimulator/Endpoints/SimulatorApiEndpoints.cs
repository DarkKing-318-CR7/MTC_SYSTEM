using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MTC_DeviceSimulator.Models;
using MTC_DeviceSimulator.Services;

namespace MTC_DeviceSimulator.Endpoints;

public static class SimulatorApiEndpoints
{
    public static void MapSimulatorEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/simulator");

        // GET /api/simulator/state - Safe state without tokens
        group.MapGet("/state", (SimulatorCoordinator coordinator) =>
        {
            return Results.Ok(coordinator.GetStateDto());
        });

        // GET /api/simulator/logs
        group.MapGet("/logs", ([FromQuery] int? count, SimulatorCoordinator coordinator) =>
        {
            return Results.Ok(coordinator.GetLogs(count ?? 100));
        });

        // POST /api/simulator/logs/clear
        group.MapPost("/logs/clear", (SimulatorCoordinator coordinator) =>
        {
            coordinator.ClearLogs();
            return Results.Ok(new { success = true });
        });

        // POST /api/simulator/activate
        group.MapPost("/activate", async ([FromBody] ActivateRequestDto dto, SimulatorCoordinator coordinator, CancellationToken ct) =>
        {
            if (!coordinator.ValidateNonce(dto.SessionNonce))
            {
                return Results.BadRequest(new { success = false, message = "Invalid session nonce." });
            }

            if (string.IsNullOrWhiteSpace(dto.DeviceCode))
            {
                return Results.BadRequest(new { success = false, message = "Device code is required." });
            }

            if (!string.IsNullOrWhiteSpace(dto.Otp) && !string.IsNullOrWhiteSpace(dto.QrToken))
            {
                return Results.BadRequest(new { success = false, message = "Cannot specify both OTP and QR Token." });
            }

            var success = await coordinator.ActivateAsync(dto, ct);
            return success
                ? Results.Ok(new { success = true, state = coordinator.GetStateDto() })
                : Results.BadRequest(new { success = false, message = "Activation failed. Please check credentials." });
        });

        // POST /api/simulator/connect
        group.MapPost("/connect", async ([FromBody] NonceRequestDto? dto, SimulatorCoordinator coordinator, CancellationToken ct) =>
        {
            if (!coordinator.ValidateNonce(dto?.SessionNonce))
                return Results.BadRequest(new { success = false, message = "Invalid session nonce." });

            var success = await coordinator.ConnectAsync(ct);
            return Results.Ok(new { success, state = coordinator.GetStateDto() });
        });

        // POST /api/simulator/disconnect
        group.MapPost("/disconnect", async ([FromBody] NonceRequestDto? dto, SimulatorCoordinator coordinator, CancellationToken ct) =>
        {
            if (!coordinator.ValidateNonce(dto?.SessionNonce))
                return Results.BadRequest(new { success = false, message = "Invalid session nonce." });

            await coordinator.DisconnectAsync(ct);
            return Results.Ok(new { success = true, state = coordinator.GetStateDto() });
        });

        // POST /api/simulator/test/invalidate-token
        group.MapPost("/test/invalidate-token", (SimulatorCoordinator coordinator) =>
        {
            coordinator.AuthClient.InvalidateAccessTokenForTesting();
            return Results.Ok(new { success = true });
        });

        // POST /api/simulator/reconnect
        group.MapPost("/reconnect", async ([FromBody] NonceRequestDto? dto, SimulatorCoordinator coordinator, CancellationToken ct) =>
        {
            if (!coordinator.ValidateNonce(dto?.SessionNonce))
                return Results.BadRequest(new { success = false, message = "Invalid session nonce." });

            var success = await coordinator.ReconnectAsync(ct);
            return Results.Ok(new { success, state = coordinator.GetStateDto() });
        });

        // POST /api/simulator/telemetry
        group.MapPost("/telemetry", async ([FromBody] TelemetryUpdateRequestDto dto, SimulatorCoordinator coordinator, CancellationToken ct) =>
        {
            if (!coordinator.ValidateNonce(dto.SessionNonce))
                return Results.BadRequest(new { success = false, message = "Invalid session nonce." });

            await coordinator.UpdateTelemetryAsync(dto, ct);
            return Results.Ok(new { success = true, state = coordinator.GetStateDto() });
        });

        // POST /api/simulator/session/clear
        group.MapPost("/session/clear", async ([FromBody] NonceRequestDto? dto, SimulatorCoordinator coordinator, CancellationToken ct) =>
        {
            if (!coordinator.ValidateNonce(dto?.SessionNonce))
                return Results.BadRequest(new { success = false, message = "Invalid session nonce." });

            await coordinator.ClearSessionAsync(ct);
            return Results.Ok(new { success = true, state = coordinator.GetStateDto() });
        });

        // POST /api/simulator/player/event
        group.MapPost("/player/event", async ([FromBody] PlayerEventDto dto, SimulatorCoordinator coordinator) =>
        {
            if (!coordinator.ValidateNonce(dto.SessionNonce))
                return Results.BadRequest(new { success = false, message = "Invalid session nonce." });

            await coordinator.PlaybackCoordinator.ProcessPlayerEventAsync(dto);
            return Results.Ok(new { success = true });
        });

        // POST /api/simulator/player/stop
        group.MapPost("/player/stop", async ([FromBody] NonceRequestDto? dto, SimulatorCoordinator coordinator) =>
        {
            if (!coordinator.ValidateNonce(dto?.SessionNonce))
                return Results.BadRequest(new { success = false, message = "Invalid session nonce." });

            await coordinator.PlaybackCoordinator.HandleStopBroadcastCommandAsync(new Contracts.DeviceCommandEnvelope
            {
                CommandId = Guid.NewGuid(),
                DeviceId = coordinator.AuthClient.DeviceId ?? Guid.Empty,
                Type = "StopBroadcast",
                IssuedAt = DateTimeOffset.UtcNow
            });

            return Results.Ok(new { success = true, state = coordinator.GetStateDto() });
        });

        // GET /api/simulator/events - Server-Sent Events (SSE)
        group.MapGet("/events", async (HttpContext context, SimulatorCoordinator coordinator, CancellationToken ct) =>
        {
            context.Response.Headers.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers["Connection"] = "keep-alive";

            var clientId = Guid.NewGuid();
            coordinator.EventStream.AddClient(clientId, context.Response);

            try
            {
                // Send initial state upon connect
                await coordinator.EventStream.BroadcastAsync("state_update", coordinator.GetStateDto(), ct);

                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(15000, ct);
                    // Send keepalive ping
                    await context.Response.WriteAsync(": keepalive\n\n", ct);
                    await context.Response.Body.FlushAsync(ct);
                }
            }
            finally
            {
                coordinator.EventStream.RemoveClient(clientId);
            }
        });

        // GET /media-proxy/{**backendPath} - Protected media proxy
        app.MapGet("/media-proxy/{**backendPath}", async (HttpContext context, string backendPath, ProtectedMediaProxy proxy, CancellationToken ct) =>
        {
            await proxy.HandleProxyRequestAsync(context, backendPath, ct);
        });
    }
}

public sealed class NonceRequestDto
{
    public string? SessionNonce { get; set; }
}
