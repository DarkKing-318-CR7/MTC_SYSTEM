using Microsoft.EntityFrameworkCore;
using MTC_System.Data;
using MTC_System.Models;

namespace MTC_System.Services.Notifications;

/// <summary>Delivers due scheduled InApp notifications shortly after their scheduled time.</summary>
public sealed class ScheduledInAppNotificationWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ScheduledInAppNotificationWorker> _logger;

    public ScheduledInAppNotificationWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<ScheduledInAppNotificationWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await DispatchDueNotificationsAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Scheduled InApp notification dispatch failed.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping.
        }
    }

    private async Task DispatchDueNotificationsAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyDbContext>();
        var due = await db.SystemNotifications
            .Where(n => !n.IsDeleted && !n.IsSent && n.DeliveryChannel == "InApp"
                && (!n.ScheduledAt.HasValue || n.ScheduledAt <= DateTimeOffset.UtcNow))
            .OrderBy(n => n.CreatedAt)
            .Take(100)
            .ToListAsync(cancellationToken);

        foreach (var item in due)
        {
            try
            {
                var recipients = new List<Guid>();
                var deliveredUserIds = new HashSet<Guid>();
                if (item.OrganizationId.HasValue) recipients.Add(item.OrganizationId.Value);
                if (!string.IsNullOrWhiteSpace(item.TargetOrganizationIds))
                {
                    try
                    {
                        recipients.AddRange(System.Text.Json.JsonSerializer.Deserialize<List<Guid>>(item.TargetOrganizationIds) ?? new());
                    }
                    catch (System.Text.Json.JsonException ex)
                    {
                        throw new InvalidOperationException("Invalid target organization list in scheduled notification.", ex);
                    }
                }

                foreach (var organizationId in recipients.Distinct())
                {
                    var adminIds = await (from user in db.Users
                                          join userRole in db.UserRoles on user.Id equals userRole.UserId
                                          join role in db.Roles on userRole.RoleId equals role.Id
                                          where user.OrganizationId == organizationId && user.FacilityId == null
                                              && user.IsActive && !user.IsDeleted && !userRole.IsDeleted
                                              && !role.IsDeleted && role.RoleCode == "ADMINISTRATOR"
                                          select user.Id).Distinct().ToListAsync(cancellationToken);

                    foreach (var adminId in adminIds)
                    {
                        if (!deliveredUserIds.Add(adminId)) continue;

                        db.SystemNotifications.Add(new SystemNotification
                        {
                            OrganizationId = organizationId,
                            TargetUserId = adminId,
                            Title = item.Title,
                            Content = item.Content,
                            NotificationType = item.NotificationType,
                            DeliveryChannel = "InApp",
                            IsSent = true,
                            ScheduledAt = item.ScheduledAt,
                            SentAt = DateTimeOffset.UtcNow
                        });
                    }
                }

                if (deliveredUserIds.Count == 0)
                    throw new InvalidOperationException("Không tìm thấy admin tổ chức đang hoạt động để nhận thông báo InApp.");

                item.IsSent = true;
                item.SentAt = DateTimeOffset.UtcNow;
                item.DeliveryError = null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                item.DeliveryError = ex.Message.Length > 1000 ? ex.Message[..1000] : ex.Message;
                _logger.LogError(ex, "Unable to deliver scheduled InApp notification {NotificationId}.", item.Id);
            }
        }

        if (due.Count > 0)
            await db.SaveChangesAsync(cancellationToken);
    }
}
