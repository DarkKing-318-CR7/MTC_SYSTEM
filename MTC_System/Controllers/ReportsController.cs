using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MTC_System.Common;
using MTC_System.Data;

namespace MTC_System.Controllers;

[ApiController, Authorize, Route("api/reports")]
public sealed class ReportsController : ControllerBase
{
    private readonly MyDbContext _db;
    public ReportsController(MyDbContext db) => _db = db;

    [HttpGet("system/{reportCode}")]
    [Authorize(Roles = "ADMINISTRATOR,Administrator")]
    public async Task<IActionResult> SystemReport(string reportCode, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] string period = "day", CancellationToken ct = default)
    {
        if (Guid.TryParse(User.FindFirstValue("organizationId"), out _)) return Forbid();
        var start = from?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var end = to?.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        if (from.HasValue && to.HasValue && from.Value > to.Value) return BadRequest(ApiResponse<object>.Fail("Khoảng thời gian không hợp lệ."));
        period = period.ToLowerInvariant();
        if (reportCode.Equals("SYS-RPT-13", StringComparison.OrdinalIgnoreCase) && period is not ("day" or "month" or "year"))
            return BadRequest(ApiResponse<object>.Fail("period phải là day, month hoặc year."));
        object? data = reportCode.ToUpperInvariant() switch
        {
            "SYS-RPT-01" => new { totalDevices = await _db.Devices.CountAsync(x => !x.IsDeleted, ct) },
            "SYS-RPT-02" => new { totalOrganizations = await CountActiveOrganizationsByPackagePriceAsync(free: true, ct) },
            "SYS-RPT-03" => new { totalOrganizations = await CountActiveOrganizationsByPackagePriceAsync(free: false, ct) },
            "SYS-RPT-04" => await GetStorageBreakdownAsync(ct),
            "SYS-RPT-05" => await _db.Media.Where(x => !x.IsDeleted).GroupBy(x => x.FileType).Select(g => new { mediaType = g.Key, count = g.Count(), bytes = g.Sum(x => x.FileSize) }).ToListAsync(ct),
            "SYS-RPT-06" => new { byGroup = await _db.Devices.Where(x => !x.IsDeleted).GroupBy(x => x.DeviceGroupId).Select(g => new { deviceGroupId = g.Key, count = g.Count() }).ToListAsync(ct), byOperatingSystem = await _db.Devices.Where(x => !x.IsDeleted).GroupBy(x => x.OsType).Select(g => new { operatingSystem = g.Key, count = g.Count() }).ToListAsync(ct) },
            "SYS-RPT-07" => await GetPackageDistributionAsync(start, end, ct),
            "SYS-RPT-08" => await RevenueByDateAsync(start, end, ct),
            "SYS-RPT-09" => await (from i in _db.Invoices where i.Status == "Đã thanh toán" && (!start.HasValue || i.PaidAt >= start) && (!end.HasValue || i.PaidAt < end) join s in _db.Subscriptions on i.SubscriptionId equals s.Id group i by s.PackageId into g select new { packageId = g.Key, revenue = g.Sum(x => x.AmountDue), transactions = g.Count() }).ToListAsync(ct),
            "SYS-RPT-10" => await (from i in _db.Invoices where i.Status == "Đã thanh toán" && (!start.HasValue || i.PaidAt >= start) && (!end.HasValue || i.PaidAt < end) group i by i.OrganizationId into g select new { organizationId = g.Key, revenue = g.Sum(x => x.AmountDue), transactions = g.Count() }).ToListAsync(ct),
            "SYS-RPT-11" => await GetOrganizationLifecycleAsync(start, end, ct),
            "SYS-RPT-12" => await GetExpiredConversionsAsync(start, end, ct),
            "SYS-RPT-13" => await RegistrationsByPeriodAsync(start, end, period, ct),
            _ => null
        };
        return data == null
            ? NotFound(ApiResponse<object>.Fail("Mã báo cáo không hợp lệ. Hỗ trợ SYS-RPT-01 đến SYS-RPT-13."))
            : Ok(ApiResponse<object>.Ok(data));
    }

    [HttpGet("end-user/{group}")]
    public async Task<IActionResult> EndUserReport(string group, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] Guid? facilityId, CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue("organizationId"), out var orgId)) return Forbid();
        var rootFacility = Guid.TryParse(User.FindFirstValue("facilityId"), out var f) ? f : (Guid?)null;
        if (group.Equals("capacity", StringComparison.OrdinalIgnoreCase) && rootFacility.HasValue) return Forbid();
        var facilityIds = (await DescendantFacilityIdsAsync(orgId, rootFacility, ct)).ToHashSet();
        if (facilityId.HasValue && !facilityIds.Contains(facilityId.Value)) return Forbid();
        if (facilityId.HasValue) facilityIds = new HashSet<Guid> { facilityId.Value };
        var start = from?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var end = to?.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        if (from.HasValue && to.HasValue && from.Value > to.Value) return BadRequest(ApiResponse<object>.Fail("Khoảng thời gian không hợp lệ."));
        object? data = group.ToLowerInvariant() switch
        {
            "capacity" => await GetOrganizationStorageAsync(orgId, start, end, ct),
            "facilities" => await GetFacilityReportsAsync(orgId, facilityIds, start, end, ct),
            "devices" => await GetDeviceReportsAsync(orgId, facilityIds, start, end, ct),
            "media" => await GetMediaReportsAsync(orgId, facilityIds, start, end, ct),
            "broadcasts" => await GetBroadcastReportsAsync(orgId, facilityIds, start, end, ct),
            _ => null
        };
        return data == null
            ? NotFound(ApiResponse<object>.Fail("Nhóm báo cáo phải là capacity, facilities, devices, media hoặc broadcasts."))
            : Ok(ApiResponse<object>.Ok(data));
    }

    private async Task<object> GetStorageBreakdownAsync(CancellationToken ct)
    {
        var media = await _db.Media.Where(m => !m.IsDeleted).SumAsync(m => (long?)m.FileSize, ct) ?? 0;
        var deviceScreenshots = await _db.Devices.Where(d => !d.IsDeleted).SumAsync(d => (long?)d.ScreenshotSizeInBytes, ct) ?? 0;
        var logRows = await (from l in _db.DeviceActivityLogs.AsNoTracking().Where(l => !l.IsDeleted)
                             join d in _db.Devices.AsNoTracking().Where(d => !d.IsDeleted) on l.DeviceId equals d.Id
                             select new { d.OrganizationId, l.ActionDetail, l.ErrorMessage }).ToListAsync(ct);
        var deviceLogs = logRows.Sum(l => (long)System.Text.Encoding.UTF8.GetByteCount((l.ActionDetail ?? "") + (l.ErrorMessage ?? "")));
        var auditLogs = await _db.AuditLogs.SumAsync(l => (long?)l.SizeInBytes, ct) ?? 0;
        var organizations = await _db.Organizations.CountAsync(o => !o.IsDeleted, ct);
        var quotaRows = await (from s in _db.Subscriptions.Where(s => !s.IsDeleted && s.Status == "Đang hoạt động")
                               join p in _db.Packages on s.PackageId equals p.Id into packageJoin
                               from p in packageJoin.DefaultIfEmpty()
                               select new { s.OrganizationId, Bytes = (long)(s.CustomStorageGB ?? (p == null ? 0 : p.MaxStorageGB)) * 1024 * 1024 * 1024 }).ToListAsync(ct);
        var quotaByOrganization = quotaRows.GroupBy(x => x.OrganizationId).ToDictionary(g => g.Key, g => g.Sum(x => x.Bytes));
        var mediaByOrganization = await _db.Media.Where(x => !x.IsDeleted).GroupBy(x => x.OrganizationId).Select(g => new { Id = g.Key, Bytes = g.Sum(x => x.FileSize) }).ToDictionaryAsync(x => x.Id, x => x.Bytes, ct);
        var screenshotsByOrganization = await _db.Devices.Where(x => !x.IsDeleted).GroupBy(x => x.OrganizationId).Select(g => new { Id = g.Key, Bytes = g.Sum(x => x.ScreenshotSizeInBytes) }).ToDictionaryAsync(x => x.Id, x => x.Bytes, ct);
        var auditsByOrganization = await _db.AuditLogs.Where(x => x.OrganizationId.HasValue).GroupBy(x => x.OrganizationId!.Value).Select(g => new { Id = g.Key, Bytes = g.Sum(x => x.SizeInBytes) }).ToDictionaryAsync(x => x.Id, x => x.Bytes, ct);
        var deviceLogsByOrganization = logRows.GroupBy(x => x.OrganizationId).ToDictionary(g => g.Key, g => g.Sum(x => (long)System.Text.Encoding.UTF8.GetByteCount((x.ActionDetail ?? "") + (x.ErrorMessage ?? ""))));
        var quota = quotaByOrganization.Values.Sum();
        var used = media + deviceScreenshots + deviceLogs + auditLogs;
        var ratios = quotaByOrganization.Where(x => x.Value > 0).Select(x => (double)(mediaByOrganization.GetValueOrDefault(x.Key) + screenshotsByOrganization.GetValueOrDefault(x.Key) + auditsByOrganization.GetValueOrDefault(x.Key) + deviceLogsByOrganization.GetValueOrDefault(x.Key)) / x.Value * 100).ToList();
        return new { organizations, usedBytes = used, quotaBytes = quota, averageUsagePercent = ratios.Count == 0 ? 0 : Math.Round(ratios.Average(), 2), mediaBytes = media, deviceLogBytes = deviceLogs, screenshotBytes = deviceScreenshots, auditLogBytes = auditLogs };
    }

    private async Task<object> GetOrganizationStorageAsync(Guid orgId, DateTime? start, DateTime? end, CancellationToken ct)
    {
        var media = await _db.Media.Where(x => x.OrganizationId == orgId && !x.IsDeleted).SumAsync(x => (long?)x.FileSize, ct) ?? 0;
        var screenshots = await _db.Devices.Where(x => x.OrganizationId == orgId && !x.IsDeleted).SumAsync(x => (long?)x.ScreenshotSizeInBytes, ct) ?? 0;
        var audit = await _db.AuditLogs.Where(x => x.OrganizationId == orgId).SumAsync(x => (long?)x.SizeInBytes, ct) ?? 0;
        var logRows = await _db.DeviceActivityLogs.Where(l => !l.IsDeleted).Join(_db.Devices.Where(d => d.OrganizationId == orgId && !d.IsDeleted), l => l.DeviceId, d => d.Id, (l, d) => new { l.ActionDetail, l.ErrorMessage }).ToListAsync(ct);
        var logs = logRows.Sum(x => (long)System.Text.Encoding.UTF8.GetByteCount((x.ActionDetail ?? "") + (x.ErrorMessage ?? "")));
        var subscription = await _db.Subscriptions.Where(s => s.OrganizationId == orgId && !s.IsDeleted && s.Status == "Đang hoạt động").OrderByDescending(s => s.EndDate).FirstOrDefaultAsync(ct);
        var limit = subscription == null ? 0 : subscription.CustomStorageGB ?? (await _db.Packages.Where(p => p.Id == subscription.PackageId).Select(p => (int?)p.MaxStorageGB).FirstOrDefaultAsync(ct) ?? 0);
        var history = new List<(DateTime Date, long Bytes)>();
        var mediaHistory = await _db.Media.Where(x => x.OrganizationId == orgId && !x.IsDeleted && (!start.HasValue || x.CreatedAt >= start) && (!end.HasValue || x.CreatedAt < end))
            .GroupBy(x => x.CreatedAt.Date).Select(g => new { Date = g.Key, Bytes = g.Sum(x => x.FileSize) }).ToListAsync(ct);
        history.AddRange(mediaHistory.Select(x => (x.Date, x.Bytes)));
        var auditHistory = await _db.AuditLogs.Where(x => x.OrganizationId == orgId && (!start.HasValue || x.CreatedAt >= start) && (!end.HasValue || x.CreatedAt < end))
            .GroupBy(x => x.CreatedAt.Date).Select(g => new { Date = g.Key, Bytes = g.Sum(x => x.SizeInBytes) }).ToListAsync(ct);
        history.AddRange(auditHistory.Select(x => (x.Date, x.Bytes)));
        var deviceIds = await _db.Devices.Where(x => x.OrganizationId == orgId && !x.IsDeleted).Select(x => x.Id).ToListAsync(ct);
        var activityHistory = await _db.DeviceActivityLogs.Where(x => !x.IsDeleted && deviceIds.Contains(x.DeviceId) && (!start.HasValue || x.CreatedAt >= start) && (!end.HasValue || x.CreatedAt < end))
            .Select(x => new { x.CreatedAt, x.ActionDetail, x.ErrorMessage }).ToListAsync(ct);
        history.AddRange(activityHistory.GroupBy(x => x.CreatedAt.UtcDateTime.Date).Select(g => (g.Key, g.Sum(x => (long)System.Text.Encoding.UTF8.GetByteCount((x.ActionDetail ?? "") + (x.ErrorMessage ?? ""))))));
        DateTimeOffset? startOffset = start.HasValue ? new DateTimeOffset(start.Value, TimeSpan.Zero) : null;
        DateTimeOffset? endOffset = end.HasValue ? new DateTimeOffset(end.Value, TimeSpan.Zero) : null;
        var screenshotRows = await _db.Devices.Where(x => x.OrganizationId == orgId && !x.IsDeleted && x.LastScreenshotAt.HasValue && (!startOffset.HasValue || x.LastScreenshotAt >= startOffset) && (!endOffset.HasValue || x.LastScreenshotAt < endOffset))
            .Select(x => new { x.LastScreenshotAt, x.ScreenshotSizeInBytes }).ToListAsync(ct);
        history.AddRange(screenshotRows.GroupBy(x => x.LastScreenshotAt!.Value.UtcDateTime.Date)
            .Select(g => (g.Key, g.Sum(x => x.ScreenshotSizeInBytes))));
        var usageByDate = history.GroupBy(x => x.Date).OrderBy(g => g.Key).Select(g => new { date = g.Key, bytes = g.Sum(x => x.Bytes) }).ToList();
        return new { mediaBytes = media, deviceLogBytes = logs, screenshotBytes = screenshots, auditLogBytes = audit, usedBytes = media + logs + screenshots + audit, limitBytes = (long)limit * 1024 * 1024 * 1024, usageByDate };
    }

    private async Task<object> GetFacilityReportsAsync(Guid orgId, HashSet<Guid> ids, DateTime? start, DateTime? end, CancellationToken ct)
    {
        var q = _db.Facilities.Where(x => x.OrganizationId == orgId && ids.Contains(x.Id) && !x.IsDeleted);
        return new { descendants = await q.CountAsync(ct), status = await q.GroupBy(x => x.IsActive).Select(g => new { active = g.Key, count = g.Count() }).ToListAsync(ct), created = await q.Where(x => (!start.HasValue || x.CreatedAt >= start) && (!end.HasValue || x.CreatedAt < end)).GroupBy(x => x.CreatedAt.Date).Select(g => new { date = g.Key, count = g.Count() }).ToListAsync(ct) };
    }

    private async Task<object> GetDeviceReportsAsync(Guid orgId, HashSet<Guid> ids, DateTime? start, DateTime? end, CancellationToken ct)
    {
        var q = _db.Devices.Where(x => x.OrganizationId == orgId && ids.Contains(x.FacilityId) && !x.IsDeleted);
        return new { connection = await q.GroupBy(x => x.ConnectionStatus).Select(g => new { status = g.Key, count = g.Count() }).ToListAsync(ct), operatingSystems = await q.GroupBy(x => x.OsType).Select(g => new { os = g.Key, count = g.Count() }).ToListAsync(ct), byFacility = await q.GroupBy(x => x.FacilityId).Select(g => new { facilityId = g.Key, count = g.Count() }).ToListAsync(ct), created = await q.Where(x => (!start.HasValue || x.CreatedAt >= start) && (!end.HasValue || x.CreatedAt < end)).GroupBy(x => x.CreatedAt.Date).Select(g => new { date = g.Key, count = g.Count() }).ToListAsync(ct), playback = await (from h in _db.DevicePlayHistories join d in q on h.DeviceId equals d.Id where (!start.HasValue || h.StartedAt >= start) && (!end.HasValue || h.StartedAt < end) group h by h.PlayResult into g select new { result = g.Key, count = g.Count() }).ToListAsync(ct) };
    }

    private async Task<object> GetMediaReportsAsync(Guid orgId, HashSet<Guid> ids, DateTime? start, DateTime? end, CancellationToken ct)
    {
        var q = _db.Media.Where(x => x.OrganizationId == orgId && ids.Contains(x.FacilityId) && !x.IsDeleted);
        var filtered = q.Where(x => (!start.HasValue || x.CreatedAt >= start) && (!end.HasValue || x.CreatedAt < end));
        return new { byType = await q.GroupBy(x => x.FileType).Select(g => new { type = g.Key, count = g.Count(), bytes = g.Sum(x => x.FileSize) }).ToListAsync(ct), byCategory = await q.GroupBy(x => x.CategoryId).Select(g => new { categoryId = g.Key, count = g.Count() }).ToListAsync(ct), created = await filtered.GroupBy(x => x.CreatedAt.Date).Select(g => new { date = g.Key, count = g.Count(), bytes = g.Sum(x => x.FileSize) }).ToListAsync(ct) };
    }

    private async Task<object> GetBroadcastReportsAsync(Guid orgId, HashSet<Guid> ids, DateTime? start, DateTime? end, CancellationToken ct)
    {
        var q = from b in _db.Broadcasts join s in _db.BroadcastSchedules on b.Id equals s.BroadcastId where b.OrganizationId == orgId && ids.Contains(b.FacilityId) && !b.IsDeleted && !s.IsDeleted && (!start.HasValue || s.StartDate >= start) && (!end.HasValue || s.StartDate < end) select new { b.FacilityId, b.Status, ScheduleId = s.Id };
        return new { schedulesByFacility = await q.GroupBy(x => x.FacilityId).Select(g => new { facilityId = g.Key, count = g.Count() }).ToListAsync(ct), status = await q.GroupBy(x => x.Status).Select(g => new { status = g.Key, count = g.Count() }).ToListAsync(ct), playback = await (from h in _db.DevicePlayHistories join bd in _db.Broadcasts on h.BroadcastId equals bd.Id where bd.OrganizationId == orgId && ids.Contains(bd.FacilityId) && (!start.HasValue || h.StartedAt >= start) && (!end.HasValue || h.StartedAt < end) group h by h.PlayResult into g select new { result = g.Key, count = g.Count() }).ToListAsync(ct) };
    }

    private async Task<List<Guid>> DescendantFacilityIdsAsync(Guid orgId, Guid? root, CancellationToken ct)
    {
        var nodes = await _db.Facilities.AsNoTracking().Where(x => x.OrganizationId == orgId && !x.IsDeleted).Select(x => new { x.Id, x.ParentId }).ToListAsync(ct);
        if (!root.HasValue) return nodes.Select(x => x.Id).ToList();
        var lookup = nodes.ToLookup(x => x.ParentId, x => x.Id);
        var result = new HashSet<Guid> { root.Value }; var queue = new Queue<Guid>(); queue.Enqueue(root.Value);
        while (queue.TryDequeue(out var parent)) foreach (var child in lookup[parent]) if (result.Add(child)) queue.Enqueue(child);
        return result.ToList();
    }

    private async Task<int> CountActiveOrganizationsByPackagePriceAsync(bool free, CancellationToken ct)
    {
        var subscriptions = _db.Subscriptions.AsNoTracking()
            .Where(s => !s.IsDeleted && s.Status == "Đang hoạt động");
        var organizationIds = from s in subscriptions
                              join p in _db.Packages.AsNoTracking() on s.PackageId equals p.Id into packageJoin
                              from p in packageJoin.DefaultIfEmpty()
                              where free
                                  ? (s.PackageId.HasValue && p != null && !p.IsCustom && p.PricePerMonth == 0)
                                    || (!s.PackageId.HasValue && (s.CustomPrice ?? s.ActualPrice) <= 0)
                                  : (s.PackageId.HasValue && p != null && !p.IsCustom && p.PricePerMonth > 0)
                                    || (!s.PackageId.HasValue && (s.CustomPrice ?? s.ActualPrice) > 0)
                              select s.OrganizationId;
        return await organizationIds.Distinct().CountAsync(ct);
    }

    private async Task<object> GetPackageDistributionAsync(DateTime? start, DateTime? end, CancellationToken ct)
    {
        var subscriptions = _db.Subscriptions.AsNoTracking()
            .Where(s => !s.IsDeleted && (!start.HasValue || s.CreatedAt >= start) && (!end.HasValue || s.CreatedAt < end));
        var rows = await (from s in subscriptions
                          join p in _db.Packages.AsNoTracking() on s.PackageId equals p.Id into packageJoin
                          from p in packageJoin.DefaultIfEmpty()
                          select new
                          {
                              s.OrganizationId,
                              s.PackageId,
                              PackageName = p == null ? s.CustomPackageName : p.PackageName,
                              IsCustom = !s.PackageId.HasValue || p == null || p.IsCustom
                          }).ToListAsync(ct);
        var byPackage = rows.GroupBy(x => new { x.PackageId, x.PackageName, x.IsCustom })
            .Select(g => new
            {
                packageId = g.Key.PackageId,
                packageName = g.Key.PackageName,
                packageType = g.Key.IsCustom ? "Gói khác" : "Gói bán sẵn",
                organizations = g.Select(x => x.OrganizationId).Distinct().Count()
            }).ToList();
        return new
        {
            readyMadeOrganizations = rows.Where(x => !x.IsCustom).Select(x => x.OrganizationId).Distinct().Count(),
            customOrganizations = rows.Where(x => x.IsCustom).Select(x => x.OrganizationId).Distinct().Count(),
            byPackage
        };
    }

    private Task<List<object>> RevenueByDateAsync(DateTime? start, DateTime? end, CancellationToken ct) => _db.Invoices.Where(i => i.Status == "Đã thanh toán" && (!start.HasValue || i.PaidAt >= start) && (!end.HasValue || i.PaidAt < end)).GroupBy(i => i.PaidAt!.Value.Date).Select(g => new { date = g.Key, revenue = g.Sum(i => i.AmountDue), count = g.Count() }).ToListAsync(ct).ContinueWith(t => t.Result.Cast<object>().ToList(), ct);

    private async Task<object> GetOrganizationLifecycleAsync(DateTime? start, DateTime? end, CancellationToken ct) => new
    {
        newOrganizations = await _db.Organizations.CountAsync(o => (!start.HasValue || o.CreatedAt >= start) && (!end.HasValue || o.CreatedAt < end), ct),
        renewals = await _db.Invoices.CountAsync(i => i.TransactionType == "Gia hạn" && i.Status == "Đã thanh toán" && (!start.HasValue || i.PaidAt >= start) && (!end.HasValue || i.PaidAt < end), ct),
        upgrades = await _db.Invoices.CountAsync(i => i.TransactionType == "Nâng cấp" && i.Status == "Đã thanh toán" && (!start.HasValue || i.PaidAt >= start) && (!end.HasValue || i.PaidAt < end), ct),
        expiredOrganizations = await _db.Organizations.CountAsync(o => o.Status == "Hết hạn" || o.Status == "Hủy bỏ tổ chức", ct)
    };

    private async Task<object> GetExpiredConversionsAsync(DateTime? start, DateTime? end, CancellationToken ct) => new
    {
        renewals = await _db.Invoices.CountAsync(i => i.TransactionType == "Gia hạn" && i.Status == "Đã thanh toán" && (!start.HasValue || i.PaidAt >= start) && (!end.HasValue || i.PaidAt < end), ct),
        upgrades = await _db.Invoices.CountAsync(i => i.TransactionType == "Nâng cấp" && i.Status == "Đã thanh toán" && (!start.HasValue || i.PaidAt >= start) && (!end.HasValue || i.PaidAt < end), ct),
        notRenewed = await _db.Subscriptions.CountAsync(s => s.Status == "Hết hạn" && (!start.HasValue || s.EndDate >= start) && (!end.HasValue || s.EndDate < end), ct)
    };

    private async Task<List<object>> RegistrationsByPeriodAsync(DateTime? start, DateTime? end, string period, CancellationToken ct)
    {
        var values = await _db.Organizations.Where(o => (!start.HasValue || o.CreatedAt >= start) && (!end.HasValue || o.CreatedAt < end)).Select(o => new { o.Id, o.CreatedAt }).ToListAsync(ct);
        var paidIds = await (from s in _db.Subscriptions.AsNoTracking().Where(s => !s.IsDeleted)
                             join p in _db.Packages.AsNoTracking() on s.PackageId equals p.Id into packageJoin
                             from p in packageJoin.DefaultIfEmpty()
                             where (s.PackageId.HasValue && p != null && !p.IsCustom && p.PricePerMonth > 0)
                                || (!s.PackageId.HasValue && (s.CustomPrice ?? s.ActualPrice) > 0)
                             select s.OrganizationId).Distinct().ToListAsync(ct);
        var buckets = values.Select(x => new { x.Id, Bucket = period switch { "year" => new DateOnly(x.CreatedAt.Year, 1, 1), "month" => new DateOnly(x.CreatedAt.Year, x.CreatedAt.Month, 1), _ => DateOnly.FromDateTime(x.CreatedAt.UtcDateTime) } });
        return buckets.GroupBy(x => x.Bucket).OrderBy(g => g.Key).Select(g => (object)new { date = g.Key, period, free = g.Count(x => !paidIds.Contains(x.Id)), paid = g.Count(x => paidIds.Contains(x.Id)), total = g.Count() }).ToList();
    }
}
