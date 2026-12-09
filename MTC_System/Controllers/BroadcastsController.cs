using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MTC_System.Common;
using MTC_System.Data;
using MTC_System.DTOs;
using MTC_System.Services;
using MTC_System.Services.Interfaces;
using MTC_System.Models;

namespace MTC_System.Controllers
{
    /// <summary>
    /// [Dev 3] Controller Quản lý Bản tin & Lập lịch phát
    /// Đáp ứng tiêu chuẩn phân hệ USR-BRD-01 -> USR-BRD-11, Quản lý 9 trạng thái & Thuật toán quét trùng lịch (Issue #15)
    /// </summary>
    [Authorize]
    [Route("api/[controller]")]
    [ApiController]
    public class BroadcastsController : ControllerBase
    {
        private readonly IBroadcastService _broadcastService;
        private readonly MyDbContext _db;
        private Task<BroadcastAccess>? _access;
        private const string ManageRoles = "ADMINISTRATOR,Administrator,CREATOR,Creator";

        public BroadcastsController(IBroadcastService broadcastService, MyDbContext db)
        {
            _broadcastService = broadcastService;
            _db = db;
        }

        private bool IsAdministrator => User.IsInRole("ADMINISTRATOR") || User.IsInRole("Administrator");
        private bool CanManageBroadcasts => IsAdministrator || User.IsInRole("CREATOR") || User.IsInRole("Creator");
        private bool CanReviewBroadcasts => IsAdministrator || User.IsInRole("APPROVER") || User.IsInRole("Approver");

        private UserScopeContext GetBroadcastUser()
        {
            var user = User.GetUserScope();
            return user with { IsSystemAdministrator = IsAdministrator && !user.OrganizationId.HasValue };
        }

        private Task<BroadcastAccess> GetAccessAsync() =>
            _access ??= BroadcastAccess.LoadAsync(_db, GetBroadcastUser(), HttpContext.RequestAborted);

        private async Task<Broadcast> RequireBroadcastAsync(Guid id, bool write)
        {
            var access = await GetAccessAsync();
            var broadcast = await _db.Broadcasts.AsNoTracking()
                .SingleOrDefaultAsync(b => b.Id == id && !b.IsDeleted, HttpContext.RequestAborted)
                ?? throw DeviceModuleException.NotFound("Không tìm thấy bản tin.");
            RequireOrganization(broadcast.OrganizationId);
            access.RequireFacility(broadcast.FacilityId, write);
            return broadcast;
        }

        private void RequireOrganization(Guid organizationId)
        {
            var user = GetBroadcastUser();
            if ((!user.IsSystemAdministrator && user.OrganizationId != organizationId) || organizationId == Guid.Empty)
                throw DeviceModuleException.Forbidden("Không có quyền thao tác với bản tin của tổ chức này.");
        }

        private async Task<Broadcast> RequireScheduleAsync(Guid id)
        {
            var schedule = await _db.BroadcastSchedules.AsNoTracking()
                .SingleOrDefaultAsync(s => s.Id == id && !s.IsDeleted, HttpContext.RequestAborted)
                ?? throw DeviceModuleException.NotFound("Không tìm thấy lịch phát.");
            return await RequireBroadcastAsync(schedule.BroadcastId, write: true);
        }

        private async Task RequireDevicesAsync(BroadcastAccess access, Guid organizationId, Guid facilityId, IEnumerable<Guid> deviceIds)
        {
            var ids = deviceIds.Distinct().ToArray();
            if (ids.Length == 0)
                return;

            var devices = await _db.Devices.AsNoTracking()
                .Where(d => ids.Contains(d.Id) && d.OrganizationId == organizationId && !d.IsDeleted)
                .Select(d => d.FacilityId).ToListAsync(HttpContext.RequestAborted);
            if (devices.Count != ids.Length || devices.Any(id => !access.CanTargetDevice(facilityId, id)))
                throw DeviceModuleException.Forbidden("Thiết bị phát phải thuộc cơ sở tạo bản tin hoặc cơ sở cấp dưới đang hoạt động.");
        }

        private void ApplyRoleFlags(BroadcastActionFlags? flags)
        {
            if (flags is null)
                return;

            bool manage = CanManageBroadcasts;
            bool review = CanReviewBroadcasts;
            flags.CanEdit &= manage;
            flags.CanDelete &= manage;
            flags.CanApprove &= review;
            flags.CanReject &= review;
            flags.CanCancel &= manage;
            flags.CanPause &= manage;
            flags.CanResume &= manage;
        }

