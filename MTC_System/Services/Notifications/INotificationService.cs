using MTC_System.Models;

namespace MTC_System.Services.Notifications;

public interface INotificationService
{
    Task<SystemNotification> CreateAsync(string type, string title, string content, Guid? organizationId, Guid? facilityId = null, Guid? targetUserId = null, CancellationToken cancellationToken = default);
    Task<SystemNotification> EmitAsync(string type, IReadOnlyDictionary<string, string> values, Guid? organizationId, Guid? facilityId = null, Guid? targetUserId = null, CancellationToken cancellationToken = default);
    Task EmitToOrganizationAdminsAsync(string type, IReadOnlyDictionary<string, string> values, Guid organizationId, CancellationToken cancellationToken = default);
    Task EmitToSystemAdminsAsync(string type, IReadOnlyDictionary<string, string> values, Guid? organizationId = null, CancellationToken cancellationToken = default);
    Task SendEmailTemplateAsync(string templateCode, Guid organizationId, IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken = default);
    Task SendSystemEmailAsync(MTC_System.Models.SystemNotification notification, CancellationToken cancellationToken = default);
}
