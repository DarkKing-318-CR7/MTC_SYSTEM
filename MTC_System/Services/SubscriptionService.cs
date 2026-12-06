using Microsoft.EntityFrameworkCore;
using MTC_System.Common;
using MTC_System.Data;
using MTC_System.DTOs.Subscriptions;
using MTC_System.Models;
using MTC_System.Services.Notifications;

namespace MTC_System.Services
{
    public class SubscriptionService : ISubscriptionService
    {
        private readonly MyDbContext _context;
        private readonly INotificationService _notifications;
        private readonly ILogger<SubscriptionService> _logger;

        public SubscriptionService(MyDbContext context, INotificationService notifications, ILogger<SubscriptionService> logger)
        {
            _context = context;
            _notifications = notifications;
            _logger = logger;
        }

        public async Task<ApiResponse<List<SubscriptionResponseDto>>> GetAllAsync()
        {
            var subscriptions = await _context.Subscriptions
                .AsNoTracking()
                .Where(s => !s.IsDeleted)
                .OrderByDescending(s => s.CreatedAt)
                .Select(s => new SubscriptionResponseDto
                {
                    Id = s.Id,
                    OrganizationId = s.OrganizationId,
                    PackageId = s.PackageId,
                    StartDate = s.StartDate,
                    EndDate = s.EndDate,
                    Status = s.Status,
                    AutoRenew = s.AutoRenew,
                    ActualPrice = s.ActualPrice,
                    Notes = s.Notes,
                    CreatedAt = s.CreatedAt,
                    UpdatedAt = s.UpdatedAt
                })
                .ToListAsync();

            return ApiResponse<List<SubscriptionResponseDto>>.Ok(
                subscriptions, "Lấy danh sách đăng ký thành công");
        }

        public async Task<ApiResponse<SubscriptionResponseDto>> GetByIdAsync(Guid id)
        {
            var subscription = await _context.Subscriptions
                .AsNoTracking()
                .Where(s => s.Id == id && !s.IsDeleted)
                .Select(s => new SubscriptionResponseDto
                {
                    Id = s.Id,
                    OrganizationId = s.OrganizationId,
                    PackageId = s.PackageId,
                    StartDate = s.StartDate,
                    EndDate = s.EndDate,
                    Status = s.Status,
                    AutoRenew = s.AutoRenew,
                    ActualPrice = s.ActualPrice,
                    Notes = s.Notes,
                    CreatedAt = s.CreatedAt,
                    UpdatedAt = s.UpdatedAt
                })
                .FirstOrDefaultAsync();

            if (subscription == null)
            {
                return ApiResponse<SubscriptionResponseDto>.Fail(
                    "Không tìm thấy đăng ký");
            }

            return ApiResponse<SubscriptionResponseDto>.Ok(
                subscription, "Lấy thông tin đăng ký thành công");
        }