        /// <summary>
        /// USR-BRD-01: Xem danh sách bản tin (Hỗ trợ phân trang, lọc theo Loại bản tin, Trạng thái, Cơ sở/Thiết bị, Thời gian bắt đầu phát, Từ khóa, Hình thức tạo)
        /// </summary>
        [HttpGet]
        [Authorize(Roles = "ADMINISTRATOR,Administrator,CREATOR,Creator,APPROVER,Approver")]
        public async Task<IActionResult> GetList(
            [FromQuery] Guid? facilityId,
            [FromQuery] Guid? organizationId,
            [FromQuery] string? status,
            [FromQuery] string? broadcastType,
            [FromQuery] string? search,
            [FromQuery] int pageIndex = 1,
            [FromQuery] int pageSize = 10,
            [FromQuery] Guid? requestingFacilityId = null,
            [FromQuery] Guid? deviceId = null,
            [FromQuery] DateTimeOffset? startDateFrom = null,
            [FromQuery] DateTimeOffset? startDateTo = null,
            [FromQuery] DateTimeOffset? fromDate = null,
            [FromQuery] DateTimeOffset? toDate = null,
            [FromQuery] string? broadcastForm = null)
        {
            var userScope = GetBroadcastUser();
            var access = await GetAccessAsync();
            organizationId = userScope.OrganizationId ?? organizationId;

            var effectiveFrom = startDateFrom ?? fromDate;
            var effectiveTo = startDateTo ?? toDate;

            var effectiveFacilityId = GetBroadcastUser().FacilityId;
            var res = await _broadcastService.GetListAsync(
                facilityId,
                organizationId,
                status,
                broadcastType,
                search,
                pageIndex,
                pageSize,
                effectiveFacilityId,
                deviceId,
                effectiveFrom,
                effectiveTo,
                broadcastForm,
                access.ReadableFacilities());

            foreach (var item in res.Data?.Items ?? [])
                ApplyRoleFlags(item);
            return Ok(res);
        }

        /// <summary>
        /// USR-BRD-03: Xem thông tin bản tin chi tiết (Bản tin của cơ sở cha cho phép cơ sở con xem chi tiết theo USR-BRD-01)
        /// </summary>
        [HttpGet("{id}")]
        [Authorize(Roles = "ADMINISTRATOR,Administrator,CREATOR,Creator,APPROVER,Approver")]
        public async Task<IActionResult> GetById(Guid id, [FromQuery] Guid? requestingFacilityId = null)
        {
            await RequireBroadcastAsync(id, write: false);
            var effectiveFacilityId = GetBroadcastUser().FacilityId;
            var res = await _broadcastService.GetByIdAsync(id, effectiveFacilityId);
            if (!res.Success) return NotFound(res);
            ApplyRoleFlags(res.Data);
            return Ok(res);
        }

        /// <summary>
        /// USR-BRD-Content: Lấy nội dung đa phương tiện hoặc cấu hình phát sóng của bản tin
        /// Yêu cầu xác thực: User Bearer JWT hoặc DeviceBearer JWT (kiểm tra phân quyền phạm vi tổ chức)
        /// </summary>
        [HttpGet("{id:guid}/content")]
        [Authorize(AuthenticationSchemes = $"{Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme},DeviceBearer")]
        public async Task<IActionResult> GetContent(Guid id, [FromQuery] Guid? requestingFacilityId = null)
        {
            bool isDevice = !string.IsNullOrEmpty(User.FindFirst("token_version")?.Value);
            if (!isDevice)
            {
                if (!CanManageBroadcasts && !CanReviewBroadcasts)
                    return Forbid();
                await RequireBroadcastAsync(id, write: false);
            }

            var res = await _broadcastService.GetByIdAsync(id, GetBroadcastUser().FacilityId);
            if (!res.Success || res.Data == null) return NotFound(res);

            var broadcast = res.Data;
            if (isDevice)
            {
                var deviceIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (!Guid.TryParse(deviceIdClaim, out var deviceId)) return Forbid();

                var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deviceId && !d.IsDeleted);
                if (device == null || device.OrganizationId != broadcast.OrganizationId || !device.ActiveStatus || !device.IsActivated)
                    return Forbid();

                bool isAssigned = await _db.BroadcastDevices.AsNoTracking().AnyAsync(bd =>
                    bd.DeviceId == device.Id && !bd.IsDeleted &&
                    _db.BroadcastSchedules.Any(s => s.Id == bd.BroadcastScheduleId && s.BroadcastId == broadcast.Id && !s.IsDeleted));

                if (!isAssigned)
                {
                    var mediaService = HttpContext.RequestServices.GetRequiredService<IMediaService>();
                    if (!await mediaService.CanAccessFacilityAsync(device.OrganizationId, broadcast.FacilityId, device.FacilityId, HttpContext.RequestAborted))
                        return Forbid();
                }
            }

