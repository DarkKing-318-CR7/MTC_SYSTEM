using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MTC_System.Common;
using MTC_System.Data;
using MTC_System.DTOs;
using MTC_System.Models;
using MTC_System.Realtime;
using Npgsql;

namespace MTC_System.Services
{
    public class BroadcastService : IBroadcastService
    {
        private const int MaxPageSize = 100;
        private const int MaxReasonLength = 510;

        /// <summary>
        /// false: người tạo bản tin không được tự duyệt bản tin của chính mình (tách biệt người tạo / người duyệt).
        /// Đổi thành true nếu nghiệp vụ cho phép Administrator tự duyệt.
        /// </summary>
        private const bool AllowSelfApproval = false;

        private readonly MyDbContext _context;
        private readonly BroadcastScheduleConflictService _scheduleConflicts;
        private readonly BroadcastSchedulerHostedService? _scheduler;
        private readonly ILogger<BroadcastService>? _logger;

        public BroadcastService(
            MyDbContext context,
            BroadcastSchedulerHostedService? scheduler = null,
            ILogger<BroadcastService>? logger = null,
            BroadcastScheduleConflictService? scheduleConflicts = null)
        {
            _context = context;
            _scheduleConflicts = scheduleConflicts ?? new BroadcastScheduleConflictService(context);
            _scheduler = scheduler;
            _logger = logger;
        }

        // =========================================================
        // USR-BRD-01: XEM DANH SÁCH BẢN TIN (Tính toán phân quyền & Cha-Con)
        // =========================================================
        public async Task<ApiResponse<PagedResult<BroadcastListResponseDto>>> GetListAsync(
            Guid? facilityId,
            Guid? organizationId,
            string? status,
            string? broadcastType,
            string? search,
            int pageIndex = 1,
            int pageSize = 10,
            Guid? requestingFacilityId = null,
            Guid? deviceId = null,
            DateTimeOffset? startDateFrom = null,
            DateTimeOffset? startDateTo = null,
            string? broadcastForm = null,
            IReadOnlyCollection<Guid>? allowedFacilityIds = null)
        {
            bool hasFacility = facilityId.HasValue && facilityId.Value != Guid.Empty;
            bool hasOrganization = organizationId.HasValue && organizationId.Value != Guid.Empty;

            // Không trả bản tin của mọi tổ chức khi thiếu phạm vi truy vấn.
            if (allowedFacilityIds == null && !hasFacility && !hasOrganization)
                return ApiResponse<PagedResult<BroadcastListResponseDto>>.Fail("Thiếu phạm vi truy vấn (tổ chức hoặc cơ sở).");

            var query = _context.Broadcasts
                .AsNoTracking()
                .Where(b => !b.IsDeleted);

            if (allowedFacilityIds != null)
                query = query.Where(b => allowedFacilityIds.Contains(b.FacilityId));

            if (hasFacility)
                query = query.Where(b => b.FacilityId == facilityId!.Value);

            if (hasOrganization)
                query = query.Where(b => b.OrganizationId == organizationId!.Value);

            return await ListCoreAsync(query, status, broadcastType, search, deviceId, startDateFrom, startDateTo,
                broadcastForm, pageIndex, pageSize, requestingFacilityId, readOnlyView: false);
        }

        // =========================================================
        // USR-BRD-03: XEM THÔNG TIN BẢN TIN CHI TIẾT
        // =========================================================
        public async Task<ApiResponse<BroadcastDetailResponseDto>> GetByIdAsync(Guid id, Guid? requestingFacilityId = null)
        {
            var broadcast = await _context.Broadcasts
                .AsNoTracking()
                .Include(b => b.Schedules.Where(s => !s.IsDeleted))
                    .ThenInclude(s => s.TimeSlots.Where(t => !t.IsDeleted))
                .Include(b => b.Schedules.Where(s => !s.IsDeleted))
                    .ThenInclude(s => s.BroadcastDevices.Where(bd => !bd.IsDeleted))
                .FirstOrDefaultAsync(b => b.Id == id && !b.IsDeleted);

            if (broadcast == null)
            {
                return ApiResponse<BroadcastDetailResponseDto>.Fail("Không tìm thấy bản tin!");
            }

            // Chỉ cho xem bản tin của chính cơ sở, cơ sở cha (xem, không sửa) hoặc cơ sở con.
            var (allowedView, isFromParent) = await ResolveFacilityAccessAsync(requestingFacilityId, broadcast.FacilityId);
            if (!allowedView)
            {
                return ApiResponse<BroadcastDetailResponseDto>.Fail("Bạn không có quyền xem bản tin này!");
            }

            var facility = await _context.Facilities.AsNoTracking().FirstOrDefaultAsync(f => f.Id == broadcast.FacilityId);
            string? mediaName = null;
            if (broadcast.MediaId.HasValue)
            {
                var media = await _context.Media.AsNoTracking().FirstOrDefaultAsync(m => m.Id == broadcast.MediaId.Value);
                mediaName = media?.MediaName;
            }

            string? playlistName = null;
            int playlistDuration = 0;
            if (broadcast.PlaylistId.HasValue)
            {
                var pl = await _context.Playlists.AsNoTracking().FirstOrDefaultAsync(p => p.Id == broadcast.PlaylistId.Value);
                playlistName = pl?.PlaylistName;
                playlistDuration = pl?.TotalDurationSeconds ?? 0;
            }

            var templateName = await _context.Templates.AsNoTracking().Where(item => item.Id == broadcast.TemplateId)
                .Select(item => item.TemplateName).FirstOrDefaultAsync();

            var creatorName = broadcast.CreatedBy is Guid creatorId
                ? await _context.Users.AsNoTracking().Where(user => user.Id == creatorId)
                    .Select(user => user.FullName).SingleOrDefaultAsync()
                : null;

            var allDeviceIds = broadcast.Schedules
                .SelectMany(s => s.BroadcastDevices)
                .Select(bd => bd.DeviceId)
                .Distinct()
                .ToList();

            var devicesMap = await _context.Devices
                .AsNoTracking()
                .Where(d => allDeviceIds.Contains(d.Id))
                .ToDictionaryAsync(d => d.Id, d => (d.DeviceName, d.DeviceCode));

            bool isCurrentFacility = IsCurrentFacility(requestingFacilityId, broadcast.FacilityId);
            bool isPriority = IsPriority(broadcast);
            bool isDurationLocked = broadcast.ContentType == "Playlist";
            var flags = GetActionFlags(broadcast.Status, isPriority, isCurrentFacility && !isFromParent);

            var dto = new BroadcastDetailResponseDto
            {
                Id = broadcast.Id,
                BroadcastCode = broadcast.BroadcastCode,
                BroadcastName = broadcast.BroadcastName,
                Description = CleanDescription(broadcast.Description),
                BroadcastType = broadcast.BroadcastType,
                Priority = broadcast.Priority,
                Status = broadcast.Status,
                IsDurationLocked = isDurationLocked,
                RejectionReason = broadcast.RejectionReason,
                ContentType = broadcast.ContentType,
                MediaId = broadcast.MediaId,
                MediaName = mediaName,
                PlaylistId = broadcast.PlaylistId,
                PlaylistName = playlistName,
                TemplateId = broadcast.TemplateId,
                TemplateName = templateName,
                OrganizationId = broadcast.OrganizationId,
                FacilityId = broadcast.FacilityId,
                FacilityName = facility?.FacilityName,
                ApprovedAt = broadcast.ApprovedAt,
                ApprovedBy = broadcast.ApprovedBy,
                CreatedAt = broadcast.CreatedAt,
                CreatedBy = broadcast.CreatedBy,
                CreatedByName = NormalizeCreatorName(creatorName),
                UpdatedAt = broadcast.UpdatedAt,
                CanEdit = flags.CanEdit,
                CanDelete = flags.CanDelete,
                CanApprove = flags.CanApprove,
                CanReject = flags.CanReject,
                CanCancel = flags.CanCancel,
                CanPause = flags.CanPause,
                CanResume = flags.CanResume,
                IsFromParent = isFromParent,
                Schedules = broadcast.Schedules.Select(s => new BroadcastScheduleResponseDto
                {
                    Id = s.Id,
                    BroadcastId = s.BroadcastId,
                    StartDate = s.StartDate,
                    EndDate = s.EndDate,
                    Timezone = s.TimeZoneId ?? BroadcastTiming.ResolveScheduleTimeZone(s.LegacyTimeZoneId).Id,
                    TimeSlotsTimezone = BroadcastTiming.ResolveScheduleTimeZone(s.LegacyTimeZoneId).Id,
                    RepeatType = s.RepeatType,
                    RepeatDays = s.RepeatDays,
                    IsLocked = s.IsLocked,
                    TimeSlots = s.TimeSlots.Select(t => new BroadcastTimeSlotResponseDto
                    {
                        Id = t.Id,
                        BroadcastScheduleId = t.BroadcastScheduleId,
                        StartTime = t.StartTime,
                        EndTime = t.EndTime,
                        DurationSeconds = t.DurationSeconds,
                        RepeatCount = isDurationLocked ? RepeatCountOf(t.DurationSeconds, playlistDuration) : 1
                    }).ToList(),
                    Devices = s.BroadcastDevices.Select(bd => new BroadcastDeviceResponseDto
                    {
                        Id = bd.Id,
                        BroadcastScheduleId = bd.BroadcastScheduleId,
                        DeviceId = bd.DeviceId,
                        DeviceName = devicesMap.TryGetValue(bd.DeviceId, out var dInfo) ? dInfo.DeviceName : null,
                        DeviceCode = dInfo.DeviceCode,
                        DeviceStatus = bd.DeviceStatus,
                        IsPreempted = bd.IsPreempted,
                        PreemptedByBroadcastId = bd.PreemptedByBroadcastId
                    }).ToList()
                }).ToList()
            };

            return ApiResponse<BroadcastDetailResponseDto>.Ok(dto);
        }

