using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MTC_DeviceSimulator.Configuration;
using MTC_DeviceSimulator.Endpoints;
using MTC_DeviceSimulator.Services;

namespace MTC_DeviceSimulator;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        Console.WriteLine("================================================================================");
        Console.WriteLine("            MTC SYSTEM - DEV4 HARDWARE DEVICE SIMULATOR & UI                    ");
        Console.WriteLine("================================================================================");

        var options = SimulatorOptions.FromArgsAndEnvironment(args);

        Console.WriteLine($"Backend Base URL:    {options.BaseUrl}");
        Console.WriteLine($"Device Code:         {(string.IsNullOrWhiteSpace(options.DeviceCode) ? "(Unconfigured - use UI)" : options.DeviceCode)}");
        Console.WriteLine($"Heartbeat Interval:  {options.HeartbeatSeconds}s");
        Console.WriteLine($"Initial Volume:      {options.Volume}%");
        Console.WriteLine($"GPS Location:        {options.Latitude}, {options.Longitude}");
        Console.WriteLine($"IP Address:          {options.IpAddress}");
        Console.WriteLine($"Headless Mode:       {options.Headless}");
        Console.WriteLine($"UI Enabled:          {options.UiEnabled}");
        if (options.UiEnabled)
        {
            Console.WriteLine($"UI URL:              {options.UiUrl}");
        }
        Console.WriteLine("--------------------------------------------------------------------------------");

        // 1. If configured strictly for Headless Console mode without Web UI
        if (options.Headless || !options.UiEnabled)
        {
            return await RunHeadlessConsoleAsync(options);
        }

        // 2. Web UI Host with ASP.NET Core Minimal APIs & Media Proxy
        return await RunWebUiHostAsync(options, args);
    }

    public static async Task<int> RunWebUiHostAsync(SimulatorOptions options, string[] args)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            WebRootPath = "wwwroot"
        });

        // Ensure Kestrel binds strictly to the configured loopback address
        builder.WebHost.UseUrls(options.UiUrl);
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        // Register Simulator Singletons
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(sp => new HttpClient { BaseAddress = new Uri(options.BaseUrl) });
        builder.Services.AddSingleton<DeviceAuthClient>();
        builder.Services.AddSingleton<DeviceRealtimeClient>();
        builder.Services.AddSingleton<HeartbeatService>();
        builder.Services.AddSingleton<ProtectedMediaProxy>();
        builder.Services.AddSingleton<SimulatorEventStream>();
        builder.Services.AddSingleton<SimulatorCoordinator>();

        var app = builder.Build();

        app.UseDefaultFiles();
        app.UseStaticFiles();

        app.MapSimulatorEndpoints();

        var coordinator = app.Services.GetRequiredService<SimulatorCoordinator>();

        // Auto-connect if initial credentials are provided via CLI or Environment
        bool hasInitialCredentials = !string.IsNullOrWhiteSpace(options.DeviceCode) &&
            (!string.IsNullOrWhiteSpace(options.AccessToken) ||
             !string.IsNullOrWhiteSpace(options.Otp) ||
             !string.IsNullOrWhiteSpace(options.QrToken) ||
             !string.IsNullOrWhiteSpace(options.RefreshToken));

        if (hasInitialCredentials)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(500);
                coordinator.AddLog(new Models.SimulatorLogEntry
                {
                    Level = "INFO",
                    Category = "STARTUP",
                    Message = $"Auto-authenticating device '{options.DeviceCode}' from configuration..."
                });

                var authClient = app.Services.GetRequiredService<DeviceAuthClient>();
                var authenticated = await authClient.EnsureAuthenticatedAsync();
                if (authenticated)
                {
                    await coordinator.ConnectAsync();
                }
            });
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\n[WEB UI READY] Device Simulator UI is listening at: {options.UiUrl}");
        Console.WriteLine($"Open in your browser: {options.UiUrl}\n");
        Console.ResetColor();

        try
        {
            await app.RunAsync();
            return 0;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[FATAL] Web UI host failed: {ex.Message}");
            Console.ResetColor();
            return 1;
        }
    }

    private static async Task<int> RunHeadlessConsoleAsync(SimulatorOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.DeviceCode))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("[ERROR] Missing required device code in headless mode.");
            Console.ResetColor();
            return 1;
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (sender, eventArgs) =>
        {
            Console.WriteLine("\n[SHUTDOWN] Cancellation requested (Ctrl+C). Stopping simulator...");
            eventArgs.Cancel = true;
            cts.Cancel();
        };

        using var httpClient = new HttpClient { BaseAddress = new Uri(options.BaseUrl) };
        var authClient = new DeviceAuthClient(httpClient, options);

        var authenticated = await authClient.EnsureAuthenticatedAsync(cts.Token);
        if (!authenticated)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("[FATAL] Authentication failed. Exiting.");
            Console.ResetColor();
            return 1;
        }

        await using var realtimeClient = new DeviceRealtimeClient(authClient, options);
        await realtimeClient.StartAsync(cts.Token);

        var heartbeatService = new HeartbeatService(realtimeClient, options);
        var heartbeatTask = heartbeatService.RunAsync(cts.Token);

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n[RUNNING] Headless simulator is active. Press Ctrl+C to terminate.\n");
        Console.ResetColor();

        try
        {
            await heartbeatTask;
        }
        catch (OperationCanceledException) { }

        try
        {
            using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await realtimeClient.StopAsync(shutdownCts.Token);
        }
        catch { }

        Console.WriteLine("[EXIT] Headless simulator stopped cleanly.");
        return 0;
    }
}