            if (broadcast.MediaId.HasValue)
            {
                return Redirect($"/api/media/{broadcast.MediaId.Value}/stream");
            }

            return Ok(ApiResponse<object>.Ok(new
            {
                broadcastId = broadcast.Id,
                broadcastName = broadcast.BroadcastName,
                broadcastCode = broadcast.BroadcastCode,
                mediaId = broadcast.MediaId,
                playlistId = broadcast.PlaylistId,
                templateId = broadcast.TemplateId,
                status = broadcast.Status
            }, "Nội dung phát sóng của bản tin."));
        }

        /// <summary>
        /// USR-BRD-02: Thêm bản tin (Kiểm tra trùng lịch theo Chế độ Cơ sở/Thiết bị, khóa thời lượng Playlist, hỗ trợ phát qua ngày)
        /// </summary>
        [HttpPost]
        [Authorize(Roles = "ADMINISTRATOR,Administrator,CREATOR,Creator")]
        public async Task<IActionResult> Create([FromBody] CreateBroadcastDto dto)
        {
            var userScope = GetBroadcastUser();
            if (User.Identity?.IsAuthenticated != true || userScope.UserId is not Guid creatorId || creatorId == Guid.Empty)
                throw DeviceModuleException.Unauthorized("Không xác định được tài khoản tạo bản tin.");

            if (dto.OrganizationId == Guid.Empty && userScope.OrganizationId.HasValue)
            {
                dto.OrganizationId = userScope.OrganizationId.Value;
            }
            if (dto.FacilityId == Guid.Empty && userScope.FacilityId.HasValue)
            {
                dto.FacilityId = userScope.FacilityId.Value;
            }

            var access = await GetAccessAsync();
            RequireOrganization(dto.OrganizationId);
            access.RequireFacility(dto.FacilityId, write: true);
            await RequireDevicesAsync(access, dto.OrganizationId, dto.FacilityId,
                (dto.Schedules ?? []).SelectMany(s => s.DeviceIds ?? []));
            var res = await _broadcastService.CreateAsync(dto, creatorId);
            ApplyRoleFlags(res.Data);
            if (!res.Success) return BadRequest(res);
            return CreatedAtAction(nameof(GetById), new { id = res.Data!.Id }, res);
        }

        /// <summary>
        /// Thuật toán Quét Trùng Lịch (Conflict Detection Engine - Issue #15):
        /// Kiểm tra trước xung đột lịch phát theo chế độ Cơ sở / Thiết bị trước khi bấm lưu
        /// </summary>
        [HttpPost("check-conflict")]
        [Authorize(Roles = "ADMINISTRATOR,Administrator,CREATOR,Creator,APPROVER,Approver")]
        public async Task<IActionResult> CheckConflict([FromBody] CheckConflictRequestDto dto)
        {
            var userScope = GetBroadcastUser();
            if (dto.OrganizationId == Guid.Empty && userScope.OrganizationId.HasValue)
            {
                dto.OrganizationId = userScope.OrganizationId.Value;
            }

            if (dto.FacilityId == Guid.Empty && userScope.FacilityId.HasValue)
                dto.FacilityId = userScope.FacilityId.Value;

            var access = await GetAccessAsync();
            RequireOrganization(dto.OrganizationId);
            access.RequireFacility(dto.FacilityId, write: true);
            await RequireDevicesAsync(access, dto.OrganizationId, dto.FacilityId, dto.DeviceIds ?? []);
            var res = await _broadcastService.CheckConflictApiAsync(dto);
            return Ok(res);
        }

