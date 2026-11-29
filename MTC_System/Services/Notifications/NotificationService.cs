using Microsoft.EntityFrameworkCore;
using MTC_System.Data;
using MTC_System.Models;

namespace MTC_System.Services.Notifications;

public sealed class NotificationService : INotificationService
{
    private static readonly IReadOnlyDictionary<string, (string Title, string Content)> Templates = new Dictionary<string, (string, string)>
    {
        ["NTF-01"] = ("Nguồn tin được phê duyệt", "Media file {MediaName} đã được phê duyệt bởi {ActorName}."),
        ["NTF-02"] = ("Nguồn tin cần phê duyệt", "Media file {MediaName} được tạo bởi {ActorName} cần được phê duyệt."),
        ["NTF-03"] = ("Từ chối duyệt nguồn tin", "Media file {MediaName} đã bị từ chối duyệt bởi {ActorName}. Lý do: {Reason}"),
        ["NTF-04"] = ("Chia sẻ nguồn tin", "Bạn có Media file {MediaName} được chia sẻ từ cơ sở {FacilityName}."),
        ["NTF-05"] = ("Tiếp nhận nguồn tin", "Cơ sở của bạn có media file {MediaName} được tiếp nhận bởi {ActorName}."),
        ["NTF-06"] = ("Bản tin được phê duyệt", "Bản tin {BroadcastName} đã được phê duyệt bởi {ActorName}."),
        ["NTF-07"] = ("Bản tin cần phê duyệt", "Bản tin {BroadcastName} được tạo bởi {ActorName} cần được phê duyệt."),
        ["NTF-08"] = ("Từ chối duyệt bản tin", "Bản tin {BroadcastName} đã bị từ chối duyệt bởi {ActorName}."),
        ["NTF-09"] = ("Trùng lịch phát", "Bản tin {BroadcastName} đang bị trùng lịch với bản tin {ConflictingBroadcast} của cơ sở {FacilityName}."),
        ["NTF-10"] = ("Sắp hết hạn gói cước", "Gói cước {PackageName} còn 3 ngày nữa sẽ hết hạn."),
        ["NTF-11"] = ("Sắp hết dung lượng", "Gói cước {PackageName} còn 10% dung lượng."),
        ["NTF-12"] = ("Tổ chức gia hạn gói cước", "Tổ chức {OrganizationName} đã gia hạn gói cước {PackageName}."),
        ["NTF-13"] = ("Tổ chức hết hạn gói cước", "Tổ chức {OrganizationName} đã hết hạn gói cước {PackageName}."),
        ["NTF-14"] = ("Tổ chức hết dung lượng", "Tổ chức {OrganizationName} đã hết dung lượng của gói cước {PackageName}.")
    };
    private readonly MyDbContext _db;
    private readonly IEmailService _email;
    public NotificationService(MyDbContext db, IEmailService email) { _db = db; _email = email; }

    public async Task<SystemNotification> CreateAsync(string type, string title, string content, Guid? organizationId, Guid? facilityId = null, Guid? targetUserId = null, CancellationToken cancellationToken = default)
    {
        var notification = new SystemNotification
        {
            NotificationType = type, Title = title[..Math.Min(title.Length, 255)],
            Content = content[..Math.Min(content.Length, 510)], OrganizationId = organizationId,
            FacilityId = facilityId, TargetUserId = targetUserId, DeliveryChannel = "InApp",
            IsSent = true, SentAt = DateTimeOffset.UtcNow
        };
        _db.SystemNotifications.Add(notification);
        await _db.SaveChangesAsync(cancellationToken);
        return notification;
    }

    public Task<SystemNotification> EmitAsync(string type, IReadOnlyDictionary<string, string> values, Guid? organizationId, Guid? facilityId = null, Guid? targetUserId = null, CancellationToken cancellationToken = default)
    {
        if (!Templates.TryGetValue(type, out var template)) throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown in-app notification template.");
        return CreateAsync(type, Format(template.Title, values), Format(template.Content, values), organizationId, facilityId, targetUserId, cancellationToken);
    }