        // =========================================================
        // USR-BRD-02: THÊM BẢN TIN
        // =========================================================
        public async Task<ApiResponse<BroadcastDetailResponseDto>> CreateAsync(CreateBroadcastDto dto, Guid creatorId)
        {
            ValidatePlayMode(dto.PlayMode);
            var creatorName = await RequireCreatorAsync(creatorId, dto.OrganizationId, dto.FacilityId);

            var facility = await _context.Facilities.FirstOrDefaultAsync(f => f.Id == dto.FacilityId && f.OrganizationId == dto.OrganizationId && !f.IsDeleted && f.IsActive);
            if (facility == null)
            {
                return ApiResponse<BroadcastDetailResponseDto>.Fail("Cơ sở trực thuộc không tồn tại hoặc đã bị xóa!");
            }

            var org = await _context.Organizations.FirstOrDefaultAsync(o => o.Id == dto.OrganizationId && !o.IsDeleted);
            if (org == null)
            {
                return ApiResponse<BroadcastDetailResponseDto>.Fail("Tổ chức không tồn tại hoặc đã bị xóa!");
            }

            // Bắt buộc có ít nhất 1 lịch phát (mỗi lịch cần ≥ 1 khung giờ, kiểm tra trong ValidateSchedule).
            if (dto.Schedules is null || !dto.Schedules.Any())
                throw DeviceModuleException.BadRequest("Bản tin phải có ít nhất một lịch phát.");

            bool isPriority = dto.Priority == 1 || dto.BroadcastType is "Ưu tiên" or "Khẩn cấp";
            var content = await ResolveContentAsync(dto.ContentType, dto.MediaId, dto.PlaylistId, dto.TemplateId,
                dto.OrganizationId, dto.FacilityId);
            var description = CleanDescription(dto.Description);

            string code = string.IsNullOrWhiteSpace(dto.BroadcastCode)
                ? $"BC-{DateTime.UtcNow:yyyyMMdd}-{Guid.NewGuid().ToString()[..6].ToUpper()}"
                : dto.BroadcastCode.Trim();

            var codeExists = await _context.Broadcasts.AnyAsync(b => b.BroadcastCode == code);
            if (codeExists)
            {
                return ApiResponse<BroadcastDetailResponseDto>.Fail($"Mã bản tin '{code}' đã tồn tại trong hệ thống!");
            }

            var broadcast = new Broadcast
            {
                BroadcastCode = code,
                BroadcastName = dto.BroadcastName.Trim(),
                Description = string.IsNullOrWhiteSpace(description) ? null : description,
                BroadcastType = isPriority ? (dto.BroadcastType == "Khẩn cấp" ? "Khẩn cấp" : "Ưu tiên") : "Thường",
                Priority = isPriority ? 1 : 2,
                AllowScheduleOverwrite = dto.Overwrite || dto.Schedules.Any(schedule => schedule.Overwrite),
                Status = "Chờ duyệt", // Mặc định khởi tạo luôn là "Chờ duyệt"
                ContentType = content.Type,
                MediaId = content.MediaId,
                PlaylistId = content.PlaylistId,
                TemplateId = content.TemplateId,
                OrganizationId = dto.OrganizationId,
                FacilityId = dto.FacilityId,
                CreatedBy = creatorId,
                CreatedAt = DateTimeOffset.UtcNow
            };

            foreach (var schedule in dto.Schedules)
                broadcast.Schedules.Add(await BuildScheduleAsync(broadcast, schedule, content.PlaylistDuration));

            // Các lịch trong cùng một bản tin không được chồng lấn nhau.
            EnsureNoInternalOverlap(broadcast.Schedules.ToList());

            _context.Broadcasts.Add(broadcast);
            AddAudit(broadcast, "CREATE", creatorId, after: AuditData(broadcast, creatorName));
            await NotifyApproversAsync(broadcast, creatorName, creatorId);
            await _context.SaveChangesAsync();

            return await GetByIdAsync(broadcast.Id);
        }

        // =========================================================
        // API CHECK CONFLICT TRƯỚC KHI TẠO (CONFLICT ENGINE API)
        // =========================================================
        public async Task<ApiResponse<ConflictCheckResultDto>> CheckConflictApiAsync(CheckConflictRequestDto dto)
        {
            var calendarZone = ResolveRequestedTimeZone(dto.Timezone);
            if (dto.StartDate.Year <= 1 || dto.EndDate.Year >= 9999 || dto.EndDate < dto.StartDate)
                throw DeviceModuleException.BadRequest("Khoảng ngày kiểm tra lịch không hợp lệ.");
            if (calendarZone is not null && dto.EndDate == dto.StartDate)
                throw DeviceModuleException.BadRequest("Lịch có múi giờ phải kết thúc sau thời điểm bắt đầu.");
            var broadcastMode = await _scheduleConflicts.GetBroadcastModeAsync(dto.OrganizationId);
            List<Guid> targetDeviceIds;

            if (broadcastMode == "Phát theo cơ sở")
            {
                targetDeviceIds = await _context.Devices
                    .AsNoTracking()
                    .Where(d => d.OrganizationId == dto.OrganizationId && d.FacilityId == dto.FacilityId && !d.IsDeleted)
                    .Select(d => d.Id)
                    .ToListAsync();
            }
            else
            {
                // Chỉ nhận thiết bị thuộc đúng tổ chức và chưa bị xóa.
                var requested = (dto.DeviceIds ?? new List<Guid>()).Where(id => id != Guid.Empty).Distinct().ToList();
                targetDeviceIds = await _context.Devices
                    .AsNoTracking()
                    .Where(d => requested.Contains(d.Id) && d.OrganizationId == dto.OrganizationId && !d.IsDeleted)
                    .Select(d => d.Id)
                    .ToListAsync();
            }

            var result = await _scheduleConflicts.CheckAsync(
                dto.OrganizationId,
                dto.FacilityId,
                targetDeviceIds,
                dto.StartDate,
                dto.EndDate,
                dto.RepeatType,
                dto.RepeatDays,
                dto.TimeSlots ?? [],
                dto.ExcludeBroadcastId,
                null,
                calendarZone: calendarZone);

            return ApiResponse<ConflictCheckResultDto>.Ok(result);
        }

        // =========================================================
        // USR-BRD-04: CHỈNH SỬA (Chỉ sửa bản tin Chờ duyệt, khóa thời lượng Playlist)
        // =========================================================
        public async Task<ApiResponse<BroadcastDetailResponseDto>> UpdateAsync(Guid id, UpdateBroadcastDto dto, Guid? requestingFacilityId = null, Guid? actorId = null)
        {
            var failure = await RunSerializableAsync<ApiResponse<BroadcastDetailResponseDto>?>(async () =>
            {
                var broadcast = await BroadcastsWithSchedules().FirstOrDefaultAsync(b => b.Id == id && !b.IsDeleted);
                if (broadcast == null)
                    return ApiResponse<BroadcastDetailResponseDto>.Fail("Không tìm thấy bản tin!");

                // KIỂM TRA QUY TẮC: "Chỉ sửa bản tin Chờ duyệt"
                if (broadcast.Status != "Chờ duyệt")
                    return ApiResponse<BroadcastDetailResponseDto>.Fail($"Không thể chỉnh sửa bản tin khi đang ở trạng thái '{broadcast.Status}'. Chỉ sửa bản tin 'Chờ duyệt'!");

                if (requestingFacilityId.HasValue && requestingFacilityId != broadcast.FacilityId)
                    return ApiResponse<BroadcastDetailResponseDto>.Fail("Chỉ được thao tác với bản tin thuộc cơ sở của mình.");

                ValidatePlayMode(dto.PlayMode);

                bool isPriority = dto.Priority == 1 || dto.BroadcastType == "Ưu tiên" || dto.BroadcastType == "Khẩn cấp";

                var content = await ResolveContentAsync(dto.ContentType, dto.MediaId, dto.PlaylistId, dto.TemplateId,
                    broadcast.OrganizationId, broadcast.FacilityId);
                var description = CleanDescription(dto.Description);
                int oldPlaylistDuration = await GetPlaylistDurationAsync(broadcast.PlaylistId);

                var before = AuditData(broadcast);
                broadcast.BroadcastName = dto.BroadcastName.Trim();
                broadcast.Description = string.IsNullOrWhiteSpace(description) ? null : description;
                broadcast.BroadcastType = isPriority ? (dto.BroadcastType == "Khẩn cấp" ? "Khẩn cấp" : "Ưu tiên") : "Thường";
                broadcast.Priority = isPriority ? 1 : 2;
                broadcast.ContentType = content.Type;
                broadcast.MediaId = content.MediaId;
                broadcast.PlaylistId = content.PlaylistId;
                broadcast.TemplateId = content.TemplateId;
                broadcast.UpdatedAt = DateTimeOffset.UtcNow;

                if (dto.Schedules is not null)
                {
                    if (!dto.Schedules.Any())
                        throw DeviceModuleException.BadRequest("Bản tin phải có ít nhất một lịch phát.");

                    // Thay toàn bộ lịch => cờ ghi đè được tính lại theo yêu cầu mới (có thể tắt).
                    broadcast.AllowScheduleOverwrite = dto.Schedules.Any(schedule => schedule.Overwrite);

                    var replacements = new List<BroadcastSchedule>();
                    foreach (var request in dto.Schedules)
                        replacements.Add(await BuildScheduleAsync(broadcast, request, content.PlaylistDuration));

                    EnsureNoInternalOverlap(replacements);

                    foreach (var schedule in broadcast.Schedules.ToList())
                        RemoveSchedule(schedule);
                    foreach (var replacement in replacements)
                        broadcast.Schedules.Add(replacement);
                    _context.BroadcastSchedules.AddRange(replacements);
                }
                else
                {
                    foreach (var schedule in broadcast.Schedules.Where(s => !s.IsDeleted))
                    {
                        var zone = BroadcastTiming.ResolveScheduleTimeZone(schedule.LegacyTimeZoneId);
                        var activeSlots = schedule.TimeSlots.Where(slot => !slot.IsDeleted).ToList();
                        ValidateSchedule(schedule.StartDate, schedule.EndDate,
                            activeSlots.Select(slot => (slot.StartTime, slot.EndTime)), isPriority, zone,
                            BroadcastTiming.ResolveCalendarTimeZone(schedule.TimeZoneId));

                        // Tính lại thời lượng thống nhất với cách hiển thị (làm tròn) và xử lý đổi loại nội dung.
                        foreach (var slot in activeSlots)
                        {
                            if (content.PlaylistDuration > 0)
                            {
                                int repetitions = oldPlaylistDuration > 0 ? RepeatCountOf(slot.DurationSeconds, oldPlaylistDuration) : 1;
                                slot.DurationSeconds = CalculateDuration(content.PlaylistDuration, repetitions);
                            }
                            else if (oldPlaylistDuration > 0)
                            {
                                // Đổi từ Playlist sang File/Template: bỏ thời lượng cũ của playlist.
                                slot.DurationSeconds = (int)IntervalOf(slot.StartTime, slot.EndTime).TotalSeconds;
                            }
                        }
                    }
                }

                AddAudit(broadcast, "UPDATE", actorId, before, AuditData(broadcast));
                await _context.SaveChangesAsync();
                return null;
            });

            if (failure != null)
                return failure;

            _context.ChangeTracker.Clear();
            return await GetByIdAsync(id, requestingFacilityId);
        }

        // =========================================================
        // USR-BRD-05: XÓA (Chỉ xóa bản tin Chờ duyệt, Từ chối duyệt hoặc Đã hủy)
        // =========================================================
        public async Task<ApiResponse<bool>> DeleteAsync(Guid id, Guid? requestingFacilityId = null, Guid? actorId = null)
        {
            var failure = await RunSerializableAsync<ApiResponse<bool>?>(async () =>
            {
                var broadcast = await BroadcastsWithSchedules().FirstOrDefaultAsync(b => b.Id == id && !b.IsDeleted);
                if (broadcast == null)
                    return ApiResponse<bool>.Fail("Không tìm thấy bản tin!");

                if (requestingFacilityId.HasValue && requestingFacilityId != broadcast.FacilityId)
                    return ApiResponse<bool>.Fail("Chỉ được thao tác với bản tin thuộc cơ sở của mình.");

                // KIỂM TRA QUY TẮC: "chỉ xóa bản tin Chờ duyệt, Từ chối duyệt, Đã hủy"
                if (!CanDeleteStatus(broadcast.Status))
                    return ApiResponse<bool>.Fail($"Không thể xóa bản tin đang ở trạng thái '{broadcast.Status}'. Chỉ xóa bản tin Chờ duyệt, Từ chối duyệt hoặc Đã hủy!");

                var before = AuditData(broadcast);
                broadcast.IsDeleted = true;
                broadcast.UpdatedAt = DateTimeOffset.UtcNow;
                foreach (var schedule in broadcast.Schedules.ToList())
                    RemoveSchedule(schedule);

                AddAudit(broadcast, "DELETE", actorId, before, null);
                await _context.SaveChangesAsync();
                return null;
            });

            return failure ?? ApiResponse<bool>.Ok(true, "Xóa bản tin thành công!");
        }

