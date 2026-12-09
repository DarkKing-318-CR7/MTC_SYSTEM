using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MTC_System.Common;
using MTC_System.Data;
using MTC_System.DTOs;
using MTC_System.Models;

namespace MTC_System.Services
{
    /// <summary>
    /// Khóa cấu hình dùng chung (trước đây bị lặp ở SystemSettingService và BroadcastScheduleConflictService).
    /// </summary>
    internal static class SystemSettingKeys
    {
        public const string BroadcastMode = "BROADCAST_MODE";
        public const string Timezone = "TIMEZONE";
        public const string UserSettingPrefix = "USER_SETTING_";

        public const string DefaultBroadcastMode = "Phát theo cơ sở";
        public const string DeviceBroadcastMode = "Phát theo thiết bị";
        public const string UtcTimezone = "UTC";
    }

    public class SystemSettingService : ISystemSettingService
    {
        private readonly MyDbContext _context;
        private readonly ILogger<SystemSettingService>? _logger;

        public SystemSettingService(MyDbContext context, ILogger<SystemSettingService>? logger = null)
        {
            _context = context;
            _logger = logger;
        }

        // callerOrganizationId lấy từ token. Nếu có giá trị và không phải system admin thì phải trùng organizationId.
        private static bool CanAccessOrganization(Guid organizationId, Guid? callerOrganizationId, bool isSystemAdmin) =>
            isSystemAdmin || !callerOrganizationId.HasValue || callerOrganizationId.Value == organizationId;

        public async Task<ApiResponse<List<SystemSettingResponseDto>>> GetByOrganizationAsync(
            Guid organizationId,
            Guid? callerOrganizationId = null,
            bool isSystemAdmin = false)
        {
            if (!CanAccessOrganization(organizationId, callerOrganizationId, isSystemAdmin))
                return ApiResponse<List<SystemSettingResponseDto>>.Fail("Bạn không có quyền xem thiết lập của tổ chức này!");

            // Không trả cấu hình cá nhân (USER_SETTING_*) của người dùng khác.
            var settings = await _context.SystemSettings
                .AsNoTracking()
                .Where(s => s.OrganizationId == organizationId && !s.IsDeleted &&
                            !s.SettingKey.StartsWith(SystemSettingKeys.UserSettingPrefix))
                .Select(s => new SystemSettingResponseDto
                {
                    Id = s.Id,
                    OrganizationId = s.OrganizationId,
                    SettingKey = s.SettingKey,
                    SettingValue = s.SettingKey == SystemSettingKeys.Timezone ? SystemSettingKeys.UtcTimezone : s.SettingValue,
                    Description = s.Description
                })
                .ToListAsync();

            return ApiResponse<List<SystemSettingResponseDto>>.Ok(settings);
        }

        public async Task<ApiResponse<OrganizationBroadcastSettingDto>> GetBroadcastSettingAsync(
            Guid organizationId,
            Guid? requestingFacilityId = null,
            bool isSystemAdmin = false,
            Guid? callerOrganizationId = null)
        {
            // QUY TẮC: "Chỉ hiển thị ở cấp Tổ chức cao nhất và áp dụng cho toàn bộ tổ chức"
            if (requestingFacilityId.HasValue && !isSystemAdmin)
            {
                return ApiResponse<OrganizationBroadcastSettingDto>.Fail(
                    "Thiết lập hệ thống chỉ hiển thị ở cấp Tổ chức cao nhất và áp dụng cho toàn bộ tổ chức. Tài khoản cấp cơ sở không có quyền truy cập!");
            }

            if (!CanAccessOrganization(organizationId, callerOrganizationId, isSystemAdmin))
                return ApiResponse<OrganizationBroadcastSettingDto>.Fail("Bạn không có quyền xem thiết lập của tổ chức này!");

            var org = await _context.Organizations.AsNoTracking().FirstOrDefaultAsync(o => o.Id == organizationId && !o.IsDeleted);
            if (org == null)
            {
                return ApiResponse<OrganizationBroadcastSettingDto>.Fail("Tổ chức không tồn tại!");
            }

            var broadcastMode = await _context.SystemSettings
                .AsNoTracking()
                .Where(s => s.OrganizationId == organizationId && !s.IsDeleted &&
                           s.SettingKey == SystemSettingKeys.BroadcastMode)
                .Select(s => s.SettingValue)
                .FirstOrDefaultAsync();

            var result = new OrganizationBroadcastSettingDto
            {
                OrganizationId = org.Id,
                OrganizationName = org.OrganizationName,
                BroadcastMode = broadcastMode ?? SystemSettingKeys.DefaultBroadcastMode,
                Timezone = SystemSettingKeys.UtcTimezone,
                IsRootOrganizationLevel = true,
                CanEdit = true
            };

            return ApiResponse<OrganizationBroadcastSettingDto>.Ok(result);
        }