    public async Task EmitToOrganizationAdminsAsync(string type, IReadOnlyDictionary<string, string> values, Guid organizationId, CancellationToken cancellationToken = default)
    {
        var ids = await (from u in _db.Users.AsNoTracking()
                         join ur in _db.UserRoles.AsNoTracking() on u.Id equals ur.UserId
                         join role in _db.Roles.AsNoTracking() on ur.RoleId equals role.Id
                         where u.OrganizationId == organizationId && u.FacilityId == null && u.IsActive && !u.IsDeleted && !ur.IsDeleted && !role.IsDeleted && role.RoleCode == "ADMINISTRATOR"
                         select u.Id).Distinct().ToListAsync(cancellationToken);
        foreach (var id in ids) await EmitAsync(type, values, organizationId, targetUserId: id, cancellationToken: cancellationToken);
    }

    public async Task EmitToSystemAdminsAsync(string type, IReadOnlyDictionary<string, string> values, Guid? organizationId = null, CancellationToken cancellationToken = default)
    {
        var ids = await (from u in _db.Users.AsNoTracking()
                         join ur in _db.UserRoles.AsNoTracking() on u.Id equals ur.UserId
                         join role in _db.Roles.AsNoTracking() on ur.RoleId equals role.Id
                         where !u.OrganizationId.HasValue && !u.FacilityId.HasValue && u.IsActive && !u.IsDeleted && !ur.IsDeleted && !role.IsDeleted && role.RoleCode == "ADMINISTRATOR"
                         select u.Id).Distinct().ToListAsync(cancellationToken);
        foreach (var id in ids) await EmitAsync(type, values, organizationId, targetUserId: id, cancellationToken: cancellationToken);
    }

    public async Task SendEmailTemplateAsync(string templateCode, Guid organizationId, IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken = default)
    {
        var recipients = await (from u in _db.Users.AsNoTracking()
                               join ur in _db.UserRoles.AsNoTracking() on u.Id equals ur.UserId
                               join role in _db.Roles.AsNoTracking() on ur.RoleId equals role.Id
                               where u.OrganizationId == organizationId && u.FacilityId == null && u.IsActive && !u.IsDeleted && !ur.IsDeleted && !role.IsDeleted && role.RoleCode == "ADMINISTRATOR"
                               orderby u.CreatedAt
                               select u.Email).Distinct().ToListAsync(cancellationToken);
        var validRecipients = recipients.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (validRecipients.Count == 0)
            throw new InvalidOperationException($"No active organization administrator email is available for organization {organizationId}.");

        foreach (var recipient in validRecipients)
            await _email.SendTemplateAsync(templateCode, recipient, values, cancellationToken);
    }

    public async Task SendSystemEmailAsync(SystemNotification notification, CancellationToken cancellationToken = default)
    {
        var organizationIds = new List<Guid>();
        if (notification.OrganizationId.HasValue) organizationIds.Add(notification.OrganizationId.Value);
        if (!string.IsNullOrWhiteSpace(notification.TargetOrganizationIds))
        {
            try { organizationIds.AddRange(System.Text.Json.JsonSerializer.Deserialize<List<Guid>>(notification.TargetOrganizationIds) ?? new()); } catch (System.Text.Json.JsonException) { }
        }
        var recipients = await (from u in _db.Users.AsNoTracking()
                                join ur in _db.UserRoles.AsNoTracking() on u.Id equals ur.UserId
                                join role in _db.Roles.AsNoTracking() on ur.RoleId equals role.Id
                                where organizationIds.Contains(u.OrganizationId ?? Guid.Empty) && u.FacilityId == null && u.IsActive && !u.IsDeleted && !ur.IsDeleted && !role.IsDeleted && role.RoleCode == "ADMINISTRATOR"
                                select u.Email).Distinct().ToListAsync(cancellationToken);
        foreach (var recipient in recipients.Where(x => !string.IsNullOrWhiteSpace(x)))
            await _email.SendAsync(recipient, notification.Title, notification.Content, cancellationToken);
    }

    private static string Format(string template, IReadOnlyDictionary<string, string> values)
    {
        foreach (var item in values) template = template.Replace("{" + item.Key + "}", item.Value ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(template, "\\{[A-Za-z]+\\}", "");
    }
}