        // =========================================================
        // USR-BRD-06: DUYỆT (Kiểm tra lịch phát, bản tin ưu tiên đè tin trước)
        // actorId: lấy từ token của người gọi (controller truyền vào). Nếu null mới dùng dto.ApprovedBy.
        // =========================================================
        public async Task<ApiResponse<BroadcastDetailResponseDto>> ApproveAsync(
            Guid id, ApproveBroadcastDto dto, Guid? requestingFacilityId = null, Guid? actorId = null)
        {
            Guid? approver = actorId ?? dto.ApprovedBy;

            await RunSerializableAsync(async () =>
            {
                var broadcast = await BroadcastsWithSchedules().FirstOrDefaultAsync(b => b.Id == id && !b.IsDeleted)
                    ?? throw DeviceModuleException.NotFound("Không tìm thấy bản tin.");

                if (requestingFacilityId.HasValue && requestingFacilityId != broadcast.FacilityId)
                    throw DeviceModuleException.Forbidden("Chỉ được duyệt bản tin thuộc cơ sở của mình.");
                if (broadcast.Status != "Chờ duyệt")
                    throw DeviceModuleException.BadRequest("Chỉ duyệt bản tin Chờ duyệt.");

                // Người duyệt phải có vai trò Approver/Administrator, đúng tổ chức/cơ sở, không tự duyệt.
                await RequireApproverAsync(approver, broadcast, forbidSelf: true);

                // Bản tin phải có lịch hợp lệ.
                if (!broadcast.Schedules.Any() || broadcast.Schedules.Any(s => !s.TimeSlots.Any()))
                    throw DeviceModuleException.BadRequest("Bản tin chưa có lịch phát hoặc khung giờ hợp lệ.");

                // Không duyệt bản tin có toàn bộ lịch đã nằm trong quá khứ.
                if (broadcast.Schedules.All(s =>
                    IsExpired(s.EndDate, BroadcastTiming.ResolveCalendarTimeZone(s.TimeZoneId) ??
                        BroadcastTiming.ResolveScheduleTimeZone(s.LegacyTimeZoneId))))
                    throw DeviceModuleException.BadRequest("Lịch phát đã qua, không thể duyệt bản tin.");

                bool priority = IsPriority(broadcast);
                bool requestOverwrite = broadcast.AllowScheduleOverwrite || dto.Overwrite;
                var conflicts = new HashSet<Guid>();
                foreach (var schedule in broadcast.Schedules)
                {
                    var deviceIds = schedule.BroadcastDevices.Select(device => device.DeviceId).ToList();
                    if (deviceIds.Count == 0)
                        deviceIds = await GetFacilityDevicesAsync(broadcast.FacilityId, broadcast.OrganizationId);
                    var result = await _scheduleConflicts.CheckAsync(broadcast.OrganizationId, broadcast.FacilityId, deviceIds,
                        schedule.StartDate, schedule.EndDate, schedule.RepeatType, schedule.RepeatDays,
                        schedule.TimeSlots.Select(slot => new CreateBroadcastTimeSlotDto
                        {
                            StartTime = slot.StartTime,
                            EndTime = slot.EndTime
                        }).ToList(), broadcast.Id, null, schedule.LegacyTimeZoneId,
                        BroadcastTiming.ResolveCalendarTimeZone(schedule.TimeZoneId));
                    conflicts.UnionWith(result.ConflictingBroadcasts.Select(item => item.BroadcastId));
                }

                // Dùng chung một quy tắc ghi đè với lúc tạo lịch.
                if (conflicts.Count > 0 && !await CanOverrideAsync(broadcast, priority, requestOverwrite, conflicts.ToList()))
                    throw DeviceModuleException.Conflict(priority
                        ? "Lịch phát đang trùng. Bản tin ưu tiên không được đè bản tin ưu tiên khác hoặc bản tin của cơ sở cha."
                        : "Lịch phát đang trùng. Chỉ bản tin ưu tiên hoặc tin cha được phép ghi đè lịch con.");

                var before = AuditData(broadcast);
                // Chỉ lưu cờ ghi đè khi thực sự dùng để ghi đè.
                broadcast.AllowScheduleOverwrite = conflicts.Count > 0 && (requestOverwrite || priority);
                broadcast.Status = "Chưa phát";
                broadcast.ApprovedAt = DateTimeOffset.UtcNow;
                broadcast.ApprovedBy = approver!.Value; // người duyệt lấy từ token
                broadcast.RejectionReason = null;
                broadcast.UpdatedAt = broadcast.ApprovedAt;
                AddAudit(broadcast, "APPROVE", approver, before, AuditData(broadcast));
                await NotifyCreatorAsync(broadcast, approver, approved: true);
                await _context.SaveChangesAsync();
                return true;
            });

            await RefreshPlaybackAsync();
            _context.ChangeTracker.Clear();
            return await GetByIdAsync(id, requestingFacilityId);
        }

        // =========================================================
        // USR-BRD-07: TỪ CHỐI PHÊ DUYỆT (Chỉ với bản tin Chờ duyệt. Lý do tối đa 510 ký tự)
        // =========================================================
        public async Task<ApiResponse<BroadcastDetailResponseDto>> RejectAsync(
            Guid id, RejectBroadcastDto dto, Guid? requestingFacilityId = null, Guid? actorId = null)
        {
            Guid? rejector = actorId ?? dto.RejectedBy;

            var failure = await RunSerializableAsync<ApiResponse<BroadcastDetailResponseDto>?>(async () =>
            {
                var broadcast = await BroadcastsWithSchedules().FirstOrDefaultAsync(b => b.Id == id && !b.IsDeleted);
                if (broadcast == null)
                    return ApiResponse<BroadcastDetailResponseDto>.Fail("Không tìm thấy bản tin!");

                if (requestingFacilityId.HasValue && requestingFacilityId != broadcast.FacilityId)
                    return ApiResponse<BroadcastDetailResponseDto>.Fail("Chỉ được thao tác với bản tin thuộc cơ sở của mình.");

                if (broadcast.Status != "Chờ duyệt")
                    return ApiResponse<BroadcastDetailResponseDto>.Fail($"Bản tin đang ở trạng thái '{broadcast.Status}'. Chỉ từ chối bản tin Chờ duyệt!");

                // Phải là người có quyền duyệt.
                await RequireApproverAsync(rejector, broadcast, forbidSelf: false);

                // KIỂM TRA QUY TẮC: "từ chối duyệt bắt buộc nhập lý do tối đa 510 ký tự"
                if (string.IsNullOrWhiteSpace(dto.RejectionReason))
                    return ApiResponse<BroadcastDetailResponseDto>.Fail("Bắt buộc phải nhập lý do từ chối!");
                var reason = dto.RejectionReason.Trim();
                if (reason.Length > MaxReasonLength)
                    return ApiResponse<BroadcastDetailResponseDto>.Fail($"Lý do từ chối tối đa {MaxReasonLength} ký tự! Bạn đã nhập {reason.Length} ký tự.");

                var before = AuditData(broadcast);
                broadcast.Status = "Từ chối duyệt";
                broadcast.RejectionReason = reason;
                // Không ghi ApprovedAt/ApprovedBy cho bản tin bị từ chối; người từ chối được lưu trong audit log.
                broadcast.ApprovedAt = null;
                broadcast.ApprovedBy = null;
                broadcast.UpdatedAt = DateTimeOffset.UtcNow;

                AddAudit(broadcast, "REJECT", rejector, before, AuditData(broadcast));
                await NotifyCreatorAsync(broadcast, rejector, approved: false);
                await _context.SaveChangesAsync();
                return null;
            });

            if (failure != null)
                return failure;

            _context.ChangeTracker.Clear();
            return await GetByIdAsync(id, requestingFacilityId);
        }

        // =========================================================
        // USR-BRD-08: HỦY BẢN TIN (Chỉ hủy bản tin Đã duyệt)
        // =========================================================
        public async Task<ApiResponse<bool>> CancelAsync(Guid id, CancelBroadcastDto dto, Guid? requestingFacilityId = null, Guid? actorId = null)
        {
            var reason = dto.Reason?.Trim();
            if (reason is { Length: > MaxReasonLength })
                return ApiResponse<bool>.Fail($"Lý do hủy tối đa {MaxReasonLength} ký tự!");

            var failure = await RunSerializableAsync<ApiResponse<bool>?>(async () =>
            {
                var broadcast = await BroadcastsWithSchedules().FirstOrDefaultAsync(b => b.Id == id && !b.IsDeleted);
                if (broadcast == null)
                    return ApiResponse<bool>.Fail("Không tìm thấy bản tin!");

                if (requestingFacilityId.HasValue && requestingFacilityId != broadcast.FacilityId)
                    return ApiResponse<bool>.Fail("Chỉ được thao tác với bản tin thuộc cơ sở của mình.");

                // KIỂM TRA QUY TẮC: "chỉ hủy bản tin Đã duyệt"
                if (!Broadcast.ApprovedStatuses.Contains(broadcast.Status))
                    return ApiResponse<bool>.Fail($"Không thể hủy bản tin đang ở trạng thái '{broadcast.Status}'. Chỉ hủy bản tin Đã duyệt!");

                var before = AuditData(broadcast);
                broadcast.Status = "Đã hủy";
                broadcast.UpdatedAt = DateTimeOffset.UtcNow;

                // Không nhét lý do vào Description (tràn cột, lặp); lý do hủy được lưu trong audit log.
                AddAudit(broadcast, "CANCEL", actorId, before, AuditData(broadcast, note: string.IsNullOrEmpty(reason) ? null : $"Lý do hủy: {reason}"));
                await _context.SaveChangesAsync();
                return null;
            });

            if (failure != null)
                return failure;

            await RefreshPlaybackAsync();
            return ApiResponse<bool>.Ok(true, "Đã hủy bản tin thành công!");
        }

        // =========================================================
        // USR-BRD-09: DỪNG PHÁT (Chỉ với bản tin Đang phát; không áp dụng cho bản tin ưu tiên)
        // =========================================================
        public async Task<ApiResponse<BroadcastDetailResponseDto>> PauseAsync(Guid id, PauseBroadcastDto dto, Guid? requestingFacilityId = null, Guid? actorId = null)
        {
            var failure = await RunSerializableAsync<ApiResponse<BroadcastDetailResponseDto>?>(async () =>
            {
                var broadcast = await BroadcastsWithSchedules().FirstOrDefaultAsync(b => b.Id == id && !b.IsDeleted);
                if (broadcast == null)
                    return ApiResponse<BroadcastDetailResponseDto>.Fail("Không tìm thấy bản tin!");

                if (requestingFacilityId.HasValue && requestingFacilityId != broadcast.FacilityId)
                    return ApiResponse<BroadcastDetailResponseDto>.Fail("Chỉ được thao tác với bản tin thuộc cơ sở của mình.");

                // KIỂM TRA QUY TẮC: "Bản tin ưu tiên: không áp dụng dừng phát/tiếp tục phát"
                if (IsPriority(broadcast))
                    return ApiResponse<BroadcastDetailResponseDto>.Fail("Bản tin ưu tiên không áp dụng tính năng tạm dừng phát!");

                if (broadcast.Status != "Đang phát")
                    return ApiResponse<BroadcastDetailResponseDto>.Fail($"Bản tin đang ở trạng thái '{broadcast.Status}'. Chỉ dừng phát bản tin Đang phát!");

                var before = AuditData(broadcast);
                var now = DateTimeOffset.UtcNow;
                broadcast.Status = "Tạm ngưng";
                broadcast.UpdatedAt = now;

                foreach (var bd in broadcast.Schedules.SelectMany(s => s.BroadcastDevices))
                {
                    if (bd.DeviceStatus == "Đang phát")
                    {
                        bd.DeviceStatus = "Tạm ngưng";
                        bd.UpdatedAt = now;
                    }
                }

                AddAudit(broadcast, "PAUSE", actorId, before, AuditData(broadcast));
                await _context.SaveChangesAsync();
                return null;
            });

            if (failure != null)
                return failure;

            await RefreshPlaybackAsync();
            _context.ChangeTracker.Clear();
            return await GetByIdAsync(id, requestingFacilityId);
        }

