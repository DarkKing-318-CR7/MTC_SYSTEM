using MTC_System.Data;
using MTC_System.Models;

namespace MTC_System.Services;

internal static class BroadcastNotifications
{
    internal static void Add(MyDbContext context, Broadcast broadcast, Guid recipient, string type, string title, string content)
    {
        var now = DateTimeOffset.UtcNow;
        context.SystemNotifications.Add(new SystemNotification
        {
            OrganizationId = broadcast.OrganizationId,
            FacilityId = broadcast.FacilityId,
            BroadcastId = broadcast.Id,
            TargetUserId = recipient,
            NotificationType = type,
            Title = title,
            Content = content,
            IsSent = true,
            SentAt = now,
            CreatedAt = now
        });
    }
}
