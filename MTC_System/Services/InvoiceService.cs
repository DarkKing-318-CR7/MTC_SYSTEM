using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MTC_System.Common;
using MTC_System.Data;
using MTC_System.DTOs.Invoices;
using MTC_System.Models;
using MTC_System.Services.Notifications;

namespace MTC_System.Services;

/// <summary>
/// Quản lý luồng Checkout B2B và Xác nhận thanh toán thủ công:
/// Khách hàng tạo đơn ("Chờ thanh toán") -> Khách bấm đã chuyển khoản ("Đang xử lý")
/// -> System Admin xác nhận ("Đã thanh toán") -> Kích hoạt/gia hạn/đổi gói + Gửi Email & Thông báo.
/// </summary>
public sealed class InvoiceService : IInvoiceService
{
    private static readonly string[] FixedPackageCodes = { "PKG-BASIC", "PKG-STANDARD", "PKG-ENTERPRISE" };

    public const string StatusPending = "Chờ thanh toán";
    public const string StatusProcessing = "Đang xử lý";
    public const string StatusPaid = "Đã thanh toán";
    public const string StatusCanceled = "Đã hủy";

    private readonly MyDbContext _db;
    private readonly INotificationService _notifications;
    private readonly IConfiguration _configuration;
    private readonly ILogger<InvoiceService> _logger;

    public InvoiceService(
        MyDbContext db,
        INotificationService notifications,
        IConfiguration configuration,
        ILogger<InvoiceService> logger)
    {
        _db = db;
        _notifications = notifications;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<ApiResponse<List<InvoiceResponseDto>>> GetAllAsync(
        UserScopeContext scope,
        Guid? organizationId,
        string? status,
        string? transactionType,
        string? search,
        CancellationToken ct = default)
    {
        var query = _db.Invoices.AsNoTracking().Where(i => !i.IsDeleted);

        if (!scope.IsSystemAdministrator)
        {
            if (!scope.OrganizationId.HasValue)
                return ApiResponse<List<InvoiceResponseDto>>.Fail("Tài khoản không thuộc tổ chức hợp lệ.");
            query = query.Where(i => i.OrganizationId == scope.OrganizationId.Value);
        }
        else if (organizationId.HasValue)
        {
            query = query.Where(i => i.OrganizationId == organizationId.Value);
        }

        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(i => i.Status == status.Trim());

        if (!string.IsNullOrWhiteSpace(transactionType))
            query = query.Where(i => i.TransactionType == transactionType.Trim());

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            query = query.Where(i =>
                i.InvoiceCode.ToLower().Contains(term) ||
                (i.Notes != null && i.Notes.ToLower().Contains(term)));
        }

        var invoices = await query.OrderByDescending(i => i.CreatedAt).ToListAsync(ct);
        var dtos = await MapToDtosAsync(invoices, ct);
        return ApiResponse<List<InvoiceResponseDto>>.Ok(dtos, "Lấy danh sách hóa đơn thành công.");
    }

    public async Task<ApiResponse<InvoiceResponseDto>> GetByIdAsync(
        Guid id,
        UserScopeContext scope,
        CancellationToken ct = default)
    {
        var invoice = await _db.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id && !i.IsDeleted, ct);
        if (invoice == null)
            return ApiResponse<InvoiceResponseDto>.Fail("Không tìm thấy hóa đơn.");

        if (!scope.IsSystemAdministrator && scope.OrganizationId != invoice.OrganizationId)
            return ApiResponse<InvoiceResponseDto>.Fail("Bạn không có quyền xem hóa đơn của tổ chức khác.");