        // =========================================================
        // USR-BRD-10: TIẾP TỤC PHÁT (Chỉ với bản tin Tạm ngưng; không áp dụng cho bản tin ưu tiên)
        // =========================================================
        public async Task<ApiResponse<BroadcastDetailResponseDto>> ResumeAsync(Guid id, Guid? requestingFacilityId = null, Guid? actorId = null)
        {
            var failure = await RunSerializableAsync<ApiResponse<BroadcastDetailResponseDto>?>(async () =>
            {
                var broadcast = await BroadcastsWithSchedules().FirstOrDefaultAsync(b => b.Id == id && !b.IsDeleted);
                if (broadcast == null)
                    return ApiResponse<BroadcastDetailResponseDto>.Fail("Không tìm thấy bản tin!");

                if (requestingFacilityId.HasValue && requestingFacilityId != broadcast.FacilityId)
                    return ApiResponse<BroadcastDetailResponseDto>.Fail("Chỉ được thao tác với bản tin thuộc cơ sở của mình.");

                // KIỂM TRA QUY TẮC: "Bản tin ưu tiên: không áp dụng dừng phát/tiếp tục phát"
                if (IsPriority(broadcast))
                    return ApiResponse<BroadcastDetailResponseDto>.Fail("Bản tin ưu tiên không áp dụng tính năng tiếp tục phát!");

                if (broadcast.Status != "Tạm ngưng")
                    return ApiResponse<BroadcastDetailResponseDto>.Fail($"Bản tin đang ở trạng thái '{broadcast.Status}'. Chỉ tiếp tục phát bản tin Tạm ngưng!");

                var before = AuditData(broadcast);
                var now = DateTimeOffset.UtcNow;
                broadcast.Status = "Chờ phát";
                broadcast.UpdatedAt = now;

                // Trả trạng thái thiết bị về "Chờ phát" để scheduler phát lại (đối xứng với Pause).
                foreach (var bd in broadcast.Schedules.SelectMany(s => s.BroadcastDevices))
                {
                    if (bd.DeviceStatus == "Tạm ngưng")
                    {
                        bd.DeviceStatus = "Chờ phát";
                        bd.UpdatedAt = now;
                    }
                }

                AddAudit(broadcast, "RESUME", actorId, before, AuditData(broadcast));
                await _context.SaveChangesAsync();
                return null;
            });

            if (failure != null)
                return failure;

            await RefreshPlaybackAsync();
            _context.ChangeTracker.Clear();
            return await GetByIdAsync(id, requestingFacilityId);
        }

        // =========================================================
        // USR-BRD-11: BẢN TIN CƠ SỞ CON (Xem danh sách bản tin của cơ sở con)
        // =========================================================
        public async Task<ApiResponse<PagedResult<BroadcastListResponseDto>>> GetSubFacilityBroadcastsAsync(
            Guid parentFacilityId,
            string? search,
            string? status = null,
            string? broadcastType = null,
            int pageIndex = 1,
            int pageSize = 10,
            Guid? subFacilityId = null,
            Guid? deviceId = null,
            DateTimeOffset? startDateFrom = null,
            DateTimeOffset? startDateTo = null,
            string? broadcastForm = null)
        {
            var parent = await _context.Facilities.AsNoTracking().FirstOrDefaultAsync(f => f.Id == parentFacilityId && !f.IsDeleted);
            if (parent == null)
            {
                return ApiResponse<PagedResult<BroadcastListResponseDto>>.Fail("Không tìm thấy cơ sở cha!");
            }

            pageIndex = NormalizePageIndex(pageIndex);
            pageSize = NormalizePageSize(pageSize);

            var subFacilityIds = await GetAllSubFacilityIdsAsync(parentFacilityId);
            if (!subFacilityIds.Any())
            {
                var emptyResult = PagedResult<BroadcastListResponseDto>.Create(new List<BroadcastListResponseDto>(), 0, pageIndex, pageSize);
                return ApiResponse<PagedResult<BroadcastListResponseDto>>.Ok(emptyResult);
            }

            if (subFacilityId.HasValue && subFacilityId.Value != Guid.Empty)
                subFacilityIds = subFacilityIds.Where(id => id == subFacilityId.Value).ToList();

            var query = _context.Broadcasts
                .AsNoTracking()
                .Where(b => !b.IsDeleted && b.OrganizationId == parent.OrganizationId && subFacilityIds.Contains(b.FacilityId));

            return await ListCoreAsync(query, status, broadcastType, search, deviceId, startDateFrom, startDateTo,
                broadcastForm, pageIndex, pageSize, parentFacilityId, readOnlyView: true);
        }

        // =========================================================
        // USR-BRD-11: XEM CHI TIẾT BẢN TIN CỦA CƠ SỞ CON
        // =========================================================
        public async Task<ApiResponse<BroadcastDetailResponseDto>> GetSubFacilityBroadcastDetailAsync(
            Guid parentFacilityId,
            Guid broadcastId)
        {
            var subFacilityIds = await GetAllSubFacilityIdsAsync(parentFacilityId);
            var broadcast = await _context.Broadcasts
                .AsNoTracking()
                .FirstOrDefaultAsync(b => b.Id == broadcastId && !b.IsDeleted);

            if (broadcast == null)
            {
                return ApiResponse<BroadcastDetailResponseDto>.Fail("Không tìm thấy bản tin!");
            }

            if (!subFacilityIds.Contains(broadcast.FacilityId))
            {
                return ApiResponse<BroadcastDetailResponseDto>.Fail("Bản tin không thuộc cơ sở con trực thuộc của bạn!");
            }

            return await GetByIdAsync(broadcastId, parentFacilityId);
        }

        // =========================================================
        // QUẢN LÝ LỊCH PHÁT (BROADCAST SCHEDULES)
        // =========================================================

        public async Task<ApiResponse<List<BroadcastScheduleResponseDto>>> GetSchedulesAsync(Guid broadcastId, Guid? requestingFacilityId = null)
        {
            var broadcast = await _context.Broadcasts.AsNoTracking().FirstOrDefaultAsync(b => b.Id == broadcastId && !b.IsDeleted);
            if (broadcast == null)
                return ApiResponse<List<BroadcastScheduleResponseDto>>.Fail("Không tìm thấy bản tin!");

            // Kiểm tra phạm vi cơ sở.
            var (allowedView, _) = await ResolveFacilityAccessAsync(requestingFacilityId, broadcast.FacilityId);
            if (!allowedView)
                return ApiResponse<List<BroadcastScheduleResponseDto>>.Fail("Bạn không có quyền xem lịch phát của bản tin này!");

            var schedules = await _context.BroadcastSchedules
                .AsNoTracking()
                .Where(s => s.BroadcastId == broadcastId && !s.IsDeleted)
                .Include(s => s.TimeSlots.Where(t => !t.IsDeleted))
                .Include(s => s.BroadcastDevices.Where(bd => !bd.IsDeleted))
                .ToListAsync();

            int playlistDuration = 0;
            if (broadcast.PlaylistId.HasValue)
            {
                var pl = await _context.Playlists.AsNoTracking().FirstOrDefaultAsync(p => p.Id == broadcast.PlaylistId.Value);
                playlistDuration = pl?.TotalDurationSeconds ?? 0;
            }

            var deviceIds = schedules.SelectMany(s => s.BroadcastDevices).Select(bd => bd.DeviceId).Distinct().ToList();
            var devicesMap = await _context.Devices
                .AsNoTracking()
                .Where(d => deviceIds.Contains(d.Id))
                .ToDictionaryAsync(d => d.Id, d => (d.DeviceName, d.DeviceCode));

            var result = schedules.Select(s => new BroadcastScheduleResponseDto
            {
                Id = s.Id,
                BroadcastId = s.BroadcastId,
                StartDate = s.StartDate,
                EndDate = s.EndDate,
                Timezone = s.TimeZoneId ?? BroadcastTiming.ResolveScheduleTimeZone(s.LegacyTimeZoneId).Id,
                TimeSlotsTimezone = BroadcastTiming.ResolveScheduleTimeZone(s.LegacyTimeZoneId).Id,
                RepeatType = s.RepeatType,
                RepeatDays = s.RepeatDays,
                IsLocked = s.IsLocked,
                TimeSlots = s.TimeSlots.Select(t => new BroadcastTimeSlotResponseDto
                {
                    Id = t.Id,
                    BroadcastScheduleId = t.BroadcastScheduleId,
                    StartTime = t.StartTime,
                    EndTime = t.EndTime,
                    DurationSeconds = t.DurationSeconds,
                    RepeatCount = RepeatCountOf(t.DurationSeconds, playlistDuration)
                }).ToList(),
                Devices = s.BroadcastDevices.Select(bd => new BroadcastDeviceResponseDto
                {
                    Id = bd.Id,
                    BroadcastScheduleId = bd.BroadcastScheduleId,
                    DeviceId = bd.DeviceId,
                    DeviceName = devicesMap.TryGetValue(bd.DeviceId, out var dInfo) ? dInfo.DeviceName : null,
                    DeviceCode = dInfo.DeviceCode,
                    DeviceStatus = bd.DeviceStatus,
                    IsPreempted = bd.IsPreempted,
                    PreemptedByBroadcastId = bd.PreemptedByBroadcastId
                }).ToList()
            }).ToList();

            return ApiResponse<List<BroadcastScheduleResponseDto>>.Ok(result);
        }

        public async Task<ApiResponse<BroadcastScheduleResponseDto>> AddScheduleAsync(
            Guid broadcastId, CreateBroadcastScheduleDto dto, Guid? actorId = null, Guid? requestingFacilityId = null)
        {
            var scheduleId = await RunSerializableAsync(async () =>
            {
                var broadcast = await FindEditableBroadcastAsync(broadcastId, requestingFacilityId);
                var before = AuditData(broadcast);
                var schedule = await BuildScheduleAsync(broadcast, dto, await GetPlaylistDurationAsync(broadcast.PlaylistId));

                var all = broadcast.Schedules.Where(s => !s.IsDeleted).ToList();
                all.Add(schedule);
                EnsureNoInternalOverlap(all);

                broadcast.AllowScheduleOverwrite |= dto.Overwrite;
                broadcast.Schedules.Add(schedule);
                _context.BroadcastSchedules.Add(schedule);
                await SaveScheduleChangeAsync(broadcast, actorId, before);
                return schedule.Id;
            });

            _context.ChangeTracker.Clear();
            var schedules = await GetSchedulesAsync(broadcastId, requestingFacilityId);
            return ApiResponse<BroadcastScheduleResponseDto>.Ok(schedules.Data!.Single(item => item.Id == scheduleId), "Thêm lịch phát thành công!");
        }