        public async Task<ApiResponse<OrganizationBroadcastSettingDto>> UpdateBroadcastSettingAsync(
            Guid organizationId,
            OrganizationBroadcastSettingDto dto,
            Guid? requestingFacilityId = null,
            bool isSystemAdmin = false,
            Guid? callerOrganizationId = null)
        {
            // QUY TẮC: "Chỉ hiển thị ở cấp Tổ chức cao nhất và áp dụng cho toàn bộ tổ chức"
            if (requestingFacilityId.HasValue && !isSystemAdmin)
            {
                return ApiResponse<OrganizationBroadcastSettingDto>.Fail(
                    "Thiết lập hệ thống chỉ được phép cấu hình ở cấp Tổ chức cao nhất. Tài khoản cấp cơ sở không có quyền cập nhật!");
            }

            // Chỉ được cập nhật thiết lập của chính tổ chức mình (trừ system admin).
            if (!CanAccessOrganization(organizationId, callerOrganizationId, isSystemAdmin))
                return ApiResponse<OrganizationBroadcastSettingDto>.Fail("Bạn không có quyền cập nhật thiết lập của tổ chức này!");

            var org = await _context.Organizations.FirstOrDefaultAsync(o => o.Id == organizationId && !o.IsDeleted);
            if (org == null)
            {
                return ApiResponse<OrganizationBroadcastSettingDto>.Fail("Tổ chức không tồn tại!");
            }

            var rawMode = dto.BroadcastMode?.Trim() ?? string.Empty;
            string normalizedMode;
            if (rawMode.Equals(SystemSettingKeys.DefaultBroadcastMode, StringComparison.OrdinalIgnoreCase))
            {
                normalizedMode = SystemSettingKeys.DefaultBroadcastMode;
            }
            else if (rawMode.Equals(SystemSettingKeys.DeviceBroadcastMode, StringComparison.OrdinalIgnoreCase))
            {
                normalizedMode = SystemSettingKeys.DeviceBroadcastMode;
            }
            else
            {
                return ApiResponse<OrganizationBroadcastSettingDto>.Fail(
                    "Chế độ tạo bản tin không hợp lệ! Chỉ chấp nhận 'Phát theo cơ sở' hoặc 'Phát theo thiết bị'.");
            }

            var modeSetting = await _context.SystemSettings
                .FirstOrDefaultAsync(s => s.OrganizationId == organizationId && s.SettingKey == SystemSettingKeys.BroadcastMode && !s.IsDeleted);
            var tzSetting = await _context.SystemSettings
                .FirstOrDefaultAsync(s => s.OrganizationId == organizationId && s.SettingKey == SystemSettingKeys.Timezone && !s.IsDeleted);

            var currentMode = modeSetting?.SettingValue ?? SystemSettingKeys.DefaultBroadcastMode;
            bool modeChanged = !string.Equals(currentMode, normalizedMode, StringComparison.Ordinal);

            if (modeChanged)
            {
                var now = DateTimeOffset.UtcNow;
                bool hasActiveBroadcasts = await _context.Broadcasts.AsNoTracking().AnyAsync(b =>
                    b.OrganizationId == organizationId && !b.IsDeleted &&
                    (b.Status == "Chờ duyệt" || Broadcast.ApprovedStatuses.Contains(b.Status)) &&
                    b.Schedules.Any(s => !s.IsDeleted && s.EndDate >= now));
                if (hasActiveBroadcasts)
                {
                    return ApiResponse<OrganizationBroadcastSettingDto>.Fail(
                        "Không thể đổi chế độ tạo bản tin khi tổ chức còn bản tin Chờ duyệt/Đã duyệt chưa kết thúc. " +
                        "Hãy hủy hoặc chờ các bản tin này kết thúc trước.");
                }
            }

            // 1. Cập nhật BROADCAST_MODE
            if (modeSetting == null)
            {
                _context.SystemSettings.Add(new SystemSetting
                {
                    OrganizationId = organizationId,
                    SettingKey = SystemSettingKeys.BroadcastMode,
                    SettingValue = normalizedMode,
                    Description = "Chế độ tạo bản tin: Phát theo cơ sở hoặc Phát theo thiết bị (Cấp tổ chức cao nhất)",
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }
            else
            {
                modeSetting.SettingValue = normalizedMode;
                modeSetting.UpdatedAt = DateTimeOffset.UtcNow;
            }

            // 2. Cập nhật TIMEZONE
            if (tzSetting == null)
            {
                _context.SystemSettings.Add(new SystemSetting
                {
                    OrganizationId = organizationId,
                    SettingKey = SystemSettingKeys.Timezone,
                    SettingValue = SystemSettingKeys.UtcTimezone,
                    Description = "Múi giờ chuẩn UTC của hệ thống",
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }
            else
            {
                tzSetting.SettingValue = SystemSettingKeys.UtcTimezone;
                tzSetting.Description = "Múi giờ chuẩn UTC của hệ thống";
                tzSetting.UpdatedAt = DateTimeOffset.UtcNow;
            }

            await _context.SaveChangesAsync();

            var updatedResult = new OrganizationBroadcastSettingDto
            {
                OrganizationId = org.Id,
                OrganizationName = org.OrganizationName,
                BroadcastMode = normalizedMode,
                Timezone = SystemSettingKeys.UtcTimezone,
                IsRootOrganizationLevel = true,
                CanEdit = true
            };

            return ApiResponse<OrganizationBroadcastSettingDto>.Ok(updatedResult, "Cập nhật thiết lập hệ thống tổ chức thành công");
        }

        public async Task<ApiResponse<UserPersonalSettingDto>> GetUserPersonalSettingAsync(Guid userId, Guid? callerUserId = null)
        {
            // Chỉ được xem cấu hình cá nhân của chính mình.
            if (callerUserId.HasValue && callerUserId.Value != userId)
                return ApiResponse<UserPersonalSettingDto>.Fail("Bạn chỉ được xem cấu hình cá nhân của chính mình!");

            var user = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId && !u.IsDeleted);
            if (user == null)
            {
                return ApiResponse<UserPersonalSettingDto>.Fail("Người dùng không tồn tại!");
            }

            var displayName = !string.IsNullOrWhiteSpace(user.FullName) ? user.FullName : user.Username;

            var settingKey = $"{SystemSettingKeys.UserSettingPrefix}{userId}";
            var setting = await _context.SystemSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.SettingKey == settingKey && !s.IsDeleted);

            if (setting != null && !string.IsNullOrWhiteSpace(setting.SettingValue))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<UserPersonalSettingDto>(setting.SettingValue);
                    if (parsed != null)
                    {
                        parsed.UserId = userId;
                        parsed.Username = displayName;
                        parsed.Timezone = SystemSettingKeys.UtcTimezone;
                        return ApiResponse<UserPersonalSettingDto>.Ok(parsed);
                    }
                }
                catch (JsonException error)
                {
                    // Dữ liệu cấu hình hỏng: ghi log và dùng giá trị mặc định thay vì nuốt lỗi âm thầm.
                    _logger?.LogWarning(error, "Cấu hình cá nhân của người dùng {UserId} không đọc được, dùng mặc định.", userId);
                }
            }

            return ApiResponse<UserPersonalSettingDto>.Ok(new UserPersonalSettingDto
            {
                UserId = userId,
                Username = displayName,
                Timezone = SystemSettingKeys.UtcTimezone,
                BroadcastViewMode = "Table"
            });
        }