        /// <summary>
        /// USR-BRD-04: Chỉnh sửa bản tin (Chỉ sửa bản tin Chờ duyệt, chặn cơ sở con sửa bản tin của cha - USR-BRD-01)
        /// </summary>
        [HttpPut("{id}")]
        [Authorize(Roles = "ADMINISTRATOR,Administrator,CREATOR,Creator")]
        public async Task<IActionResult> Update(Guid id, [FromBody] UpdateBroadcastDto dto, [FromQuery] Guid? requestingFacilityId = null)
        {
            var broadcast = await RequireBroadcastAsync(id, write: true);
            await RequireDevicesAsync(await GetAccessAsync(), broadcast.OrganizationId, broadcast.FacilityId,
                (dto.Schedules ?? []).SelectMany(schedule => schedule.DeviceIds ?? []));
            var effectiveFacilityId = GetBroadcastUser().FacilityId;
            var res = await _broadcastService.UpdateAsync(id, dto, effectiveFacilityId, GetBroadcastUser().UserId);
            if (!res.Success) return BadRequest(res);
            ApplyRoleFlags(res.Data);
            return Ok(res);
        }

        /// <summary>
        /// USR-BRD-05: Xóa bản tin (Chỉ xóa bản tin Chờ duyệt, Từ chối duyệt hoặc Đã hủy; chặn cơ sở con xóa của cha - USR-BRD-01)
        /// </summary>
        [HttpDelete("{id}")]
        [Authorize(Roles = "ADMINISTRATOR,Administrator,CREATOR,Creator")]
        public async Task<IActionResult> Delete(Guid id, [FromQuery] Guid? requestingFacilityId = null)
        {
            await RequireBroadcastAsync(id, write: true);
            var effectiveFacilityId = GetBroadcastUser().FacilityId;
            var res = await _broadcastService.DeleteAsync(id, effectiveFacilityId, GetBroadcastUser().UserId);
            if (!res.Success) return BadRequest(res);
            return Ok(res);
        }

        /// <summary>
        /// USR-BRD-06: Duyệt bản tin (Chỉ duyệt bản tin Chờ duyệt; bản tin ưu tiên duyệt sau phát đè lên bản tin duyệt trước)
        /// </summary>
        [HttpPost("{id}/approve")]
        [Authorize(Roles = "ADMINISTRATOR,Administrator,APPROVER,Approver")]
        public async Task<IActionResult> Approve(Guid id, [FromBody] ApproveBroadcastDto dto, [FromQuery] Guid? requestingFacilityId = null)
        {
            await RequireBroadcastAsync(id, write: true);
            var user = GetBroadcastUser();
            var res = await _broadcastService.ApproveAsync(id, dto, user.FacilityId, user.UserId);
            if (!res.Success) return BadRequest(res);
            ApplyRoleFlags(res.Data);
            return Ok(res);
        }

        /// <summary>
        /// USR-BRD-07: Từ chối phê duyệt (Chỉ với bản tin Chờ duyệt. Lý do tối đa 510 ký tự)
        /// </summary>
        [HttpPost("{id}/reject")]
        [Authorize(Roles = "ADMINISTRATOR,Administrator,APPROVER,Approver")]
        public async Task<IActionResult> Reject(Guid id, [FromBody] RejectBroadcastDto dto, [FromQuery] Guid? requestingFacilityId = null)
        {
            await RequireBroadcastAsync(id, write: true);
            var user = GetBroadcastUser();
            var res = await _broadcastService.RejectAsync(id, dto, user.FacilityId, user.UserId);
            if (!res.Success) return BadRequest(res);
            ApplyRoleFlags(res.Data);
            return Ok(res);
        }

        /// <summary>
        /// USR-BRD-08: Hủy bản tin (Chỉ hủy bản tin Đã duyệt)
        /// </summary>
        [HttpPost("{id}/cancel")]
        [Authorize(Roles = ManageRoles)]
        public async Task<IActionResult> Cancel(Guid id, [FromBody] CancelBroadcastDto dto, [FromQuery] Guid? requestingFacilityId = null)
        {
            await RequireBroadcastAsync(id, write: true);
            var effectiveFacilityId = GetBroadcastUser().FacilityId;
            var res = await _broadcastService.CancelAsync(id, dto, effectiveFacilityId, GetBroadcastUser().UserId);
            if (!res.Success) return BadRequest(res);
            return Ok(res);
        }