        public async Task<ApiResponse<BroadcastScheduleResponseDto>> UpdateScheduleAsync(
            Guid scheduleId, UpdateBroadcastScheduleDto dto, Guid? actorId = null, Guid? requestingFacilityId = null)
        {
            var broadcastId = await RunSerializableAsync(async () =>
            {
                var (broadcast, schedule) = await FindEditableScheduleAsync(scheduleId, requestingFacilityId);
                var before = AuditData(broadcast);
                var replacement = await BuildScheduleAsync(broadcast, new CreateBroadcastScheduleDto
                {
                    StartDate = dto.StartDate,
                    EndDate = dto.EndDate,
                    Timezone = string.IsNullOrWhiteSpace(dto.Timezone) ? schedule.TimeZoneId : dto.Timezone,
                    RepeatType = dto.RepeatType,
                    RepeatDays = dto.RepeatDays,
                    DeviceIds = dto.DeviceIds,
                    TimeSlots = dto.TimeSlots,
                    Overwrite = dto.Overwrite
                }, await GetPlaylistDurationAsync(broadcast.PlaylistId), scheduleId);

                var others = broadcast.Schedules.Where(s => s.Id != scheduleId && !s.IsDeleted).ToList();
                others.Add(replacement);
                EnsureNoInternalOverlap(others);

                broadcast.AllowScheduleOverwrite |= dto.Overwrite;
                schedule.StartDate = replacement.StartDate;
                schedule.EndDate = replacement.EndDate;
                schedule.LegacyTimeZoneId = replacement.LegacyTimeZoneId;
                schedule.TimeZoneId = replacement.TimeZoneId;
                schedule.RepeatType = replacement.RepeatType;
                schedule.RepeatDays = replacement.RepeatDays;
                schedule.UpdatedAt = DateTimeOffset.UtcNow;
                RemoveScheduleItems(schedule);
                foreach (var slot in replacement.TimeSlots)
                {
                    slot.BroadcastScheduleId = schedule.Id;
                    schedule.TimeSlots.Add(slot);
                    _context.BroadcastTimeSlots.Add(slot);
                }
                foreach (var device in replacement.BroadcastDevices)
                {
                    device.BroadcastScheduleId = schedule.Id;
                    schedule.BroadcastDevices.Add(device);
                    _context.BroadcastDevices.Add(device);
                }

                await SaveScheduleChangeAsync(broadcast, actorId, before);
                return broadcast.Id;
            });

            _context.ChangeTracker.Clear();
            var schedules = await GetSchedulesAsync(broadcastId, requestingFacilityId);
            return ApiResponse<BroadcastScheduleResponseDto>.Ok(schedules.Data!.Single(item => item.Id == scheduleId), "Cập nhật lịch phát thành công!");
        }

        public async Task<ApiResponse<bool>> DeleteScheduleAsync(Guid scheduleId, Guid? actorId = null, Guid? requestingFacilityId = null)
        {
            await RunSerializableAsync(async () =>
            {
                var (broadcast, schedule) = await FindEditableScheduleAsync(scheduleId, requestingFacilityId);

                // Không để bản tin Chờ duyệt không còn lịch nào.
                if (broadcast.Schedules.Count(s => !s.IsDeleted) <= 1)
                    throw DeviceModuleException.BadRequest("Bản tin phải có ít nhất một lịch phát.");

                var before = AuditData(broadcast);
                RemoveSchedule(schedule);
                await SaveScheduleChangeAsync(broadcast, actorId, before);
                return true;
            });

            return ApiResponse<bool>.Ok(true, "Xóa lịch phát thành công!");
        }

        private async Task<Broadcast> FindEditableBroadcastAsync(Guid id, Guid? requestingFacilityId)
        {
            var broadcast = await BroadcastsWithSchedules().SingleOrDefaultAsync(b => b.Id == id && !b.IsDeleted)
                ?? throw DeviceModuleException.NotFound("Không tìm thấy bản tin.");
            if (requestingFacilityId.HasValue && requestingFacilityId != broadcast.FacilityId)
                throw DeviceModuleException.Forbidden("Chỉ được thao tác với bản tin thuộc cơ sở của mình.");
            if (broadcast.Status != "Chờ duyệt")
                throw DeviceModuleException.BadRequest("Chỉ được thay đổi lịch của bản tin Chờ duyệt.");
            return broadcast;
        }

        private async Task<(Broadcast Broadcast, BroadcastSchedule Schedule)> FindEditableScheduleAsync(Guid id, Guid? requestingFacilityId)
        {
            var broadcastId = await _context.BroadcastSchedules.AsNoTracking().Where(schedule => schedule.Id == id && !schedule.IsDeleted)
                .Select(schedule => (Guid?)schedule.BroadcastId).SingleOrDefaultAsync()
                ?? throw DeviceModuleException.NotFound("Không tìm thấy lịch phát.");
            var broadcast = await FindEditableBroadcastAsync(broadcastId, requestingFacilityId);
            var schedule = broadcast.Schedules.SingleOrDefault(item => item.Id == id)
                ?? throw DeviceModuleException.NotFound("Không tìm thấy lịch phát.");
            if (schedule.IsLocked)
                throw DeviceModuleException.BadRequest("Lịch phát đã bị khóa.");
            return (broadcast, schedule);
        }

        private async Task SaveScheduleChangeAsync(Broadcast broadcast, Guid? actorId, string before)
        {
            broadcast.UpdatedAt = DateTimeOffset.UtcNow;
            AddAudit(broadcast, "UPDATE", actorId, before, AuditData(broadcast));
            await _context.SaveChangesAsync();
        }

        private async Task<BroadcastSchedule> BuildScheduleAsync(
            Broadcast broadcast, CreateBroadcastScheduleDto dto, int playlistDuration, Guid? excludeScheduleId = null)
        {
            var slots = dto.TimeSlots ?? [];
            var repeatType = string.IsNullOrWhiteSpace(dto.RepeatType) ? "Không lặp" : dto.RepeatType.Trim();
            var calendarZone = ResolveRequestedTimeZone(dto.Timezone);
            bool priority = IsPriority(broadcast);
            ValidateSchedule(dto.StartDate, dto.EndDate, slots.Select(slot => (slot.StartTime, slot.EndTime)),
                priority, TimeZoneInfo.Utc, calendarZone);

            // Không cho lập lịch nằm hoàn toàn trong quá khứ.
            if (IsExpired(dto.EndDate, calendarZone ?? TimeZoneInfo.Utc))
                throw DeviceModuleException.BadRequest("Lịch phát đã nằm trong quá khứ.");

            string mode = await _scheduleConflicts.GetBroadcastModeAsync(broadcast.OrganizationId);
            List<Guid> deviceIds;
            if (mode == "Phát theo cơ sở")
            {
                deviceIds = await GetFacilityDevicesAsync(broadcast.FacilityId, broadcast.OrganizationId);
            }
            else
            {
                deviceIds = await ValidateRequestedDevicesAsync(broadcast, dto.DeviceIds);
            }

            var conflict = await _scheduleConflicts.CheckAsync(broadcast.OrganizationId, broadcast.FacilityId, deviceIds,
                dto.StartDate, dto.EndDate, repeatType, dto.RepeatDays, slots, broadcast.Id, excludeScheduleId,
                calendarZone: calendarZone);
            if (conflict.HasConflict)
            {
                var ids = conflict.ConflictingBroadcasts.Select(item => item.BroadcastId).Distinct().ToList();
                // Cùng một quy tắc ghi đè với lúc duyệt.
                if (!await CanOverrideAsync(broadcast, priority, dto.Overwrite || broadcast.AllowScheduleOverwrite, ids))
                    throw DeviceModuleException.BadRequest(conflict.SummaryMessage);
            }

            var schedule = new BroadcastSchedule
            {
                BroadcastId = broadcast.Id,
                StartDate = dto.StartDate.ToUniversalTime(),
                EndDate = dto.EndDate.ToUniversalTime(),
                TimeZoneId = calendarZone?.Id,
                RepeatType = repeatType,
                RepeatDays = dto.RepeatDays
            };
            foreach (var slot in slots)
            {
                var interval = IntervalOf(slot.StartTime, slot.EndTime);
                int duration = playlistDuration > 0 ? playlistDuration
                    : slot.DurationSeconds > 0 ? slot.DurationSeconds : (int)interval.TotalSeconds;
                int total = CalculateDuration(duration, Math.Max(1, slot.RepeatCount));

                // Thời lượng bản tin không được vượt khung giờ phát.
                if (total > interval.TotalSeconds)
                    throw DeviceModuleException.BadRequest("Thời lượng bản tin vượt quá khung giờ phát.");

                schedule.TimeSlots.Add(new BroadcastTimeSlot
                {
                    BroadcastScheduleId = schedule.Id,
                    StartTime = slot.StartTime,
                    EndTime = slot.EndTime,
                    DurationSeconds = total
                });
            }

            foreach (var deviceId in deviceIds)
                schedule.BroadcastDevices.Add(new BroadcastDevice { BroadcastScheduleId = schedule.Id, DeviceId = deviceId });
            return schedule;
        }

        /// <summary>
        /// Chế độ "Phát theo thiết bị": thiết bị phải thuộc cùng tổ chức, chưa bị xóa
        /// và thuộc cơ sở của bản tin hoặc cơ sở con của nó.
        /// </summary>
        private async Task<List<Guid>> ValidateRequestedDevicesAsync(Broadcast broadcast, IEnumerable<Guid>? requestedIds)
        {
            var requested = (requestedIds ?? []).Where(id => id != Guid.Empty).Distinct().ToList();
            if (requested.Count == 0)
                throw DeviceModuleException.BadRequest("Chọn ít nhất một thiết bị phát.");

            var allowedFacilities = await GetAllSubFacilityIdsAsync(broadcast.FacilityId);
            allowedFacilities.Add(broadcast.FacilityId);

            var valid = await _context.Devices.AsNoTracking()
                .Where(d => requested.Contains(d.Id) && d.OrganizationId == broadcast.OrganizationId && !d.IsDeleted &&
                            allowedFacilities.Contains(d.FacilityId))
                .Select(d => d.Id)
                .ToListAsync();

            if (valid.Count != requested.Count)
                throw DeviceModuleException.BadRequest("Có thiết bị không tồn tại hoặc không thuộc phạm vi cơ sở của bản tin.");
            return requested;
        }

        private static int CalculateDuration(int duration, int repetitions)
        {
            var seconds = (long)duration * repetitions;
            if (seconds > int.MaxValue)
                throw DeviceModuleException.BadRequest("Thời lượng bản tin vượt giới hạn.");
            return (int)seconds;
        }

        /// <summary>Số lần lặp playlist trong một khung giờ, dùng chung cho mọi nơi tính/hiển thị.</summary>
        private static int RepeatCountOf(int slotDurationSeconds, int playlistDurationSeconds) =>
            playlistDurationSeconds > 0 && slotDurationSeconds > 0
                ? Math.Max(1, (int)Math.Round((double)slotDurationSeconds / playlistDurationSeconds))
                : 1;

        private static TimeSpan IntervalOf(TimeSpan start, TimeSpan end)
        {
            var interval = end - start;
            return interval <= TimeSpan.Zero ? interval + TimeSpan.FromDays(1) : interval;
        }

        private static TimeZoneInfo? ResolveRequestedTimeZone(string? timezone)
        {
            if (string.IsNullOrWhiteSpace(timezone))
                return null;
            if (TimeZoneInfo.TryFindSystemTimeZoneById(timezone.Trim(), out var zone))
                return zone;
            throw DeviceModuleException.BadRequest("Múi giờ không hợp lệ. Hãy dùng mã như Asia/Ho_Chi_Minh.");
        }