        public async Task<ApiResponse<SubscriptionResponseDto>> CreateAsync(
            SubscriptionCreateDto dto)
        {
            if (dto.EndDate <= dto.StartDate)
            {
                return ApiResponse<SubscriptionResponseDto>.Fail(
                    "Ngày kết thúc phải sau ngày bắt đầu");
            }

            var organizationExists = await _context.Organizations
                .AnyAsync(o => o.Id == dto.OrganizationId && !o.IsDeleted);

            if (!organizationExists)
            {
                return ApiResponse<SubscriptionResponseDto>.Fail(
                    "Tổ chức không tồn tại");
            }

            if (!dto.PackageId.HasValue)
                return ApiResponse<SubscriptionResponseDto>.Fail("Phai chon mot trong 3 goi dung luong mac dinh");

            var packageExists = await _context.Packages.AnyAsync(p => p.Id == dto.PackageId.Value &&
                !p.IsDeleted && !p.IsCustom && (p.PackageCode == "PKG-BASIC" || p.PackageCode == "PKG-STANDARD" || p.PackageCode == "PKG-ENTERPRISE") &&
                p.IsActive && dto.StartDate >= p.RegistrationStartsAt && dto.StartDate <= p.RegistrationEndsAt);
            if (!packageExists)
                return ApiResponse<SubscriptionResponseDto>.Fail("Goi mac dinh khong ton tai hoac dang dong dang ky");

            var subscription = new Subscription
            {
                OrganizationId = dto.OrganizationId,
                PackageId = dto.PackageId,
                StartDate = dto.StartDate.ToUniversalTime(),
                EndDate = dto.EndDate.ToUniversalTime(),
                Status = dto.Status,
                AutoRenew = dto.AutoRenew,
                CustomStorageGB = null,
                CustomMaxDevices = null,
                CustomDurationMonths = null,
                CustomPrice = null,
                CustomPackageName = null,
                ActualPrice = dto.ActualPrice,
                Notes = dto.Notes
            };

            _context.Subscriptions.Add(subscription);
            await _context.SaveChangesAsync();

            try
            {
                var orgName = await _context.Organizations.Where(o => o.Id == dto.OrganizationId).Select(o => o.OrganizationName).FirstOrDefaultAsync() ?? "Tổ chức";
                var packageName = await _context.Packages.Where(p => p.Id == dto.PackageId).Select(p => p.PackageName).FirstOrDefaultAsync() ?? "Gói cước";
                await _notifications.SendEmailTemplateAsync("EML-01", dto.OrganizationId, new Dictionary<string, string> { ["OrganizationName"] = orgName, ["PackageName"] = packageName });
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not send EML-01 after subscription creation {SubscriptionId}", subscription.Id); }

            return await GetByIdAsync(subscription.Id);
        }

        public async Task<ApiResponse<SubscriptionResponseDto>> UpdateAsync(
            Guid id,
            SubscriptionUpdateDto dto)
        {
            var subscription = await _context.Subscriptions
                .FirstOrDefaultAsync(s => s.Id == id && !s.IsDeleted);

            if (subscription == null)
            {
                return ApiResponse<SubscriptionResponseDto>.Fail(
                    "Không tìm thấy đăng ký");
            }

            var previousPackageId = subscription.PackageId;
            var previousEndDate = subscription.EndDate;
            var previousAutoRenew = subscription.AutoRenew;

            if (await _context.SubscriptionChanges.AnyAsync(x => x.SubscriptionId == id && x.Status == "Đã đặt" && !x.IsDeleted))
                return ApiResponse<SubscriptionResponseDto>.Fail("Thuê bao có lịch đổi gói đã đặt; hãy hủy lịch trước khi sửa");

            if (dto.EndDate <= dto.StartDate)
            {
                return ApiResponse<SubscriptionResponseDto>.Fail(
                    "Ngày kết thúc phải sau ngày bắt đầu");
            }

            if (!dto.PackageId.HasValue)
                return ApiResponse<SubscriptionResponseDto>.Fail("Phai chon mot trong 3 goi dung luong mac dinh");

            var packageExists = await _context.Packages.AnyAsync(p => p.Id == dto.PackageId.Value &&
                !p.IsDeleted && !p.IsCustom && (p.PackageCode == "PKG-BASIC" || p.PackageCode == "PKG-STANDARD" || p.PackageCode == "PKG-ENTERPRISE") &&
                p.IsActive && dto.StartDate >= p.RegistrationStartsAt && dto.StartDate <= p.RegistrationEndsAt);
            if (!packageExists)
                return ApiResponse<SubscriptionResponseDto>.Fail("Goi mac dinh khong ton tai hoac dang dong dang ky");


            subscription.PackageId = dto.PackageId;
            subscription.StartDate = dto.StartDate.ToUniversalTime();
            subscription.EndDate = dto.EndDate.ToUniversalTime();
            subscription.Status = dto.Status;
            if (dto.AutoRenew.HasValue) subscription.AutoRenew = dto.AutoRenew.Value;
            subscription.CustomStorageGB = null;
            subscription.CustomMaxDevices = null;
            subscription.CustomDurationMonths = null;
            subscription.CustomPrice = null;
            subscription.CustomPackageName = null;
            subscription.ActualPrice = dto.ActualPrice;
            subscription.Notes = dto.Notes;
            subscription.UpdatedAt = DateTimeOffset.UtcNow;

            await _context.SaveChangesAsync();

            try
            {
                var packageName = await _context.Packages.Where(p => p.Id == dto.PackageId).Select(p => p.PackageName).FirstOrDefaultAsync() ?? "Gói cước";
                var values = new Dictionary<string, string> { ["PackageName"] = packageName, ["EndDate"] = dto.EndDate.ToString("dd/MM/yyyy") };
                if (dto.EndDate > previousEndDate)
                {
                    var orgName = await _context.Organizations.Where(o => o.Id == subscription.OrganizationId).Select(o => o.OrganizationName).FirstOrDefaultAsync() ?? "Tổ chức";
                    values["OrganizationName"] = orgName;
                    await _notifications.EmitToSystemAdminsAsync("NTF-12", values, subscription.OrganizationId);
                    await _notifications.SendEmailTemplateAsync("EML-02", subscription.OrganizationId, values);
                }
                if (dto.PackageId != previousPackageId)
                    await _notifications.SendEmailTemplateAsync("EML-03", subscription.OrganizationId, values);
                if (dto.AutoRenew.HasValue && dto.AutoRenew.Value != previousAutoRenew)
                    await _notifications.SendEmailTemplateAsync(dto.AutoRenew.Value ? "EML-08" : "EML-07", subscription.OrganizationId, values);
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not send subscription transaction email for {SubscriptionId}", subscription.Id); }

            return await GetByIdAsync(subscription.Id);
        }

        public async Task<ApiResponse<bool>> DeleteAsync(Guid id)
        {
            var subscription = await _context.Subscriptions
                .FirstOrDefaultAsync(s => s.Id == id && !s.IsDeleted);

            if (subscription == null)
            {
                return ApiResponse<bool>.Fail("Không tìm thấy đăng ký");
            }

            subscription.IsDeleted = true;
            subscription.UpdatedAt = DateTimeOffset.UtcNow;

            await _context.SaveChangesAsync();

            return ApiResponse<bool>.Ok(true, "Xóa đăng ký thành công");
        }
    }
}