        /// <summary>
        /// USR-BRD-09: Dừng phát (Chỉ với bản tin Đang phát; không áp dụng cho bản tin ưu tiên)
        /// </summary>
        [HttpPost("{id}/pause")]
        [Authorize(Roles = ManageRoles)]
        public async Task<IActionResult> Pause(Guid id, [FromBody] PauseBroadcastDto dto, [FromQuery] Guid? requestingFacilityId = null)
        {
            await RequireBroadcastAsync(id, write: true);
            var effectiveFacilityId = GetBroadcastUser().FacilityId;
            var res = await _broadcastService.PauseAsync(id, dto, effectiveFacilityId, GetBroadcastUser().UserId);
            if (!res.Success) return BadRequest(res);
            ApplyRoleFlags(res.Data);
            return Ok(res);
        }

        /// <summary>
        /// USR-BRD-10: Tiếp tục phát (Chỉ với bản tin Tạm ngưng; không áp dụng cho bản tin ưu tiên)
        /// </summary>
        [HttpPost("{id}/resume")]
        [Authorize(Roles = ManageRoles)]
        public async Task<IActionResult> Resume(Guid id, [FromQuery] Guid? requestingFacilityId = null)
        {
            await RequireBroadcastAsync(id, write: true);
            var effectiveFacilityId = GetBroadcastUser().FacilityId;
            var res = await _broadcastService.ResumeAsync(id, effectiveFacilityId, GetBroadcastUser().UserId);
            if (!res.Success) return BadRequest(res);
            ApplyRoleFlags(res.Data);
            return Ok(res);
        }

        /// <summary>
        /// USR-BRD-11: Cơ sở cha xem danh sách bản tin của cơ sở con (tự động nhận diện cơ sở cha từ Token) kèm bộ lọc
        /// </summary>
        [HttpGet("sub-facilities")]
        [Authorize(Roles = "ADMINISTRATOR,Administrator,APPROVER,Approver,CREATOR,Creator")]
        public async Task<IActionResult> GetSubFacilityBroadcastsCurrentUser(
            [FromQuery] string? search,
            [FromQuery] string? status,
            [FromQuery] string? broadcastType,
            [FromQuery] int pageIndex = 1,
            [FromQuery] int pageSize = 10,
            [FromQuery] Guid? subFacilityId = null,
            [FromQuery] Guid? deviceId = null,
            [FromQuery] DateTimeOffset? startDateFrom = null,
            [FromQuery] DateTimeOffset? startDateTo = null,
            [FromQuery] DateTimeOffset? fromDate = null,
            [FromQuery] DateTimeOffset? toDate = null,
            [FromQuery] string? broadcastForm = null)
        {
            var userScope = GetBroadcastUser();
            if (!userScope.FacilityId.HasValue && !userScope.IsSystemAdministrator)
            {
                return BadRequest(ApiResponse<object>.Fail("Người dùng không thuộc cơ sở nào!"));
            }

            var facilityId = userScope.FacilityId ?? Guid.Empty;
            (await GetAccessAsync()).RequireFacility(facilityId, write: true);
            var effectiveFrom = startDateFrom ?? fromDate;
            var effectiveTo = startDateTo ?? toDate;

            var res = await _broadcastService.GetSubFacilityBroadcastsAsync(
                facilityId,
                search,
                status,
                broadcastType,
                pageIndex,
                pageSize,
                subFacilityId,
                deviceId,
                effectiveFrom,
                effectiveTo,
                broadcastForm);

            return Ok(res);
        }

        /// <summary>
        /// USR-BRD-11: Cơ sở cha xem danh sách bản tin của cơ sở con theo parentFacilityId kèm bộ lọc
        /// </summary>
        [HttpGet("sub-facilities/{parentFacilityId}")]
        [Authorize(Roles = "ADMINISTRATOR,Administrator,APPROVER,Approver,CREATOR,Creator")]
        public async Task<IActionResult> GetSubFacilityBroadcasts(
            Guid parentFacilityId,
            [FromQuery] string? search,
            [FromQuery] string? status,
            [FromQuery] string? broadcastType,
            [FromQuery] int pageIndex = 1,
            [FromQuery] int pageSize = 10,
            [FromQuery] Guid? subFacilityId = null,
            [FromQuery] Guid? deviceId = null,
            [FromQuery] DateTimeOffset? startDateFrom = null,
            [FromQuery] DateTimeOffset? startDateTo = null,
            [FromQuery] DateTimeOffset? fromDate = null,
            [FromQuery] DateTimeOffset? toDate = null,
            [FromQuery] string? broadcastForm = null)
        {
            (await GetAccessAsync()).RequireFacility(parentFacilityId, write: true);
            var effectiveFrom = startDateFrom ?? fromDate;
            var effectiveTo = startDateTo ?? toDate;

            var res = await _broadcastService.GetSubFacilityBroadcastsAsync(
                parentFacilityId,
                search,
                status,
                broadcastType,
                pageIndex,
                pageSize,
                subFacilityId,
                deviceId,
                effectiveFrom,
                effectiveTo,
                broadcastForm);

            return Ok(res);
        }