        /// <summary>USR-BRD-02: chỉ bản tin ưu tiên được phát qua ngày hoặc qua đêm.</summary>
        private static void ValidateSchedule(DateTimeOffset start, DateTimeOffset end,
            IEnumerable<(TimeSpan Start, TimeSpan End)> slots, bool priority, TimeZoneInfo zone,
            TimeZoneInfo? calendarZone = null)
        {
            if (start.Year <= 1 || end.Year >= 9999 || end < start)
                throw DeviceModuleException.BadRequest("Ngày kết thúc phát phải lớn hơn hoặc bằng ngày bắt đầu.");
            if (calendarZone is not null && end == start)
                throw DeviceModuleException.BadRequest("Lịch có múi giờ phải kết thúc sau thời điểm bắt đầu.");

            var localZone = calendarZone ?? zone;
            if (!priority && TimeZoneInfo.ConvertTime(start, localZone).Date != TimeZoneInfo.ConvertTime(end, localZone).Date)
                throw DeviceModuleException.BadRequest("Chỉ bản tin ưu tiên được lập lịch qua ngày.");

            var slotList = slots.ToList();
            if (slotList.Count == 0)
                throw DeviceModuleException.BadRequest("Mỗi lịch phát phải có ít nhất một khung giờ.");

            foreach (var slot in slotList)
            {
                if (slot.Start < TimeSpan.Zero || slot.Start >= TimeSpan.FromDays(1) ||
                    slot.End < TimeSpan.Zero || slot.End > TimeSpan.FromDays(1) || slot.Start == slot.End)
                    throw DeviceModuleException.BadRequest("Khung giờ phát không hợp lệ.");
                if (!priority && calendarZone is null && slot.End <= slot.Start)
                    throw DeviceModuleException.BadRequest("Chỉ bản tin ưu tiên được phát qua đêm.");
                if (calendarZone is not null)
                {
                    var slotStart = UtcDayStart(start).Add(slot.Start);
                    if (slotStart < start)
                        slotStart = slotStart.AddDays(1);
                    if (slotStart.Add(IntervalOf(slot.Start, slot.End)) > end)
                        throw DeviceModuleException.BadRequest("Khung giờ phát UTC phải nằm trong khoảng bắt đầu và kết thúc của lịch.");
                }
            }
        }

        private static bool IsExpired(DateTimeOffset endDate, TimeZoneInfo zone) =>
            TimeZoneInfo.ConvertTime(endDate, zone).Date < TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date;

        private static void RemoveSchedule(BroadcastSchedule schedule)
        {
            schedule.IsDeleted = true;
            schedule.UpdatedAt = DateTimeOffset.UtcNow;
            RemoveScheduleItems(schedule);
        }

        private static void RemoveScheduleItems(BroadcastSchedule schedule)
        {
            foreach (var slot in schedule.TimeSlots.Where(slot => !slot.IsDeleted))
            {
                slot.IsDeleted = true;
                slot.UpdatedAt = DateTimeOffset.UtcNow;
            }
            foreach (var device in schedule.BroadcastDevices.Where(device => !device.IsDeleted))
            {
                device.IsDeleted = true;
                device.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }

        // ---------------------------------------------------------
        // Kiểm tra chồng lấn giữa các lịch trong cùng một bản tin
        // ---------------------------------------------------------
        private static void EnsureNoInternalOverlap(IReadOnlyList<BroadcastSchedule> schedules)
        {
            if (schedules.Count < 2)
                return;

            for (int i = 0; i < schedules.Count; i++)
            {
                for (int j = i + 1; j < schedules.Count; j++)
                {
                    var devicesA = schedules[i].BroadcastDevices.Where(d => !d.IsDeleted).Select(d => d.DeviceId).ToHashSet();
                    var devicesB = schedules[j].BroadcastDevices.Where(d => !d.IsDeleted).Select(d => d.DeviceId).ToHashSet();
                    if (devicesA.Count > 0 && devicesB.Count > 0 && !devicesA.Overlaps(devicesB))
                        continue;

                    if (SchedulesOverlap(schedules[i], schedules[j]))
                        throw DeviceModuleException.BadRequest("Các lịch phát trong cùng một bản tin không được trùng nhau.");
                }
            }
        }

        private static bool SchedulesOverlap(BroadcastSchedule a, BroadcastSchedule b)
        {
            // Giới hạn ngày theo UTC, có phần đệm cho lịch cũ khác múi giờ và khung qua đêm.
            var from = (a.StartDate > b.StartDate ? a.StartDate : b.StartDate).ToUniversalTime().AddDays(-2);
            var through = (a.EndDate < b.EndDate ? a.EndDate : b.EndDate).ToUniversalTime().AddDays(2);
            if (from > through)
                return false;

            var windowsA = WindowsOf(a, from, through);
            var windowsB = WindowsOf(b, from, through);

            int left = 0, right = 0;
            while (left < windowsA.Length && right < windowsB.Length)
            {
                var x = windowsA[left];
                var y = windowsB[right];
                var overlapStart = x.Start > y.Start ? x.Start : y.Start;
                var overlapEnd = x.End < y.End ? x.End : y.End;
                if (overlapStart < overlapEnd)
                    return true;

                if (x.End <= y.End) left++; else right++;
            }
            return false;
        }

        private static BroadcastTiming.Window[] WindowsOf(BroadcastSchedule schedule, DateTimeOffset from, DateTimeOffset through)
        {
            var zone = BroadcastTiming.ResolveScheduleTimeZone(schedule.LegacyTimeZoneId);
            var fromDay = TimeZoneInfo.ConvertTime(from, zone).Date;
            var throughDay = TimeZoneInfo.ConvertTime(through, zone).Date;
            var slots = schedule.TimeSlots.Where(t => !t.IsDeleted)
                .Select(t => new BroadcastTiming.Slot(null, t.StartTime, t.EndTime)).ToArray();
            return BroadcastTiming.GetWindows(schedule.StartDate, schedule.EndDate, schedule.RepeatType, schedule.RepeatDays,
                slots, zone, fromDay, throughDay, BroadcastTiming.ResolveCalendarTimeZone(schedule.TimeZoneId))
                .OrderBy(w => w.Start).ToArray();
        }

        // ---------------------------------------------------------
        // Quy tắc ghi đè thống nhất (dùng ở cả lúc tạo/sửa lịch và lúc duyệt)
        //  - Bản tin ưu tiên: tự động được đè bản tin thường; KHÔNG được đè bản tin ưu tiên khác
        //    và KHÔNG được đè bản tin của cơ sở cha.
        //  - Bản tin thường: cần cờ Overwrite và chỉ khi cơ sở cha đè bản tin của các cơ sở con.
        // ---------------------------------------------------------
        private async Task<bool> CanOverrideAsync(Broadcast broadcast, bool priority, bool overwriteRequested, List<Guid> conflictingBroadcastIds)
        {
            if (conflictingBroadcastIds.Count == 0)
                return true;

            if (!priority)
                return overwriteRequested && await IsParentOverridingChildBroadcastsAsync(broadcast.FacilityId, conflictingBroadcastIds);

            var others = await _context.Broadcasts.AsNoTracking()
                .Where(b => conflictingBroadcastIds.Contains(b.Id) && !b.IsDeleted)
                .Select(b => new { b.FacilityId, b.Priority, b.BroadcastType })
                .ToListAsync();
            var ancestors = await GetAncestorFacilityIdsAsync(broadcast.FacilityId);

            return others.All(o =>
                !(o.Priority == 1 || o.BroadcastType == "Ưu tiên" || o.BroadcastType == "Khẩn cấp") &&
                !ancestors.Contains(o.FacilityId));
        }

        /// <summary>
        /// Kiểm tra xem cơ sở cha có đang ghi đè lên các bản tin của cơ sở con hay không
        /// </summary>
        private async Task<bool> IsParentOverridingChildBroadcastsAsync(Guid parentFacilityId, List<Guid> conflictingBroadcastIds)
        {
            if (!conflictingBroadcastIds.Any()) return false;

            var subFacilityIds = await GetAllSubFacilityIdsAsync(parentFacilityId);
            if (!subFacilityIds.Any()) return false;

            var conflictingFacilityIds = await _context.Broadcasts
                .AsNoTracking()
                .Where(b => conflictingBroadcastIds.Contains(b.Id) && !b.IsDeleted)
                .Select(b => b.FacilityId)
                .Distinct()
                .ToListAsync();

            // Nếu tất cả các bản tin bị đè đều thuộc các cơ sở con trực thuộc/gián tiếp của parentFacilityId
            return conflictingFacilityIds.All(fid => subFacilityIds.Contains(fid));
        }

        private sealed record BroadcastContent(string Type, Guid? MediaId, Guid? PlaylistId, Guid? TemplateId, int PlaylistDuration);

        private async Task<BroadcastContent> ResolveContentAsync(string type, Guid? mediaId, Guid? playlistId, Guid? templateId,
            Guid organizationId, Guid facilityId)
        {
            switch (type.Trim().ToUpperInvariant())
            {
                case "FILE":
                case "MEDIA":
                case "URL":
                case "STREAM":
                case "FM":
                    var mediaExists = await _context.Media.AnyAsync(media =>
                        media.Id == mediaId && media.OrganizationId == organizationId && !media.IsDeleted &&
                        (media.FacilityId == facilityId || _context.SharedMedia.Any(shared =>
                            shared.MediaId == media.Id && shared.ToFacilityId == facilityId && !shared.IsDeleted &&
                            shared.Status == "Đã tiếp nhận")));
                    if (!mediaExists)
                        throw DeviceModuleException.BadRequest("Nguồn tin không tồn tại hoặc không thuộc phạm vi cơ sở.");
                    return new BroadcastContent("File", mediaId, null, null, 0);
                case "PLAYLIST":
                    var playlist = await _context.Playlists.AsNoTracking().FirstOrDefaultAsync(item =>
                        item.Id == playlistId && item.OrganizationId == organizationId && item.FacilityId == facilityId && !item.IsDeleted);
                    if (playlist is null)
                        throw DeviceModuleException.BadRequest("Playlist không tồn tại hoặc không thuộc cơ sở.");
                    // Không chấp nhận playlist rỗng.
                    if (playlist.TotalDurationSeconds <= 0)
                        throw DeviceModuleException.BadRequest("Playlist chưa có nội dung (thời lượng bằng 0).");
                    return new BroadcastContent("Playlist", null, playlist.Id, null, playlist.TotalDurationSeconds);
                case "TEMPLATE":
                    var template = await _context.Templates.AsNoTracking().FirstOrDefaultAsync(item =>
                        item.Id == templateId && item.OrganizationId == organizationId && item.FacilityId == facilityId &&
                        !item.IsDeleted && item.IsActive);
                    if (template is null || !await _context.TemplateZones.AnyAsync(zone =>
                        zone.TemplateId == template.Id && !zone.IsDeleted && zone.MediaId != null))
                        throw DeviceModuleException.BadRequest("Bản mẫu phải thuộc cơ sở, đang hoạt động và có nguồn tin trong ít nhất một vùng.");
                    return new BroadcastContent("Template", null, null, template.Id, 0);
                default:
                    throw DeviceModuleException.BadRequest("Loại nguồn bản tin không hợp lệ.");
            }
        }

        private async Task<int> GetPlaylistDurationAsync(Guid? playlistId) => !playlistId.HasValue ? 0 :
            await _context.Playlists.AsNoTracking().Where(playlist => playlist.Id == playlistId && !playlist.IsDeleted)
                .Select(playlist => playlist.TotalDurationSeconds).SingleOrDefaultAsync();

        private static void ValidatePlayMode(string? playMode)
        {
            if (playMode != "Phát theo lịch")
                throw DeviceModuleException.BadRequest("Bản tin chỉ hỗ trợ chế độ Phát theo lịch.");
        }

        private static string? CleanDescription(string? description) => description?.Trim();

        private async Task RefreshPlaybackAsync()
        {
            if (_scheduler is null)
                return;

            try
            {
                await _scheduler.CheckAndDispatchActiveBroadcastsAsync();
            }
            catch (Exception error)
            {
                _logger?.LogWarning(error, "Không thể đồng bộ phát sóng ngay. Tác vụ lập lịch sẽ thử lại.");
            }
        }

        internal static bool IsPriority(Broadcast broadcast) =>
            broadcast.Priority == 1 || broadcast.BroadcastType is "Ưu tiên" or "Khẩn cấp";

        private static bool CanDeleteStatus(string status) =>
            status is "Chờ duyệt" or "Từ chối duyệt" or "Đã hủy";

        // =========================================================
        // CÁC HÀM DÙNG CHUNG: TRUY VẤN, PHÂN QUYỀN, CỜ HÀNH ĐỘNG
        // =========================================================

        private IQueryable<Broadcast> BroadcastsWithSchedules() => _context.Broadcasts
            .Include(b => b.Schedules.Where(s => !s.IsDeleted)).ThenInclude(s => s.TimeSlots.Where(t => !t.IsDeleted))
            .Include(b => b.Schedules.Where(s => !s.IsDeleted)).ThenInclude(s => s.BroadcastDevices.Where(d => !d.IsDeleted));

        /// <summary>
        /// Chạy thao tác đổi trạng thái trong transaction Serializable, xóa ChangeTracker ở đầu mỗi lần thử
        /// (tránh entity "bẩn" khi retry) và đổi lỗi đồng thời thành Conflict thay vì 500.
        /// </summary>
        private async Task<T> RunSerializableAsync<T>(Func<Task<T>> work)
        {
            var strategy = _context.Database.CreateExecutionStrategy();
            T result = default!;
            await strategy.ExecuteAsync(async () =>
            {
                _context.ChangeTracker.Clear();
                await using var transaction = _context.Database.IsRelational()
                    ? await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable)
                    : null;
                try
                {
                    result = await work();
                    if (transaction is not null)
                        await transaction.CommitAsync();
                }
                catch (DbUpdateConcurrencyException)
                {
                    throw DeviceModuleException.Conflict("Bản tin vừa được thay đổi. Hãy kiểm tra lại trạng thái và thử lại.");
                }
                catch (Exception error) when (IsSerializationFailure(error))
                {
                    throw DeviceModuleException.Conflict("Lịch phát vừa thay đổi. Hãy kiểm tra lại và thử lại.");
                }
            });
            return result;
        }