        public async Task<ApiResponse<UserPersonalSettingDto>> UpdateUserPersonalSettingAsync(UserPersonalSettingDto dto, Guid? callerUserId = null)
        {
            // Không cho sửa cấu hình cá nhân của người khác.
            if (callerUserId.HasValue && callerUserId.Value != dto.UserId)
                return ApiResponse<UserPersonalSettingDto>.Fail("Bạn chỉ được cập nhật cấu hình cá nhân của chính mình!");

            var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == dto.UserId && !u.IsDeleted);
            if (user == null)
            {
                return ApiResponse<UserPersonalSettingDto>.Fail("Người dùng không tồn tại!");
            }

            // Chuẩn hóa chế độ xem bản tin: dạng bảng / dạng lịch
            var rawViewMode = dto.BroadcastViewMode?.Trim() ?? "Table";
            string normalizedViewMode;

            if (rawViewMode.Equals("Table", StringComparison.OrdinalIgnoreCase) ||
                rawViewMode.Equals("Bảng", StringComparison.OrdinalIgnoreCase) ||
                rawViewMode.Equals("Dạng bảng", StringComparison.OrdinalIgnoreCase) ||
                rawViewMode.Equals("Grid", StringComparison.OrdinalIgnoreCase))
            {
                normalizedViewMode = "Table";
            }
            else if (rawViewMode.Equals("Calendar", StringComparison.OrdinalIgnoreCase) ||
                     rawViewMode.Equals("Lịch", StringComparison.OrdinalIgnoreCase) ||
                     rawViewMode.Equals("Dạng lịch", StringComparison.OrdinalIgnoreCase))
            {
                normalizedViewMode = "Calendar";
            }
            else
            {
                return ApiResponse<UserPersonalSettingDto>.Fail(
                    "Chế độ xem bản tin không hợp lệ! Chỉ chấp nhận dạng bảng ('Table' / 'Dạng bảng') hoặc dạng lịch ('Calendar' / 'Dạng lịch').");
            }