        /// <summary>
        /// USR-BRD-11: Cơ sở cha xem chi tiết bản tin của cơ sở con
        /// </summary>
        [HttpGet("sub-facilities/{parentFacilityId}/{broadcastId}")]
        [Authorize(Roles = "ADMINISTRATOR,Administrator,APPROVER,Approver,CREATOR,Creator")]
        public async Task<IActionResult> GetSubFacilityBroadcastDetail(
            Guid parentFacilityId,
            Guid broadcastId)
        {
            (await GetAccessAsync()).RequireFacility(parentFacilityId, write: true);
            await RequireBroadcastAsync(broadcastId, write: false);
            var res = await _broadcastService.GetSubFacilityBroadcastDetailAsync(parentFacilityId, broadcastId);
            if (!res.Success) return NotFound(res);
            ApplyRoleFlags(res.Data);
            return Ok(res);
        }

        // =========================================================
        // QUẢN LÝ LỊCH PHÁT (BROADCAST SCHEDULES)
        // =========================================================

        /// <summary>
        /// Lấy toàn bộ danh sách lịch phát của bản tin
        /// </summary>
        [HttpGet("{id}/schedules")]
        [Authorize(Roles = "ADMINISTRATOR,Administrator,CREATOR,Creator,APPROVER,Approver")]
        public async Task<IActionResult> GetSchedules(Guid id)
        {
            await RequireBroadcastAsync(id, write: false);
            var res = await _broadcastService.GetSchedulesAsync(id, GetBroadcastUser().FacilityId);
            return Ok(res);
        }

        /// <summary>
        /// Thêm lịch phát mới cho bản tin (quét trùng lịch, kiểm tra phát qua ngày)
        /// </summary>
        [HttpPost("{id}/schedules")]
        [Authorize(Roles = "ADMINISTRATOR,Administrator,CREATOR,Creator")]
        public async Task<IActionResult> AddSchedule(Guid id, [FromBody] CreateBroadcastScheduleDto dto)
        {
            var broadcast = await RequireBroadcastAsync(id, write: true);
            await RequireDevicesAsync(await GetAccessAsync(), broadcast.OrganizationId, broadcast.FacilityId, dto.DeviceIds ?? []);
            var user = GetBroadcastUser();
            var res = await _broadcastService.AddScheduleAsync(id, dto, user.UserId, user.FacilityId);
            if (!res.Success) return BadRequest(res);
            return Ok(res);
        }

        /// <summary>
        /// Cập nhật lịch phát (chặn sửa nếu IsLocked = true)
        /// </summary>
        [HttpPut("schedules/{scheduleId}")]
        [Authorize(Roles = "ADMINISTRATOR,Administrator,CREATOR,Creator")]
        public async Task<IActionResult> UpdateSchedule(Guid scheduleId, [FromBody] UpdateBroadcastScheduleDto dto)
        {
            var broadcast = await RequireScheduleAsync(scheduleId);
            await RequireDevicesAsync(await GetAccessAsync(), broadcast.OrganizationId, broadcast.FacilityId, dto.DeviceIds ?? []);
            var user = GetBroadcastUser();
            var res = await _broadcastService.UpdateScheduleAsync(scheduleId, dto, user.UserId, user.FacilityId);
            if (!res.Success) return BadRequest(res);
            return Ok(res);
        }

        /// <summary>
        /// Xóa lịch phát (chặn xóa nếu IsLocked = true)
        /// </summary>
        [HttpDelete("schedules/{scheduleId}")]
        [Authorize(Roles = "ADMINISTRATOR,Administrator,CREATOR,Creator")]
        public async Task<IActionResult> DeleteSchedule(Guid scheduleId)
        {
            await RequireScheduleAsync(scheduleId);
            var user = GetBroadcastUser();
            var res = await _broadcastService.DeleteScheduleAsync(scheduleId, user.UserId, user.FacilityId);
            if (!res.Success) return BadRequest(res);
            return Ok(res);
        }
    }
}