        private static bool IsSerializationFailure(Exception error) =>
            error is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure } ||
            error.InnerException is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure };

        private static bool IsCurrentFacility(Guid? requestingFacilityId, Guid broadcastFacilityId) =>
            !requestingFacilityId.HasValue || requestingFacilityId.Value == Guid.Empty || requestingFacilityId.Value == broadcastFacilityId;

        /// <summary>Cho phép xem: cùng cơ sở, cơ sở cha (chỉ xem), hoặc cơ sở con.</summary>
        private async Task<(bool Allowed, bool IsFromParent)> ResolveFacilityAccessAsync(Guid? requestingFacilityId, Guid broadcastFacilityId)
        {
            if (IsCurrentFacility(requestingFacilityId, broadcastFacilityId))
                return (true, false);

            var ancestors = await GetAncestorFacilityIdsAsync(requestingFacilityId!.Value);
            if (ancestors.Contains(broadcastFacilityId))
                return (true, true);

            var descendants = await GetAllSubFacilityIdsAsync(requestingFacilityId.Value);
            return (descendants.Contains(broadcastFacilityId), false);
        }

        private readonly record struct ActionFlags(
            bool CanEdit, bool CanDelete, bool CanApprove, bool CanReject, bool CanCancel, bool CanPause, bool CanResume);

        private static ActionFlags GetActionFlags(string status, bool priority, bool allowed) => new(
            CanEdit: allowed && status == "Chờ duyệt",
            CanDelete: allowed && CanDeleteStatus(status),
            CanApprove: allowed && status == "Chờ duyệt",
            CanReject: allowed && status == "Chờ duyệt",
            CanCancel: allowed && Broadcast.ApprovedStatuses.Contains(status), // cùng điều kiện với CancelAsync
            CanPause: allowed && status == "Đang phát" && !priority,
            CanResume: allowed && status == "Tạm ngưng" && !priority);

        private static int NormalizePageIndex(int pageIndex) => pageIndex < 1 ? 1 : pageIndex;
        private static int NormalizePageSize(int pageSize) => pageSize < 1 ? 10 : Math.Min(pageSize, MaxPageSize);

        // 24:00 không bị hiển thị thành 00:00:00.
        private static string FormatTime(TimeSpan time) =>
            time >= TimeSpan.FromDays(1) ? "24:00:00" : time.ToString(@"hh\:mm\:ss");

        private static DateTimeOffset UtcDayStart(DateTimeOffset value) => new(value.UtcDateTime.Date, TimeSpan.Zero);

        /// <summary>
        /// Lọc + phân trang + dựng DTO danh sách, dùng chung cho GetListAsync và GetSubFacilityBroadcastsAsync.
        /// readOnlyView = true: chế độ xem cơ sở con (mọi cờ hành động = false).
        /// </summary>
        private async Task<ApiResponse<PagedResult<BroadcastListResponseDto>>> ListCoreAsync(
            IQueryable<Broadcast> query,
            string? status,
            string? broadcastType,
            string? search,
            Guid? deviceId,
            DateTimeOffset? startDateFrom,
            DateTimeOffset? startDateTo,
            string? broadcastForm,
            int pageIndex,
            int pageSize,
            Guid? requestingFacilityId,
            bool readOnlyView)
        {
            pageIndex = NormalizePageIndex(pageIndex);
            pageSize = NormalizePageSize(pageSize);

            if (!string.IsNullOrWhiteSpace(status) && status.Trim() != "Tất cả")
            {
                var statusTrim = status.Trim();
                query = query.Where(b => b.Status == statusTrim);
            }

            if (!string.IsNullOrWhiteSpace(broadcastType) && broadcastType.Trim() != "Tất cả")
            {
                var typeTrim = broadcastType.Trim();
                if (typeTrim.Equals("Tin thường", StringComparison.OrdinalIgnoreCase) || typeTrim.Equals("Thường", StringComparison.OrdinalIgnoreCase))
                {
                    query = query.Where(b => b.BroadcastType == "Thường" && b.Priority != 1);
                }
                else if (typeTrim.Equals("Tin ưu tiên", StringComparison.OrdinalIgnoreCase) || typeTrim.Equals("Ưu tiên", StringComparison.OrdinalIgnoreCase) || typeTrim.Equals("Khẩn cấp", StringComparison.OrdinalIgnoreCase))
                {
                    query = query.Where(b => b.BroadcastType == "Khẩn cấp" || b.BroadcastType == "Ưu tiên" || b.Priority == 1);
                }
                else
                {
                    query = query.Where(b => b.BroadcastType == typeTrim);
                }
            }

            if (deviceId.HasValue && deviceId.Value != Guid.Empty)
            {
                var targetDevId = deviceId.Value;
                query = query.Where(b => b.Schedules.Any(s => !s.IsDeleted && s.BroadcastDevices.Any(bd => !bd.IsDeleted && bd.DeviceId == targetDevId)));
            }

            if (startDateFrom.HasValue)
            {
                var fromDate = UtcDayStart(startDateFrom.Value);
                query = query.Where(b => b.Schedules.Any(s => !s.IsDeleted && s.StartDate >= fromDate));
            }

            if (startDateTo.HasValue)
            {
                var toDate = UtcDayStart(startDateTo.Value).AddDays(1);
                query = query.Where(b => b.Schedules.Any(s => !s.IsDeleted && s.StartDate < toDate));
            }

            if (string.Equals(broadcastForm?.Trim(), "Bản tin nhanh", StringComparison.OrdinalIgnoreCase))
                query = query.Where(b => false);

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim().ToLower();
                query = query.Where(b => b.BroadcastCode.ToLower().Contains(term) ||
                                         b.BroadcastName.ToLower().Contains(term) ||
                                         (b.Description != null && b.Description.ToLower().Contains(term)));
            }

            var totalCount = await query.CountAsync();

            var broadcasts = await query
                .OrderByDescending(b => b.CreatedAt)
                .Skip((pageIndex - 1) * pageSize)
                .Take(pageSize)
                .Select(b => new
                {
                    b.Id,
                    b.BroadcastCode,
                    b.BroadcastName,
                    b.Description,
                    b.BroadcastType,
                    b.Priority,
                    b.Status,
                    b.ContentType,
                    b.OrganizationId,
                    b.FacilityId,
                    b.ApprovedAt,
                    b.ApprovedBy,
                    b.CreatedBy,
                    b.CreatedAt,
                    TotalSchedules = b.Schedules.Count(s => !s.IsDeleted),
                    FirstSchedule = b.Schedules
                        .Where(s => !s.IsDeleted)
                        .OrderBy(s => s.StartDate)
                        .Select(s => new
                        {
                            s.StartDate,
                            s.EndDate,
                            s.LegacyTimeZoneId,
                            TimeSlots = s.TimeSlots
                                .Where(ts => !ts.IsDeleted)
                                .OrderBy(ts => ts.StartTime)
                                .Select(ts => new
                                {
                                    ts.StartTime,
                                    ts.EndTime
                                })
                                .ToList()
                        })
                        .FirstOrDefault()
                })
                .ToListAsync();

            var facilityIds = broadcasts.Select(i => i.FacilityId).Distinct().ToList();
            var facilityMap = await _context.Facilities
                .AsNoTracking()
                .Where(f => facilityIds.Contains(f.Id))
                .ToDictionaryAsync(f => f.Id, f => f.FacilityName);

            var creatorNames = await GetCreatorNamesAsync(broadcasts.Select(b => b.CreatedBy));

            var ancestorFacilityIds = new HashSet<Guid>();
            if (!readOnlyView && requestingFacilityId.HasValue && requestingFacilityId.Value != Guid.Empty)
                ancestorFacilityIds = await GetAncestorFacilityIdsAsync(requestingFacilityId.Value);

            var items = broadcasts.Select(b =>
            {
                bool isFromParent = !readOnlyView &&
                                    requestingFacilityId.HasValue &&
                                    requestingFacilityId.Value != Guid.Empty &&
                                    b.FacilityId != requestingFacilityId.Value &&
                                    ancestorFacilityIds.Contains(b.FacilityId);

                bool isCurrentFacility = IsCurrentFacility(requestingFacilityId, b.FacilityId);
                bool isPriority = b.Priority == 1 || b.BroadcastType == "Ưu tiên" || b.BroadcastType == "Khẩn cấp";

                // USR-BRD-01: Bản tin do cơ sở cha tạo chỉ cho cơ sở con xem chi tiết, không sửa
                var flags = GetActionFlags(b.Status, isPriority, !readOnlyView && isCurrentFacility && !isFromParent);

                facilityMap.TryGetValue(b.FacilityId, out var facilityName);

                string broadcastDates = "-";
                string broadcastTimes = "-";
                var zone = BroadcastTiming.ResolveScheduleTimeZone(b.FirstSchedule?.LegacyTimeZoneId);
                if (b.FirstSchedule != null)
                {
                    var localStart = TimeZoneInfo.ConvertTime(b.FirstSchedule.StartDate, zone);
                    var localEnd = TimeZoneInfo.ConvertTime(b.FirstSchedule.EndDate, zone);
                    broadcastDates = $"{localStart:dd/MM/yyyy} - {localEnd:dd/MM/yyyy}";
                    if (b.FirstSchedule.TimeSlots.Any())
                        broadcastTimes = string.Join(", ", b.FirstSchedule.TimeSlots.Select(ts => $"{FormatTime(ts.StartTime)} - {FormatTime(ts.EndTime)}"));
                }

                return new BroadcastListResponseDto
                {
                    Id = b.Id,
                    BroadcastCode = b.BroadcastCode,
                    BroadcastName = b.BroadcastName,
                    Description = CleanDescription(b.Description),
                    BroadcastType = b.BroadcastType,
                    Priority = b.Priority,
                    Status = b.Status,
                    ContentType = b.ContentType,
                    OrganizationId = b.OrganizationId,
                    FacilityId = b.FacilityId,
                    FacilityName = facilityName,
                    ApprovedAt = b.ApprovedAt,
                    ApprovedBy = b.ApprovedBy,
                    CreatedBy = b.CreatedBy,
                    CreatedByName = b.CreatedBy is Guid creatorId ? creatorNames.GetValueOrDefault(creatorId) : null,
                    CreatedAt = b.CreatedAt,
                    TotalSchedules = b.TotalSchedules,
                    BroadcastTypeDisplay = isPriority ? "Tin ưu tiên" : "Tin thường",
                    BroadcastDates = broadcastDates,
                    BroadcastTimes = broadcastTimes,
                    BroadcastTimezone = zone.Id,
                    CanEdit = flags.CanEdit,
                    CanDelete = flags.CanDelete,
                    CanApprove = flags.CanApprove,
                    CanReject = flags.CanReject,
                    CanCancel = flags.CanCancel,
                    CanPause = flags.CanPause,
                    CanResume = flags.CanResume,
                    IsFromParent = isFromParent
                };
            }).ToList();

            var pagedResult = PagedResult<BroadcastListResponseDto>.Create(items, totalCount, pageIndex, pageSize);
            return ApiResponse<PagedResult<BroadcastListResponseDto>>.Ok(pagedResult);
        }

        private Task<List<Guid>> GetFacilityDevicesAsync(Guid facilityId, Guid organizationId) =>
            _context.Devices.AsNoTracking()
                .Where(device => device.FacilityId == facilityId && device.OrganizationId == organizationId && !device.IsDeleted)
                .Select(device => device.Id).ToListAsync();

        private async Task<List<string>> GetRoleCodesAsync(Guid userId, Guid? userOrganizationId) =>
            await (
                from assignment in _context.UserRoles.AsNoTracking()
                join role in _context.Roles.AsNoTracking() on assignment.RoleId equals role.Id
                where assignment.UserId == userId && !assignment.IsDeleted && !role.IsDeleted &&
                      (role.OrganizationId == null || role.OrganizationId == userOrganizationId)
                select role.RoleCode).ToListAsync();

        private async Task<string> RequireCreatorAsync(Guid creatorId, Guid organizationId, Guid facilityId)
        {
            if (creatorId == Guid.Empty)
                throw DeviceModuleException.Unauthorized("Không xác định được tài khoản tạo bản tin.");

            var creator = await _context.Users.AsNoTracking()
                .Where(user => user.Id == creatorId && user.IsActive && !user.IsDeleted)
                .Select(user => new { user.OrganizationId, user.FacilityId, user.FullName })
                .SingleOrDefaultAsync()
                ?? throw DeviceModuleException.Forbidden("Tài khoản tạo bản tin không tồn tại hoặc đã ngừng hoạt động.");

            var roles = await GetRoleCodesAsync(creatorId, creator.OrganizationId);

            bool isAdministrator = roles.Contains("ADMINISTRATOR", StringComparer.OrdinalIgnoreCase);
            bool canCreate = isAdministrator || roles.Contains("CREATOR", StringComparer.OrdinalIgnoreCase);
            bool isSystemAdministrator = isAdministrator && creator.OrganizationId == null && creator.FacilityId == null;
            if (!canCreate || (!isSystemAdministrator && creator.OrganizationId != organizationId) ||
                (creator.FacilityId.HasValue && creator.FacilityId != facilityId))
                throw DeviceModuleException.Forbidden("Tài khoản không có quyền tạo bản tin tại cơ sở này.");

            return NormalizeCreatorName(creator.FullName)
                ?? throw DeviceModuleException.BadRequest("Tài khoản phải có họ tên để tạo bản tin.");
        }

        /// <summary>Xác thực người duyệt/từ chối: có vai trò Approver hoặc Administrator, đúng tổ chức và cơ sở.</summary>
        private async Task RequireApproverAsync(Guid? approverId, Broadcast broadcast, bool forbidSelf)
        {
            if (!approverId.HasValue || approverId.Value == Guid.Empty)
                throw DeviceModuleException.Unauthorized("Không xác định được người duyệt bản tin.");

            var user = await _context.Users.AsNoTracking()
                .Where(u => u.Id == approverId.Value && u.IsActive && !u.IsDeleted)
                .Select(u => new { u.OrganizationId, u.FacilityId })
                .SingleOrDefaultAsync()
                ?? throw DeviceModuleException.Forbidden("Tài khoản duyệt không tồn tại hoặc đã ngừng hoạt động.");

            var roles = await GetRoleCodesAsync(approverId.Value, user.OrganizationId);
            bool isAdministrator = roles.Contains("ADMINISTRATOR", StringComparer.OrdinalIgnoreCase);
            bool canApprove = isAdministrator || roles.Contains("APPROVER", StringComparer.OrdinalIgnoreCase);
            bool isSystemAdministrator = isAdministrator && user.OrganizationId == null && user.FacilityId == null;

            if (!canApprove || (!isSystemAdministrator && user.OrganizationId != broadcast.OrganizationId) ||
                (user.FacilityId.HasValue && user.FacilityId != broadcast.FacilityId))
                throw DeviceModuleException.Forbidden("Tài khoản không có quyền duyệt bản tin này.");

            if (forbidSelf && !AllowSelfApproval && broadcast.CreatedBy == approverId)
                throw DeviceModuleException.Forbidden("Người tạo bản tin không được tự duyệt bản tin của mình.");
        }

        private async Task<Dictionary<Guid, string?>> GetCreatorNamesAsync(IEnumerable<Guid?> creatorIds)
        {
            var ids = creatorIds.Where(id => id.HasValue).Select(id => id.GetValueOrDefault()).Distinct().ToArray();
            if (ids.Length == 0)
                return [];

            return await _context.Users.AsNoTracking()
                .Where(user => ids.Contains(user.Id))
                .ToDictionaryAsync(user => user.Id, user => NormalizeCreatorName(user.FullName));
        }

        private static string? NormalizeCreatorName(string? name) =>
            string.IsNullOrWhiteSpace(name) ? null : name.Trim();

        private static string AuditData(Broadcast broadcast, string? creatorName = null, string? note = null) => JsonSerializer.Serialize(new
        {
            broadcast.BroadcastCode,
            broadcast.BroadcastName,
            broadcast.BroadcastType,
            broadcast.Status,
            broadcast.ContentType,
            broadcast.MediaId,
            broadcast.PlaylistId,
            broadcast.TemplateId,
            broadcast.Description,
            broadcast.RejectionReason,
            broadcast.ApprovedAt,
            broadcast.CreatedBy,
            CreatedByName = creatorName,
            Note = note,
            schedules = broadcast.Schedules.Where(schedule => !schedule.IsDeleted).Select(ScheduleAuditData)
        });

        private static object ScheduleAuditData(BroadcastSchedule schedule) => new
        {
            schedule.Id,
            schedule.StartDate,
            schedule.EndDate,
            schedule.LegacyTimeZoneId,
            schedule.TimeZoneId,
            schedule.RepeatType,
            schedule.RepeatDays,
            slots = schedule.TimeSlots.Where(slot => !slot.IsDeleted)
                .Select(slot => new { slot.StartTime, slot.EndTime, slot.DurationSeconds }),
            devices = schedule.BroadcastDevices.Where(device => !device.IsDeleted).Select(device => device.DeviceId)
        };

        private void AddAudit(Broadcast broadcast, string action, Guid? actorId, string? before = null, string? after = null)
        {
            _context.AuditLogs.Add(new AuditLog
            {
                OrganizationId = broadcast.OrganizationId,
                FacilityId = broadcast.FacilityId,
                UserId = actorId,
                EntityName = nameof(Broadcast),
                EntityId = broadcast.Id.ToString(),
                Action = action,
                OldValueJson = before,
                NewValueJson = after,
                SizeInBytes = Encoding.UTF8.GetByteCount(before ?? "") + Encoding.UTF8.GetByteCount(after ?? "")
            });
        }

        /// <summary>
        /// Gửi cho Approver/Administrator của cơ sở và cả quản trị cấp tổ chức (FacilityId null),
        /// so sánh vai trò không phân biệt hoa thường, không gửi cho chính người tạo.
        /// </summary>
        private async Task NotifyApproversAsync(Broadcast broadcast, string creatorName, Guid creatorId)
        {
            var recipients = await (
                from user in _context.Users
                join userRole in _context.UserRoles on user.Id equals userRole.UserId
                join role in _context.Roles on userRole.RoleId equals role.Id
                where user.OrganizationId == broadcast.OrganizationId &&
                      (user.FacilityId == broadcast.FacilityId || user.FacilityId == null) &&
                      user.Id != creatorId &&
                      user.IsActive && !user.IsDeleted && !userRole.IsDeleted && !role.IsDeleted &&
                      (role.RoleCode.ToUpper() == "APPROVER" || role.RoleCode.ToUpper() == "ADMINISTRATOR")
                select user.Id).Distinct().ToListAsync();

            foreach (var recipient in recipients)
                BroadcastNotifications.Add(_context, broadcast, recipient, "NTF-07", "Bản tin cần phê duyệt",
                    $"Bản tin {broadcast.BroadcastName} được tạo bởi {creatorName} cần được phê duyệt.");
        }

        private async Task NotifyCreatorAsync(Broadcast broadcast, Guid? actorId, bool approved)
        {
            if (!broadcast.CreatedBy.HasValue)
                return;

            var actor = await ActorNameAsync(actorId);
            var outcome = approved ? "phê duyệt" : "từ chối duyệt";
            BroadcastNotifications.Add(_context, broadcast, broadcast.CreatedBy.Value, approved ? "NTF-06" : "NTF-08",
                approved ? "Bản tin được phê duyệt" : "Bản tin bị từ chối duyệt",
                $"Bản tin {broadcast.BroadcastName} đã được {outcome} bởi {actor}.");
        }

        private async Task<string> ActorNameAsync(Guid? actorId) =>
            await _context.Users.AsNoTracking().Where(user => user.Id == actorId)
                .Select(user => user.FullName).FirstOrDefaultAsync() ?? "người dùng";

        private async Task<HashSet<Guid>> GetAncestorFacilityIdsAsync(Guid facilityId)
        {
            var facilities = await GetOrganizationFacilitiesAsync(facilityId);
            var ancestors = new HashSet<Guid>();
            var current = facilityId;
            while (facilities.TryGetValue(current, out var parentId) && parentId is Guid parent &&
                parent != facilityId && facilities.ContainsKey(parent) && ancestors.Add(parent))
                current = parent;
            return ancestors;
        }

        private async Task<List<Guid>> GetAllSubFacilityIdsAsync(Guid parentFacilityId)
        {
            var facilities = await GetOrganizationFacilitiesAsync(parentFacilityId);
            var children = facilities.Where(pair => pair.Value.HasValue)
                .ToLookup(pair => pair.Value!.Value, pair => pair.Key);
            var visited = new HashSet<Guid> { parentFacilityId };
            var pending = new Queue<Guid>();
            if (facilities.ContainsKey(parentFacilityId))
                pending.Enqueue(parentFacilityId);

            while (pending.TryDequeue(out var current))
            {
                foreach (var child in children[current])
                    if (visited.Add(child))
                        pending.Enqueue(child);
            }

            visited.Remove(parentFacilityId);
            return visited.ToList();
        }

        /// <summary>
        /// Dựng cây cơ sở từ mọi cơ sở chưa xóa (kể cả đang tắt) để cơ sở con dưới một cơ sở trung gian bị tắt
        /// vẫn thuộc cây phân cấp.
        /// </summary>
        private Task<Dictionary<Guid, Guid?>> GetOrganizationFacilitiesAsync(Guid facilityId) =>
            _context.Facilities.AsNoTracking().Where(facility => !facility.IsDeleted &&
                _context.Facilities.Any(root => root.Id == facilityId && !root.IsDeleted &&
                    root.OrganizationId == facility.OrganizationId))
                .ToDictionaryAsync(facility => facility.Id, facility => facility.ParentId);
    }
}