            dto.BroadcastViewMode = normalizedViewMode;
            dto.Timezone = SystemSettingKeys.UtcTimezone;

            var orgId = user.OrganizationId ?? Guid.Empty;
            if (orgId == Guid.Empty)
            {
                // Tài khoản cấp hệ thống không thuộc tổ chức nào: dùng tổ chức đầu tiên theo thứ tự cố định (không còn ngẫu nhiên).
                var firstOrg = await _context.Organizations.AsNoTracking()
                    .Where(o => !o.IsDeleted).OrderBy(o => o.Id).FirstOrDefaultAsync();
                if (firstOrg != null) orgId = firstOrg.Id;
            }

            var settingKey = $"{SystemSettingKeys.UserSettingPrefix}{dto.UserId}";
            var displayName = user.FullName ?? user.Username;
            var jsonValue = JsonSerializer.Serialize(new UserPersonalSettingDto
            {
                UserId = dto.UserId,
                Username = displayName,
                Timezone = SystemSettingKeys.UtcTimezone,
                BroadcastViewMode = normalizedViewMode
            });

            var setting = await _context.SystemSettings
                .FirstOrDefaultAsync(s => s.SettingKey == settingKey && !s.IsDeleted);

            if (setting == null)
            {
                _context.SystemSettings.Add(new SystemSetting
                {
                    OrganizationId = orgId,
                    SettingKey = settingKey,
                    SettingValue = jsonValue,
                    Description = $"Cấu hình cá nhân người dùng {user.Username} (Múi giờ & Chế độ xem bản tin)",
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }
            else
            {
                setting.SettingValue = jsonValue;
                setting.UpdatedAt = DateTimeOffset.UtcNow;
            }

            await _context.SaveChangesAsync();

            dto.Username = displayName;
            return ApiResponse<UserPersonalSettingDto>.Ok(dto, "Cập nhật cấu hình cá nhân thành công");
        }

        public Task<ApiResponse<List<TimezoneItemDto>>> GetAvailableTimezonesAsync()
        {
            var timezones = new List<TimezoneItemDto>
            {
                new() { Id = SystemSettingKeys.UtcTimezone, DisplayName = "(UTC+00:00) Coordinated Universal Time", UtcOffset = "+00:00" }
            };

            return Task.FromResult(ApiResponse<List<TimezoneItemDto>>.Ok(timezones));
        }
    }
}
