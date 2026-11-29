using Microsoft.EntityFrameworkCore;
using MTC_System.Data;
using MTC_System.Models;
using MTC_System.Services.Notifications;
using MTC_System.Services.Implements; ////****

namespace MTC_System.Services.BackgroundJobs;

/// <summary>Runs rejected-media cleanup every 15 minutes and checks subscription lifecycle daily.</summary>
public sealed class SystemMaintenanceBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SystemMaintenanceBackgroundService> _logger;
    private DateOnly _lastDailyRun;

    private readonly string _storageRoot; ////****

    public SystemMaintenanceBackgroundService(IServiceScopeFactory scopeFactory, ILogger<SystemMaintenanceBackgroundService> logger, IConfiguration configuration, IWebHostEnvironment environment)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _storageRoot = MediaStoragePathResolver.ResolveStorageRoot(configuration, environment);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RunMediaCleanupAsync(stoppingToken);
        await RunDailyLifecycleAsync(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunMediaCleanupAsync(stoppingToken);
            if (DateOnly.FromDateTime(DateTime.UtcNow) > _lastDailyRun)
                await RunDailyLifecycleAsync(stoppingToken);
        }
    }

    private async Task RunMediaCleanupAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MyDbContext>();
            var cutoff = DateTime.UtcNow.AddHours(-24);
            var expired = await db.Media.Where(m => !m.IsDeleted && m.ApprovalStatus == "Từ chối duyệt" && m.RejectedAt != null && m.RejectedAt <= cutoff).ToListAsync(ct);
            foreach (var media in expired)
            {
                // Xóa file media gốc////*****
                var physicalPath = ResolveMediaPath(media.FilePath);

                if (physicalPath != null)
                {
                    try
                    {
                        File.Delete(physicalPath);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "Unable to remove rejected media file {MediaId}; retry next run",
                            media.Id);
                        continue;
                    }
                }

                // Xóa thư mục HLS nếu có////****
                if (!string.IsNullOrWhiteSpace(media.HlsRelativePath))
                {
                    try
                    {
                        var hlsPlaylistPath = MediaStoragePathResolver.ResolveUnderRoot(
                            _storageRoot, media.HlsRelativePath);

                        var hlsDirectory = Path.GetDirectoryName(hlsPlaylistPath);

                        if (!string.IsNullOrWhiteSpace(hlsDirectory) &&
                            Directory.Exists(hlsDirectory))
                        {
                            Directory.Delete(hlsDirectory, recursive: true);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "Unable to remove rejected media HLS directory {MediaId}; retry next run",
                            media.Id);
                        continue;
                    }
                }
                var ownerId = media.CreatedBy;
                if (ownerId.HasValue)
                {
                    db.SystemNotifications.Add(new SystemNotification
                    {
                        NotificationType = "USR-MED-08", Title = "Media bị xóa tự động",
                        Content = $"Media {media.MediaName} đã bị hệ thống tự động xóa sau 24 giờ kể từ khi từ chối. Người xóa: Hệ thống (tác vụ tự động). Lý do: {media.RejectionReason ?? "Không có lý do được ghi nhận"}",
                        OrganizationId = media.OrganizationId, FacilityId = media.FacilityId, TargetUserId = ownerId,
                        DeliveryChannel = "InApp", IsSent = true, SentAt = DateTimeOffset.UtcNow
                    });
                }
                media.IsDeleted = true;
                media.UpdatedAt = DateTimeOffset.UtcNow;
            }
            if (expired.Count > 0) await db.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { _logger.LogError(ex, "Rejected media cleanup job failed."); }
    }

    private async Task RunDailyLifecycleAsync(CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MyDbContext>();
            var notifications = scope.ServiceProvider.GetRequiredService<INotificationService>();
            var activeRows = await db.Subscriptions.Where(s => !s.IsDeleted && (s.Status == "Đang hoạt động" || s.Status == "Hết hạn")).ToListAsync(ct);
            var active = activeRows.GroupBy(s => s.OrganizationId).Select(g => g.OrderByDescending(s => s.EndDate).First()).ToList();
            foreach (var subscription in active)
            {
                var organization = await db.Organizations.FirstOrDefaultAsync(o => o.Id == subscription.OrganizationId && !o.IsDeleted, ct);
                if (organization == null) continue;
                var packageName = subscription.CustomPackageName ?? await db.Packages.Where(p => p.Id == subscription.PackageId).Select(p => p.PackageName).FirstOrDefaultAsync(ct) ?? "Gói cước";
                var remainingDays = (subscription.EndDate.UtcDateTime.Date - today.ToDateTime(TimeOnly.MinValue)).Days;
                var values = new Dictionary<string, string> { ["PackageName"] = packageName, ["OrganizationName"] = organization.OrganizationName, ["EndDate"] = subscription.EndDate.ToString("dd/MM/yyyy") };
                if (remainingDays < 0)
                {
                    subscription.Status = "Hết hạn";
                    organization.Status = remainingDays < -30 ? "Hủy bỏ tổ chức" : "Hết hạn";
                    if (remainingDays <= -1)
                    {
                        if (await EmitOnceAsync(db, notifications, "NTF-13", values, organization.Id, ct, subscription.EndDate))
                        {
                            await TrySendEmailAsync(notifications, "EML-05", organization.Id, values, ct);
                            // If auto-renew was enabled but the subscription has expired,
                            // notify the organization that renewal did not complete.
                            if (subscription.AutoRenew)
                                await TrySendEmailAsync(notifications, "EML-06", organization.Id, values, ct);
                        }
                    }
                }
                else
                {
                    organization.Status = "Còn hạn";
                    if (remainingDays == 3)
                    {
                        await EmitOnceAsync(db, notifications, "NTF-10", values, organization.Id, ct);
                    }

                    // AutoRenew only records the user's preference; it does not prove that
                    // renewal has completed. The current subscription is still unrenewed
                    // while its EndDate remains unchanged, so send EML-04 and retry on a
                    // later daily run if SMTP delivery fails.
                    if (remainingDays is > 0 and <= 3 &&
                        !await HasSentEmailAsync(db, organization.Id, "EML-04", subscription.EndDate, ct))
                    {
                        if (await TrySendEmailAsync(notifications, "EML-04", organization.Id, values, ct))
                        {
                            db.SystemNotifications.Add(new SystemNotification
                            {
                                NotificationType = "EML-04",
                                Title = $"EML-04:{subscription.EndDate.UtcDateTime:yyyy-MM-dd}",
                                Content = $"EML-04 sent for subscription ending {subscription.EndDate:O}.",
                                OrganizationId = organization.Id,
                                DeliveryChannel = "Email",
                                IsSent = true,
                                SentAt = DateTimeOffset.UtcNow
                            });
                        }
                    }
                    //  TÍNH DUNG LƯỢNG LƯU TRỮ
                    // 1. Dung lượng gói cơ sở
                    var baseStorageGB = subscription.CustomStorageGB
                    ?? await db.Packages
                        .Where(p => p.Id == subscription.PackageId)
                        .Select(p => (int?)p.MaxStorageGB)
                        .FirstOrDefaultAsync(ct)
                    ?? 0;

                    // 2. Dung lượng nâng cấp đã mua gắn với thuê bao hiện tại
                    var additionalStorageGB = await (
                        from purchase in db.UpgradePurchases
                        join upgrade in db.UpgradePackages
                            on purchase.UpgradePackageId equals upgrade.Id
                        where purchase.OrganizationId == organization.Id
                              && purchase.SubscriptionId == subscription.Id
                              && !purchase.IsDeleted
                              && !upgrade.IsDeleted
                        select (int?)(upgrade.AdditionalStorageGB * purchase.Quantity)
                    ).SumAsync(ct) ?? 0;

                    // 3. Tổng dung lượng được cấp
                    var totalStorageGB = baseStorageGB + additionalStorageGB;

                    var quota = (long)totalStorageGB
                        * 1024L
                        * 1024L
                        * 1024L;

                    if (quota > 0)
                    {
                        // 4. Dung lượng Media gốc + file HLS
                        var mediaUsed = await db.Media
                            .Where(m => m.OrganizationId == organization.Id && !m.IsDeleted)
                            .SumAsync(m => (long?)(m.FileSize + m.HlsOutputSizeBytes), ct)
                            ?? 0;

                        // 5. Dung lượng ảnh chụp thiết bị
                        var deviceUsed = await db.Devices
                            .Where(d => d.OrganizationId == organization.Id && !d.IsDeleted)
                            .SumAsync(d => (long?)d.ScreenshotSizeInBytes, ct)
                            ?? 0;

                        // 6. Dung lượng AuditLog
                        var auditUsed = await db.AuditLogs
                            .Where(a => a.OrganizationId == organization.Id)
                            .SumAsync(a => (long?)a.SizeInBytes, ct)
                            ?? 0;

                        // 7. Dung lượng nhật ký hoạt động thiết bị
                        var deviceLogRows = await (
                            from log in db.DeviceActivityLogs
                            join device in db.Devices
                                on log.DeviceId equals device.Id
                            where device.OrganizationId == organization.Id
                                  && !device.IsDeleted
                                  && !log.IsDeleted
                            select new
                            {
                                log.ActionDetail,
                                log.ErrorMessage
                            }
                        ).ToListAsync(ct);

                        var deviceLogUsed = deviceLogRows.Sum(x =>
                            (long)System.Text.Encoding.UTF8.GetByteCount(
                                (x.ActionDetail ?? string.Empty)
                                + (x.ErrorMessage ?? string.Empty)));

                        // 8. Tổng dung lượng thực tế đã sử dụng
                        var used = mediaUsed
                            + deviceUsed
                            + auditUsed
                            + deviceLogUsed;

                        // Lưu các giá trị phục vụ thông báo
                        values["TotalStorage"] = FormatBytes(quota);
                        values["UsedStorage"] = FormatBytes(used);
                        values["RemainingStorage"] = FormatBytes(Math.Max(0, quota - used));

                        // 9. Đã hết dung lượng
                        if (used >= quota)
                        {
                            await EmitOnceAsync(
                                db,
                                notifications,
                                "NTF-14",
                                values,
                                organization.Id,
                                ct,
                                subscription.StartDate);
                        }
                        // 10. Đã sử dụng từ 90% dung lượng trở lên
                        else if (used >= quota * 90 / 100)
                        {
                            await EmitOnceAsync(
                                db,
                                notifications,
                                "NTF-11",
                                values,
                                organization.Id,
                                ct,
                                subscription.StartDate);
                        }
                    }
                }
                await db.SaveChangesAsync(ct);
            }
            _lastDailyRun = today;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { _logger.LogError(ex, "Daily organization lifecycle job failed."); }
    }

    private async Task<bool> EmitOnceAsync(MyDbContext db, INotificationService service, string type, IReadOnlyDictionary<string, string> values, Guid orgId, CancellationToken ct, DateTimeOffset? since = null)
    {
        var sent = db.SystemNotifications.Where(n => n.OrganizationId == orgId && n.NotificationType == type && !n.IsDeleted);
        if (since.HasValue) sent = sent.Where(n => n.CreatedAt >= since.Value);
        else
        {
            var startOfDay = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
            sent = sent.Where(n => n.CreatedAt >= startOfDay && n.CreatedAt < startOfDay.AddDays(1));
        }
        if (await sent.AnyAsync(ct)) return false;
        if (type is "NTF-10" or "NTF-11") await service.EmitToOrganizationAdminsAsync(type, values, orgId, ct);
        else if (type is "NTF-13" or "NTF-14") await service.EmitToSystemAdminsAsync(type, values, orgId, ct);
        else await service.EmitAsync(type, values, orgId, cancellationToken: ct);
        return true;
    }

    private async Task<bool> HasSentEmailAsync(MyDbContext db, Guid organizationId, string template, DateTimeOffset endDate, CancellationToken ct) =>
        await db.SystemNotifications.AnyAsync(n => n.OrganizationId == organizationId && n.NotificationType == template &&
            n.DeliveryChannel == "Email" && n.IsSent && !n.IsDeleted &&
            n.Title == $"{template}:{endDate.UtcDateTime:yyyy-MM-dd}", ct);

    private async Task<bool> TrySendEmailAsync(INotificationService service, string template, Guid orgId, IReadOnlyDictionary<string, string> values, CancellationToken ct)
    {
        try
        {
            await service.SendEmailTemplateAsync(template, orgId, values, ct);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed sending {Template} for organization {OrganizationId}; the daily job will retry", template, orgId);
            return false;
        }
    }

    private string? ResolveMediaPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        try
        {
            var candidate = MediaStoragePathResolver.ResolveUnderRoot(_storageRoot, relativePath);
            return File.Exists(candidate) ? candidate : null;
        }
        catch (InvalidDataException)
        {
            _logger.LogWarning("Rejected media path is outside the configured storage root: {RelativePath}", relativePath);
            return null;
        }
    }

    private static string FormatBytes(long value) => value >= 1024L * 1024 * 1024 ? $"{value / 1024d / 1024 / 1024:0.##} GB" : $"{value / 1024d / 1024:0.##} MB";
}