        var dtos = await MapToDtosAsync(new List<Invoice> { invoice }, ct);
        return ApiResponse<InvoiceResponseDto>.Ok(dtos[0], "Lấy chi tiết hóa đơn thành công.");
    }

    public async Task<ApiResponse<InvoiceResponseDto>> CheckoutAsync(
        InvoiceCheckoutRequestDto dto,
        UserScopeContext scope,
        CancellationToken ct = default)
    {
        Guid orgId;
        if (scope.IsSystemAdministrator)
        {
            if (!dto.OrganizationId.HasValue || dto.OrganizationId.Value == Guid.Empty)
                return ApiResponse<InvoiceResponseDto>.Fail("Vui lòng chọn tổ chức (OrganizationId).");
            orgId = dto.OrganizationId.Value;
        }
        else
        {
            if (!scope.OrganizationId.HasValue)
                return ApiResponse<InvoiceResponseDto>.Fail("Tài khoản không gắn với tổ chức nào.");
            if (scope.FacilityId.HasValue)
                return ApiResponse<InvoiceResponseDto>.Fail("Chỉ quản trị viên cấp tổ chức cao nhất mới được thanh toán gói cước.");
            orgId = scope.OrganizationId.Value;
        }

        var org = await _db.Organizations.FirstOrDefaultAsync(o => o.Id == orgId && !o.IsDeleted, ct);
        if (org == null)
            return ApiResponse<InvoiceResponseDto>.Fail("Tổ chức không tồn tại.");

        var now = DateTimeOffset.UtcNow;
        var targetPackage = await _db.Packages.AsNoTracking().FirstOrDefaultAsync(
            p => p.Id == dto.PackageId
                 && !p.IsDeleted
                 && !p.IsCustom
                 && p.IsActive
                 && FixedPackageCodes.Contains(p.PackageCode),
            ct);

        if (targetPackage == null)
            return ApiResponse<InvoiceResponseDto>.Fail("Gói cước không tồn tại hoặc đã ngừng kinh doanh.");

        if (now < targetPackage.RegistrationStartsAt || now > targetPackage.RegistrationEndsAt)
            return ApiResponse<InvoiceResponseDto>.Fail("Gói cước hiện không nằm trong thời gian mở đăng ký.");

        var hasOpenInvoice = await _db.Invoices.AnyAsync(
            i => i.OrganizationId == orgId
                 && !i.IsDeleted
                 && (i.Status == StatusPending || i.Status == StatusProcessing),
            ct);
        if (hasOpenInvoice)
            return ApiResponse<InvoiceResponseDto>.Fail("Tổ chức đang có hóa đơn chưa hoàn tất. Vui lòng thanh toán hoặc hủy hóa đơn cũ trước khi tạo đơn mới.");

        var currentSub = await _db.Subscriptions
            .Where(s => s.OrganizationId == orgId
                        && !s.IsDeleted
                        && (s.Status == "Đang hoạt động" || s.Status == "Hết hạn"))
            .OrderByDescending(s => s.Status == "Đang hoạt động")
            .ThenByDescending(s => s.EndDate)
            .FirstOrDefaultAsync(ct);

        var newTotal = RoundMoney(targetPackage.PricePerMonth * targetPackage.DurationMonths);
        string resolvedType;
        decimal amount = newTotal;
        decimal discount = 0m;
        decimal amountDue = newTotal;
        int bonusDays = 0;

        if (currentSub == null)
        {
            resolvedType = "Đăng ký mới";
        }
        else if (currentSub.PackageId == targetPackage.Id)
        {
            resolvedType = "Gia hạn";
        }
        else if (currentSub.Status == "Hết hạn")
        {
            resolvedType = "Đăng ký mới";
        }
        else
        {
            var oldPackage = currentSub.PackageId.HasValue
                ? await _db.Packages.AsNoTracking().FirstOrDefaultAsync(p => p.Id == currentSub.PackageId.Value, ct)
                : null;
            var offset = TimeSpan.FromHours(7);
            var oldDays = Math.Max(1, (currentSub.EndDate.ToOffset(offset).Date - currentSub.StartDate.ToOffset(offset).Date).Days);
            var newDays = Math.Max(1, (now.AddMonths(targetPackage.DurationMonths).ToOffset(offset).Date - now.ToOffset(offset).Date).Days);
            var oldTotal = oldPackage != null
                ? oldPackage.PricePerMonth * oldPackage.DurationMonths
                : currentSub.ActualPrice;

            var quote = CalculateQuote(oldTotal, oldDays, currentSub.StartDate, now, newTotal, newDays);
            amount = quote.Amount;
            discount = quote.Discount;
            amountDue = quote.AmountDue;
            bonusDays = quote.BonusDays;
            resolvedType = quote.TransactionType;
        }

        if (!string.IsNullOrWhiteSpace(dto.TransactionType))
        {
            var requested = dto.TransactionType.Trim();
            if (requested is "Đăng ký mới" or "Gia hạn" or "Nâng cấp" or "Hạ cấp")
            {
                if (resolvedType == "Đăng ký mới" && requested != "Đăng ký mới")
                    return ApiResponse<InvoiceResponseDto>.Fail("Tổ chức chưa có gói đang hoạt động, chỉ có thể Đăng ký mới.");
            }
        }

        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            Subscription linkedSub;
            if (resolvedType == "Đăng ký mới")
            {
                linkedSub = new Subscription
                {
                    OrganizationId = orgId,
                    PackageId = targetPackage.Id,
                    StartDate = now,
                    EndDate = now.AddMonths(targetPackage.DurationMonths),
                    Status = StatusPending,
                    AutoRenew = dto.AutoRenew,
                    ActualPrice = amountDue,
                    Notes = dto.Notes?.Trim()
                };
                _db.Subscriptions.Add(linkedSub);
                await _db.SaveChangesAsync(ct);
            }
            else
            {
                linkedSub = currentSub!;
                if (resolvedType is "Nâng cấp" or "Hạ cấp")
                {
                    var pendingChange = new SubscriptionChange
                    {
                        OrganizationId = orgId,
                        SubscriptionId = linkedSub.Id,
                        NewPackageId = targetPackage.Id,
                        EffectiveAt = now,
                        Amount = amount,
                        Discount = discount,
                        AmountDue = amountDue,
                        BonusDays = bonusDays,
                        ChangeType = resolvedType,
                        Status = StatusPending
                    };
                    _db.SubscriptionChanges.Add(pendingChange);
                }
            }

            var invoiceCode = $"INV-{now.ToOffset(TimeSpan.FromHours(7)):yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";
            var invoice = new Invoice
            {
                OrganizationId = orgId,
                SubscriptionId = linkedSub.Id,
                InvoiceCode = invoiceCode,
                Amount = amount,
                Discount = discount,
                AmountDue = amountDue,
                Status = StatusPending,
                TransactionType = resolvedType,
                PaymentMethod = string.IsNullOrWhiteSpace(dto.PaymentMethod) ? "Chuyển khoản ngân hàng" : dto.PaymentMethod.Trim(),
                Notes = dto.Notes?.Trim()
            };

            _db.Invoices.Add(invoice);
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            var result = (await MapToDtosAsync(new List<Invoice> { invoice }, ct))[0];
            return ApiResponse<InvoiceResponseDto>.Ok(
                result,
                "Tạo hóa đơn thanh toán thành công. Vui lòng chuyển khoản theo hướng dẫn và bấm xác nhận đã thanh toán để Admin duyệt.");
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<ApiResponse<InvoiceResponseDto>> SubmitPaymentAsync(
        Guid id,
        InvoiceSubmitPaymentDto? dto,
        UserScopeContext scope,
        CancellationToken ct = default)
    {
        var invoice = await _db.Invoices.FirstOrDefaultAsync(i => i.Id == id && !i.IsDeleted, ct);
        if (invoice == null)
            return ApiResponse<InvoiceResponseDto>.Fail("Không tìm thấy hóa đơn.");

        if (!scope.IsSystemAdministrator)
        {
            if (scope.OrganizationId != invoice.OrganizationId || scope.FacilityId.HasValue)
                return ApiResponse<InvoiceResponseDto>.Fail("Bạn không có quyền thao tác trên hóa đơn này.");
        }

        if (invoice.Status != StatusPending)
            return ApiResponse<InvoiceResponseDto>.Fail($"Chỉ hóa đơn ở trạng thái '{StatusPending}' mới có thể gửi xác nhận thanh toán (hiện tại: '{invoice.Status}').");

        invoice.Status = StatusProcessing;
        if (!string.IsNullOrWhiteSpace(dto?.PaymentMethod))
            invoice.PaymentMethod = dto.PaymentMethod.Trim();

        var extraParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(invoice.Notes)) extraParts.Add(invoice.Notes);
        if (!string.IsNullOrWhiteSpace(dto?.PaymentReference)) extraParts.Add($"Mã GD: {dto.PaymentReference.Trim()}");
        if (!string.IsNullOrWhiteSpace(dto?.Notes)) extraParts.Add(dto.Notes.Trim());
        if (extraParts.Count > 0)
        {
            var combined = string.Join(" | ", extraParts);
            invoice.Notes = combined.Length > 1000 ? combined[..1000] : combined;
        }
        invoice.UpdatedAt = DateTimeOffset.UtcNow;

        await _db.SaveChangesAsync(ct);

        // Thông báo cho System Admin biết có hóa đơn chờ duyệt
        try
        {
            var orgName = await _db.Organizations.AsNoTracking()
                .Where(o => o.Id == invoice.OrganizationId)
                .Select(o => o.OrganizationName)
                .FirstOrDefaultAsync(ct) ?? "Tổ chức";

            var sysAdminIds = await (from u in _db.Users.AsNoTracking()
                                     join ur in _db.UserRoles.AsNoTracking() on u.Id equals ur.UserId
                                     join r in _db.Roles.AsNoTracking() on ur.RoleId equals r.Id
                                     where !u.OrganizationId.HasValue && !u.FacilityId.HasValue
                                           && u.IsActive && !u.IsDeleted && !ur.IsDeleted && !r.IsDeleted
                                           && r.RoleCode == "ADMINISTRATOR"
                                     select u.Id).Distinct().ToListAsync(ct);

            foreach (var adminId in sysAdminIds)
            {
                await _notifications.CreateAsync(
                    "SYS-INV-PENDING",
                    "Có yêu cầu xác nhận thanh toán mới",
                    $"Tổ chức {orgName} đã bấm thanh toán hóa đơn {invoice.InvoiceCode} ({invoice.TransactionType} - {invoice.AmountDue:N0} VNĐ). Vui lòng kiểm tra và xác nhận.",
                    invoice.OrganizationId,
                    targetUserId: adminId,
                    cancellationToken: ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không thể gửi thông báo chờ duyệt hóa đơn {InvoiceId}", invoice.Id);
        }

        var result = (await MapToDtosAsync(new List<Invoice> { invoice }, ct))[0];
        return ApiResponse<InvoiceResponseDto>.Ok(
            result,
            "Đã ghi nhận yêu cầu thanh toán. Hóa đơn đang chờ Quản trị viên hệ thống xác nhận.");
    }

    public async Task<ApiResponse<InvoiceResponseDto>> ConfirmPaymentAsync(
        Guid id,
        InvoiceConfirmDto? dto,
        UserScopeContext scope,
        CancellationToken ct = default)
    {
        if (!scope.IsSystemAdministrator)
            return ApiResponse<InvoiceResponseDto>.Fail("Chỉ Quản trị viên hệ thống (System Admin) mới có quyền xác nhận thanh toán.");

        var now = DateTimeOffset.UtcNow;
        Invoice? invoice;
        string emailTemplateCode = "EML-01";
        string orgName = "Tổ chức";
        string packageName = "Gói cước";
        DateTimeOffset newEndDate = now;
        bool isRenewal = false;

        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            invoice = await _db.Invoices.FirstOrDefaultAsync(i => i.Id == id && !i.IsDeleted, ct);
            if (invoice == null)
                return ApiResponse<InvoiceResponseDto>.Fail("Không tìm thấy hóa đơn.");

            if (invoice.Status == StatusPaid)
                return ApiResponse<InvoiceResponseDto>.Fail("Hóa đơn này đã được xác nhận thanh toán trước đó.");

            if (invoice.Status == StatusCanceled)
                return ApiResponse<InvoiceResponseDto>.Fail("Hóa đơn đã bị hủy, không thể xác nhận thanh toán.");

            var subscription = await _db.Subscriptions.FirstOrDefaultAsync(s => s.Id == invoice.SubscriptionId && !s.IsDeleted, ct);
            if (subscription == null)
                return ApiResponse<InvoiceResponseDto>.Fail("Không tìm thấy hợp đồng thuê bao gắn với hóa đơn.");

            var org = await _db.Organizations.FirstOrDefaultAsync(o => o.Id == invoice.OrganizationId && !o.IsDeleted, ct);
            if (org == null)
                return ApiResponse<InvoiceResponseDto>.Fail("Không tìm thấy tổ chức của hóa đơn.");
            orgName = org.OrganizationName;

            if (invoice.TransactionType == "Đăng ký mới")
            {
                var pkg = subscription.PackageId.HasValue
                    ? await _db.Packages.AsNoTracking().FirstOrDefaultAsync(p => p.Id == subscription.PackageId.Value, ct)
                    : null;
                var durationMonths = pkg?.DurationMonths ?? 1;
                packageName = pkg?.PackageName ?? "Gói cước";

                // Hủy các gói cũ đã hết hạn/đang hoạt động trước đó nếu tổ chức đăng ký gói mới
                var otherActiveSubs = await _db.Subscriptions
                    .Where(s => s.OrganizationId == org.Id && s.Id != subscription.Id && !s.IsDeleted && s.Status == "Đang hoạt động")
                    .ToListAsync(ct);
                foreach (var oldSub in otherActiveSubs)
                {
                    oldSub.Status = "Đã hủy";
                    oldSub.UpdatedAt = now;
                }

                subscription.StartDate = now;
                subscription.EndDate = now.AddMonths(durationMonths);
                subscription.Status = "Đang hoạt động";
                subscription.ActualPrice = invoice.AmountDue;
                subscription.UpdatedAt = now;

                newEndDate = subscription.EndDate;
                emailTemplateCode = "EML-01";
            }
            else if (invoice.TransactionType == "Gia hạn")
            {
                var pkg = subscription.PackageId.HasValue
                    ? await _db.Packages.AsNoTracking().FirstOrDefaultAsync(p => p.Id == subscription.PackageId.Value, ct)
                    : null;
                var durationMonths = pkg?.DurationMonths ?? 1;
                packageName = pkg?.PackageName ?? "Gói cước";

                var baseDate = subscription.EndDate > now ? subscription.EndDate : now;
                subscription.EndDate = baseDate.AddMonths(durationMonths);
                subscription.Status = "Đang hoạt động";
                subscription.ActualPrice = invoice.AmountDue;
                subscription.UpdatedAt = now;

                newEndDate = subscription.EndDate;
                emailTemplateCode = "EML-02";
                isRenewal = true;
            }
            else if (invoice.TransactionType is "Nâng cấp" or "Hạ cấp")
            {
                var pendingChange = await _db.SubscriptionChanges
                    .Where(c => c.SubscriptionId == subscription.Id && !c.IsDeleted && c.Status == StatusPending)
                    .OrderByDescending(c => c.CreatedAt)
                    .FirstOrDefaultAsync(ct);

                if (pendingChange == null || !pendingChange.NewPackageId.HasValue)
                    return ApiResponse<InvoiceResponseDto>.Fail("Không tìm thấy yêu cầu đổi gói chờ thanh toán tương ứng.");

                var newPkg = await _db.Packages.AsNoTracking()
                    .FirstOrDefaultAsync(p => p.Id == pendingChange.NewPackageId.Value && !p.IsDeleted, ct);
                if (newPkg == null)
                    return ApiResponse<InvoiceResponseDto>.Fail("Gói cước đích không còn tồn tại.");

                packageName = newPkg.PackageName;
                subscription.PackageId = newPkg.Id;
                subscription.CustomPackageName = null;
                subscription.CustomStorageGB = null;
                subscription.CustomMaxDevices = null;
                subscription.CustomDurationMonths = null;
                subscription.CustomPrice = null;
                subscription.StartDate = now;
                subscription.EndDate = now.AddMonths(newPkg.DurationMonths).AddDays(pendingChange.BonusDays);
                subscription.Status = "Đang hoạt động";
                subscription.ActualPrice = invoice.AmountDue;
                subscription.UpdatedAt = now;

                pendingChange.Status = "Đã áp dụng";
                pendingChange.UpdatedAt = now;

                newEndDate = subscription.EndDate;
                emailTemplateCode = "EML-03";
            }

            org.Status = "Còn hạn";
            org.UpdatedAt = now;

            invoice.Status = StatusPaid;
            invoice.PaidAt = now;
            if (!string.IsNullOrWhiteSpace(dto?.PaymentMethod))
                invoice.PaymentMethod = dto.PaymentMethod.Trim();
            if (!string.IsNullOrWhiteSpace(dto?.Notes))
            {
                var merged = string.IsNullOrWhiteSpace(invoice.Notes)
                    ? dto.Notes.Trim()
                    : $"{invoice.Notes} | Admin xác nhận: {dto.Notes.Trim()}";
                invoice.Notes = merged.Length > 1000 ? merged[..1000] : merged;
            }
            invoice.UpdatedAt = now;

            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        // Gửi Email & Thông báo In-App sau khi Commit thành công
        try
        {
            var values = new Dictionary<string, string>
            {
                ["OrganizationName"] = orgName,
                ["PackageName"] = packageName,
                ["EndDate"] = newEndDate.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy")
            };

            await _notifications.SendEmailTemplateAsync(emailTemplateCode, invoice.OrganizationId, values, ct);

            if (isRenewal)
            {
                await _notifications.EmitToSystemAdminsAsync("NTF-12", values, invoice.OrganizationId, ct);
            }

            // Gửi thông báo In-App cho Admin tổ chức
            var orgAdminIds = await (from u in _db.Users.AsNoTracking()
                                     join ur in _db.UserRoles.AsNoTracking() on u.Id equals ur.UserId
                                     join r in _db.Roles.AsNoTracking() on ur.RoleId equals r.Id
                                     where u.OrganizationId == invoice.OrganizationId && u.FacilityId == null
                                           && u.IsActive && !u.IsDeleted && !ur.IsDeleted && !r.IsDeleted
                                           && r.RoleCode == "ADMINISTRATOR"
                                     select u.Id).Distinct().ToListAsync(ct);

            foreach (var adminId in orgAdminIds)
            {
                await _notifications.CreateAsync(
                    "USR-INV-PAID",
                    "Thanh toán thành công",
                    $"Hóa đơn {invoice.InvoiceCode} ({invoice.TransactionType} - gói {packageName}) đã được xác nhận thanh toán thành công. Hiệu lực đến {values["EndDate"]}.",
                    invoice.OrganizationId,
                    targetUserId: adminId,
                    cancellationToken: ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Đã xác nhận thanh toán hóa đơn {InvoiceId} nhưng gửi email/thông báo thất bại.", invoice.Id);
        }

        var result = (await MapToDtosAsync(new List<Invoice> { invoice }, ct))[0];
        return ApiResponse<InvoiceResponseDto>.Ok(result, "Xác nhận thanh toán thành công và đã kích hoạt gói cước.");
    }

    public async Task<ApiResponse<InvoiceResponseDto>> CancelAsync(
        Guid id,
        InvoiceCancelDto? dto,
        UserScopeContext scope,
        CancellationToken ct = default)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            var invoice = await _db.Invoices.FirstOrDefaultAsync(i => i.Id == id && !i.IsDeleted, ct);
            if (invoice == null)
                return ApiResponse<InvoiceResponseDto>.Fail("Không tìm thấy hóa đơn.");

            if (!scope.IsSystemAdministrator)
            {
                if (scope.OrganizationId != invoice.OrganizationId || scope.FacilityId.HasValue)
                    return ApiResponse<InvoiceResponseDto>.Fail("Bạn không có quyền hủy hóa đơn này.");
            }

            if (invoice.Status == StatusPaid)
                return ApiResponse<InvoiceResponseDto>.Fail("Hóa đơn đã thanh toán thành công, không thể hủy.");

            if (invoice.Status == StatusCanceled)
                return ApiResponse<InvoiceResponseDto>.Fail("Hóa đơn đã được hủy trước đó.");

            var now = DateTimeOffset.UtcNow;
            invoice.Status = StatusCanceled;
            if (!string.IsNullOrWhiteSpace(dto?.Reason))
            {
                var merged = string.IsNullOrWhiteSpace(invoice.Notes)
                    ? $"Lý do hủy: {dto.Reason.Trim()}"
                    : $"{invoice.Notes} | Lý do hủy: {dto.Reason.Trim()}";
                invoice.Notes = merged.Length > 1000 ? merged[..1000] : merged;
            }
            invoice.UpdatedAt = now;

            if (invoice.TransactionType == "Đăng ký mới")
            {
                var pendingSub = await _db.Subscriptions.FirstOrDefaultAsync(
                    s => s.Id == invoice.SubscriptionId && !s.IsDeleted && s.Status == StatusPending, ct);
                if (pendingSub != null)
                {
                    pendingSub.Status = StatusCanceled;
                    pendingSub.UpdatedAt = now;
                }
            }
            else if (invoice.TransactionType is "Nâng cấp" or "Hạ cấp")
            {
                var pendingChanges = await _db.SubscriptionChanges
                    .Where(c => c.SubscriptionId == invoice.SubscriptionId && !c.IsDeleted && c.Status == StatusPending)
                    .ToListAsync(ct);
                foreach (var change in pendingChanges)
                {
                    change.Status = StatusCanceled;
                    change.UpdatedAt = now;
                }
            }

            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            var result = (await MapToDtosAsync(new List<Invoice> { invoice }, ct))[0];
            return ApiResponse<InvoiceResponseDto>.Ok(result, "Đã hủy hóa đơn thành công.");
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<(string RspCode, string Message, InvoiceResponseDto? Invoice)> ConfirmPaymentByGatewayAsync(
        string invoiceCode,
        decimal paidAmountVnd,
        string paymentMethod,
        string? gatewayTransactionNo,
        string? bankCode,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(invoiceCode))
            return ("01", "Order not found", null);

        var normalizedCode = invoiceCode.Trim();
        var existing = await _db.Invoices.AsNoTracking()
            .FirstOrDefaultAsync(i => i.InvoiceCode == normalizedCode && !i.IsDeleted, ct);

        if (existing == null)
            return ("01", "Order not found", null);

        if (Math.Abs(existing.AmountDue - paidAmountVnd) >= 1m)
            return ("04", "Invalid amount", null);

        if (existing.Status == StatusPaid)
        {
            var paidDto = (await MapToDtosAsync(new List<Invoice> { existing }, ct))[0];
            return ("02", "Order already confirmed", paidDto);
        }

        if (existing.Status == StatusCanceled)
            return ("02", "Order already canceled", null);

        var noteParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(gatewayTransactionNo)) noteParts.Add($"Mã GD {paymentMethod}: {gatewayTransactionNo}");
        if (!string.IsNullOrWhiteSpace(bankCode)) noteParts.Add($"Ngân hàng: {bankCode}");

        var systemScope = new UserScopeContext(null, null, null, true);
        var confirmResult = await ConfirmPaymentAsync(
            existing.Id,
            new InvoiceConfirmDto
            {
                PaymentMethod = paymentMethod,
                Notes = noteParts.Count > 0 ? string.Join(" | ", noteParts) : $"Tự động xác nhận qua {paymentMethod}"
            },
            systemScope,
            ct);

        if (!confirmResult.Success)
        {
            // Kiểm tra lại trường hợp IPN và Return chạy đồng thời (race condition)
            var recheck = await _db.Invoices.AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == existing.Id && !i.IsDeleted, ct);
            if (recheck?.Status == StatusPaid)
            {
                var paidDto = (await MapToDtosAsync(new List<Invoice> { recheck }, ct))[0];
                return ("02", "Order already confirmed", paidDto);
            }
            return ("99", confirmResult.Message, null);
        }

        return ("00", "Confirm Success", confirmResult.Data);
    }

    private async Task<List<InvoiceResponseDto>> MapToDtosAsync(List<Invoice> invoices, CancellationToken ct)
    {
        if (invoices.Count == 0) return new List<InvoiceResponseDto>();

        var orgIds = invoices.Select(i => i.OrganizationId).Distinct().ToList();
        var subIds = invoices.Select(i => i.SubscriptionId).Distinct().ToList();

        var orgMap = await _db.Organizations.AsNoTracking()
            .Where(o => orgIds.Contains(o.Id))
            .ToDictionaryAsync(o => o.Id, o => o.OrganizationName, ct);

        var subMap = await _db.Subscriptions.AsNoTracking()
            .Where(s => subIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, s => s.PackageId, ct);

        var changeMap = await _db.SubscriptionChanges.AsNoTracking()
            .Where(c => subIds.Contains(c.SubscriptionId) && !c.IsDeleted)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync(ct);

        var packageIds = subMap.Values.Where(x => x.HasValue).Select(x => x!.Value)
            .Concat(changeMap.Where(c => c.NewPackageId.HasValue).Select(c => c.NewPackageId!.Value))
            .Distinct()
            .ToList();

        var pkgMap = await _db.Packages.AsNoTracking()
            .Where(p => packageIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, p => new { p.PackageCode, p.PackageName }, ct);

        var bankName = _configuration["Billing:BankName"] ?? "Vietcombank (VCB)";
        var accountNumber = _configuration["Billing:AccountNumber"] ?? "1029384756";
        var accountHolder = _configuration["Billing:AccountHolder"] ?? "CONG TY CO PHAN ALTA MEDIA";

        var list = new List<InvoiceResponseDto>(invoices.Count);
        foreach (var inv in invoices)
        {
            Guid? targetPkgId = subMap.GetValueOrDefault(inv.SubscriptionId);
            int bonusDays = 0;

            if (inv.TransactionType is "Nâng cấp" or "Hạ cấp")
            {
                var matchedChange = changeMap.FirstOrDefault(c =>
                    c.SubscriptionId == inv.SubscriptionId
                    && c.AmountDue == inv.AmountDue
                    && Math.Abs((c.CreatedAt - inv.CreatedAt).TotalMinutes) < 5);

                if (matchedChange != null)
                {
                    targetPkgId = matchedChange.NewPackageId ?? targetPkgId;
                    bonusDays = matchedChange.BonusDays;
                }
            }

            var pkgInfo = targetPkgId.HasValue ? pkgMap.GetValueOrDefault(targetPkgId.Value) : null;

            list.Add(new InvoiceResponseDto
            {
                Id = inv.Id,
                InvoiceCode = inv.InvoiceCode,
                OrganizationId = inv.OrganizationId,
                OrganizationName = orgMap.GetValueOrDefault(inv.OrganizationId) ?? string.Empty,
                SubscriptionId = inv.SubscriptionId,
                TargetPackageId = targetPkgId,
                TargetPackageCode = pkgInfo?.PackageCode,
                TargetPackageName = pkgInfo?.PackageName,
                Amount = inv.Amount,
                Discount = inv.Discount,
                AmountDue = inv.AmountDue,
                BonusDays = bonusDays,
                Status = inv.Status,
                TransactionType = inv.TransactionType,
                PaidAt = inv.PaidAt,
                PaymentMethod = inv.PaymentMethod,
                Notes = inv.Notes,
                CreatedAt = inv.CreatedAt,
                UpdatedAt = inv.UpdatedAt,
                PaymentInstruction = inv.Status is StatusPending or StatusProcessing
                    ? new BankTransferInstructionDto
                    {
                        BankName = bankName,
                        AccountNumber = accountNumber,
                        AccountHolder = accountHolder,
                        TransferContent = inv.InvoiceCode,
                        AmountDue = inv.AmountDue
                    }
                    : null
            });
        }

        return list;
    }

    private static (decimal Amount, decimal Discount, decimal AmountDue, int BonusDays, string TransactionType)
        CalculateQuote(decimal oldTotal, int oldDays, DateTimeOffset start, DateTimeOffset effectiveAt, decimal newTotal, int newDays)
    {
        var amount = RoundMoney(newTotal);
        if (oldDays <= 0 || newDays <= 0) return (amount, 0m, amount, 0, "Nâng cấp");

        var offset = TimeSpan.FromHours(7);
        var usedDays = Math.Clamp((effectiveAt.ToOffset(offset).Date - start.ToOffset(offset).Date).Days, 0, oldDays);
        var credit = Math.Max(0m, oldTotal - usedDays * (oldTotal / oldDays));
        var oldDaily = oldTotal / oldDays;
        var newDaily = newTotal / newDays;

        if (newDaily < oldDaily)
        {
            var days = newDaily <= 0 ? 0 : (int)Math.Floor(credit / newDaily);
            return (amount, 0m, 0m, days, "Hạ cấp");
        }

        if (newDaily > oldDaily)
        {
            var discount = RoundMoney(credit);
            return (amount, discount, RoundMoney(Math.Max(0m, amount - discount)), 0, "Nâng cấp");
        }

        return (amount, 0m, amount, 0, "Nâng cấp");
    }

    private static decimal RoundMoney(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
