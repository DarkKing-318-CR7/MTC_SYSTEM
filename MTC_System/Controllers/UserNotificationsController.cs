using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MTC_System.Common;
using MTC_System.Data;
using MTC_System.Models;

namespace MTC_System.Controllers;

[ApiController, Authorize, Route("api/notifications")]
public sealed class UserNotificationsController : ControllerBase
{
    private readonly MyDbContext _db;
    public UserNotificationsController(MyDbContext db) => _db = db;

    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] bool unreadOnly = false, CancellationToken ct = default)
    {
        if (!TryUserScope(out var userId, out var organizationId, out var facilityId)) return Forbid();
        var query = _db.SystemNotifications.AsNoTracking().Where(n => !n.IsDeleted && n.IsSent && n.DeliveryChannel == "InApp");
        query = organizationId.HasValue
            ? query.Where(n => n.OrganizationId == organizationId &&
                (n.TargetUserId == userId ||
                 (!n.TargetUserId.HasValue && (!n.FacilityId.HasValue || n.FacilityId == facilityId))))
            : query.Where(n => n.TargetUserId == userId);
        var items = await query.OrderByDescending(n => n.SentAt ?? n.CreatedAt).ToListAsync(ct);
        var ids = items.Select(n => n.Id).ToList();
        var readIds = await _db.SystemNotificationReads.Where(r => r.UserId == userId && ids.Contains(r.NotificationId) && !r.IsDeleted)
            .Select(r => r.NotificationId).ToListAsync(ct);
        var readIdSet = readIds.ToHashSet();
        var result = items.Where(n => !unreadOnly || !readIds.Contains(n.Id)).Select(n => new
        {
            n.Id, n.Title, n.Content, n.NotificationType, n.OrganizationId, n.FacilityId,
            SentAt = n.SentAt ?? n.CreatedAt, IsRead = readIdSet.Contains(n.Id)
        }).ToList();
        return Ok(ApiResponse<object>.Ok(result));
    }

    [HttpPost("{id:guid}/read")]
    public async Task<IActionResult> MarkRead(Guid id, CancellationToken ct)
    {
        if (!TryUserScope(out var userId, out var organizationId, out var facilityId)) return Forbid();
        var scoped = _db.SystemNotifications.Where(n => n.Id == id && !n.IsDeleted && n.IsSent && n.DeliveryChannel == "InApp");
        scoped = organizationId.HasValue
            ? scoped.Where(n => n.OrganizationId == organizationId &&
                (n.TargetUserId == userId ||
                 (!n.TargetUserId.HasValue && (!n.FacilityId.HasValue || n.FacilityId == facilityId)))
                )
            : scoped.Where(n => n.TargetUserId == userId);
        var exists = await scoped.AnyAsync(ct);
        if (!exists) return NotFound(ApiResponse<bool>.Fail("Không tìm thấy thông báo."));
        if (!await _db.SystemNotificationReads.AnyAsync(r => r.NotificationId == id && r.UserId == userId && !r.IsDeleted, ct))
        {
            _db.SystemNotificationReads.Add(new SystemNotificationRead { NotificationId = id, UserId = userId });
            await _db.SaveChangesAsync(ct);
        }
        return Ok(ApiResponse<bool>.Ok(true, "Đã đánh dấu đã đọc."));
    }

    private bool TryUserScope(out Guid userId, out Guid? organizationId, out Guid? facilityId)
    {
        facilityId = null;
        organizationId = null;
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out userId)) return false;
        var organizationClaim = User.FindFirstValue("organizationId");
        if (string.IsNullOrWhiteSpace(organizationClaim))
            return User.IsInRole("ADMINISTRATOR") || User.IsInRole("Administrator");
        if (!Guid.TryParse(organizationClaim, out var parsedOrganization)) return false;
        organizationId = parsedOrganization;
        var claim = User.FindFirstValue("facilityId");
        if (string.IsNullOrWhiteSpace(claim)) return true;
        if (!Guid.TryParse(claim, out var parsed)) return false;
        facilityId = parsed;
        return true;
    }
}
