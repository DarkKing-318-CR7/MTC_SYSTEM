using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using MTC_System.Data;
using MTC_System.DTOs.Notifications;
using MTC_System.Models;

namespace MTC_System.Controllers;

[ApiController, Authorize(Roles = "ADMINISTRATOR,Administrator"), Route("api/system-notifications")]
public sealed class SystemNotificationsController : ControllerBase
{
    private readonly MyDbContext _db;
    public SystemNotificationsController(MyDbContext db) => _db = db;

    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        if (!IsSystemUser()) return Forbid();
        return Ok(await _db.SystemNotifications.AsNoTracking().Where(n => !n.IsDeleted && n.NotificationType == "SYS-NTF" && n.TargetOrganizationIds != null).OrderByDescending(n => n.CreatedAt).ToListAsync(ct));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        if (!IsSystemUser()) return Forbid();
        var item = await _db.SystemNotifications.AsNoTracking().FirstOrDefaultAsync(n => n.Id == id && !n.IsDeleted && n.NotificationType == "SYS-NTF" && n.TargetOrganizationIds != null, ct);
        return item == null ? NotFound() : Ok(item);
    }

    [HttpPost]
    public async Task<IActionResult> Create(SystemNotificationCreateDto dto, CancellationToken ct)
    {
        if (!IsSystemUser()) return Forbid();
        if (dto.OrganizationIds.Count == 0) return BadRequest("Phải chọn ít nhất một tổ chức nhận.");
        if (dto.ScheduledAt.HasValue && dto.ScheduledAt.Value <= DateTimeOffset.UtcNow) return BadRequest("Thời điểm gửi phải ở tương lai.");
        var existing = await _db.Organizations.CountAsync(o => dto.OrganizationIds.Contains(o.Id) && !o.IsDeleted, ct);
        if (existing != dto.OrganizationIds.Distinct().Count()) return BadRequest("Danh sách tổ chức có mã không hợp lệ.");
        var item = CreateEntity(dto);
        _db.SystemNotifications.Add(item);
        await _db.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(Get), new { id = item.Id }, item);
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, SystemNotificationUpdateDto dto, CancellationToken ct)
    {
        if (!IsSystemUser()) return Forbid();
        var item = await _db.SystemNotifications.FirstOrDefaultAsync(n => n.Id == id && !n.IsDeleted && n.NotificationType == "SYS-NTF" && n.TargetOrganizationIds != null, ct);
        if (item == null) return NotFound();
        if (item.IsSent) return Conflict("Thông báo đã gửi không thể chỉnh sửa.");
        if (dto.OrganizationIds.Count == 0) return BadRequest("Phải chọn ít nhất một tổ chức nhận.");
        var existing = await _db.Organizations.CountAsync(o => dto.OrganizationIds.Contains(o.Id) && !o.IsDeleted, ct);
        if (existing != dto.OrganizationIds.Distinct().Count()) return BadRequest("Danh sách tổ chức có mã không hợp lệ.");
        if (dto.ScheduledAt.HasValue && dto.ScheduledAt.Value <= DateTimeOffset.UtcNow) return BadRequest("Thời điểm gửi phải ở tương lai.");
        item.Title = dto.Title; item.Content = dto.Content; item.DeliveryChannel = dto.DeliveryChannel;
        item.TargetOrganizationIds = System.Text.Json.JsonSerializer.Serialize(dto.OrganizationIds.Distinct());
        item.ScheduledAt = dto.ScheduledAt?.ToUniversalTime();
        await _db.SaveChangesAsync(ct);
        return Ok(item);
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        if (!IsSystemUser()) return Forbid();
        var item = await _db.SystemNotifications.FirstOrDefaultAsync(n => n.Id == id && !n.IsDeleted && n.NotificationType == "SYS-NTF" && n.TargetOrganizationIds != null, ct);
        if (item == null) return NotFound();
        item.IsDeleted = true; item.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return NoContent();
    }

    private static SystemNotification CreateEntity(SystemNotificationCreateDto dto) => new()
    {
        Title = dto.Title, Content = dto.Content, NotificationType = "SYS-NTF",
        TargetOrganizationIds = System.Text.Json.JsonSerializer.Serialize(dto.OrganizationIds.Distinct()),
        DeliveryChannel = dto.DeliveryChannel, ScheduledAt = dto.ScheduledAt?.ToUniversalTime()
    };

    private bool IsSystemUser() => !Guid.TryParse(User.FindFirstValue("organizationId"), out _) && (User.IsInRole("ADMINISTRATOR") || User.IsInRole("Administrator"));
}
