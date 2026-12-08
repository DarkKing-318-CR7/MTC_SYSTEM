using Microsoft.EntityFrameworkCore;
using MTC_System.Data;

namespace MTC_System.Services.Notifications;

/// <summary>Checks scheduled system emails every 30 seconds and sends those that are due.</summary>
public sealed class ScheduledEmailWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ScheduledEmailWorker> _logger;

    public ScheduledEmailWorker(IServiceScopeFactory scopeFactory, ILogger<ScheduledEmailWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("ScheduledEmailWorker has started.");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await SendMailViaScheduleAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error processing scheduled emails.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping.
        }
    }

    private async Task SendMailViaScheduleAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyDbContext>();
        var notificationService = scope.ServiceProvider.GetRequiredService<INotificationService>();
        var now = DateTimeOffset.UtcNow;

        var pendingEmails = await db.SystemNotifications
            .Where(notification => !notification.IsDeleted
                && !notification.IsSent
                && notification.DeliveryError == null
                && notification.DeliveryChannel == "Email"
                && (!notification.ScheduledAt.HasValue || notification.ScheduledAt <= now))
            .OrderBy(notification => notification.CreatedAt)
            .Take(100)
            .ToListAsync(cancellationToken);

        foreach (var notification in pendingEmails)
        {
            try
            {
                await notificationService.SendSystemEmailAsync(notification, cancellationToken);
                notification.IsSent = true;
                notification.SentAt = DateTimeOffset.UtcNow;
                notification.DeliveryError = null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                notification.DeliveryError = ex.Message.Length > 1000 ? ex.Message[..1000] : ex.Message;
                _logger.LogError(ex, "Unable to deliver scheduled email {NotificationId}.", notification.Id);
            }
        }

        if (pendingEmails.Count > 0)
            await db.SaveChangesAsync(cancellationToken);
    }
}
