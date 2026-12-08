using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MTC_System.Common;
using MTC_System.DTOs.Invoices;
using MTC_System.Services;

namespace MTC_System.Controllers;

/// <summary>
/// Quản lý Checkout gói cước B2B, Lịch sử hóa đơn (USR-PKG-03 / SYS-PKG-06)
/// và Luồng Admin xác nhận thanh toán thủ công.
/// </summary>
[Authorize]
[ApiController]
[Route("api/[controller]")]
public sealed class InvoicesController : ControllerBase
{
    private readonly IInvoiceService _invoiceService;

    public InvoicesController(IInvoiceService invoiceService)
    {
        _invoiceService = invoiceService;
    }

    /// <summary>
    /// Xem danh sách hóa đơn:
    /// - System Admin: xem toàn bộ hệ thống (hỗ trợ lọc theo organizationId, status, transactionType, search).
    /// - Tổ chức khách hàng: chỉ xem lịch sử hóa đơn của chính tổ chức mình.
    /// </summary>
    [HttpGet]
    public async Task<ActionResult<ApiResponse<List<InvoiceResponseDto>>>> GetAll(
        [FromQuery] Guid? organizationId = null,
        [FromQuery] string? status = null,
        [FromQuery] string? transactionType = null,
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        var scope = User.GetUserScope();
        var result = await _invoiceService.GetAllAsync(scope, organizationId, status, transactionType, search, ct);
        return result.Success ? Ok(result) : BadRequest(result);
    }

    /// <summary>
    /// Xem chi tiết 1 hóa đơn (kèm thông tin chuyển khoản nếu chưa thanh toán).
    /// </summary>
    [HttpGet("{id:guid}")]
    public async Task<ActionResult<ApiResponse<InvoiceResponseDto>>> GetById(Guid id, CancellationToken ct = default)
    {
        var scope = User.GetUserScope();
        var result = await _invoiceService.GetByIdAsync(id, scope, ct);
        if (!result.Success)
        {
            if (result.Message.Contains("không có quyền", StringComparison.OrdinalIgnoreCase))
                return StatusCode(403, result);
            return NotFound(result);
        }
        return Ok(result);
    }

    /// <summary>
    /// Bước 1 (Khách hàng chọn gói & tạo đơn Checkout):
    /// Tạo hóa đơn trạng thái "Chờ thanh toán" kèm hướng dẫn chuyển khoản ngân hàng.
    /// </summary>
    [HttpPost("checkout")]
    [Authorize(Roles = "ADMINISTRATOR,Administrator")]
    public async Task<ActionResult<ApiResponse<InvoiceResponseDto>>> Checkout(
        [FromBody] InvoiceCheckoutRequestDto dto,
        CancellationToken ct = default)
    {
        var scope = User.GetUserScope();
        var result = await _invoiceService.CheckoutAsync(dto, scope, ct);
        if (!result.Success) return BadRequest(result);
        return CreatedAtAction(nameof(GetById), new { id = result.Data!.Id }, result);
    }

    /// <summary>
    /// Bước 2 (Khách hàng bấm "Tôi đã thanh toán / chuyển khoản"):
    /// Chuyển hóa đơn sang "Đang xử lý" và gửi thông báo chờ duyệt cho System Admin.
    /// </summary>
    [HttpPost("{id:guid}/submit-payment")]
    [Authorize(Roles = "ADMINISTRATOR,Administrator")]
    public async Task<ActionResult<ApiResponse<InvoiceResponseDto>>> SubmitPayment(
        Guid id,
        [FromBody] InvoiceSubmitPaymentDto? dto = null,
        CancellationToken ct = default)
    {
        var scope = User.GetUserScope();
        var result = await _invoiceService.SubmitPaymentAsync(id, dto, scope, ct);
        if (!result.Success)
        {
            if (result.Message.Contains("không có quyền", StringComparison.OrdinalIgnoreCase))
                return StatusCode(403, result);
            return BadRequest(result);
        }
        return Ok(result);
    }

    /// <summary>
    /// Bước 3 (System Admin bấm "Xác nhận đã nhận tiền"):
    /// Chuyển hóa đơn sang "Đã thanh toán", kích hoạt/gia hạn/đổi gói cước, ghi nhận doanh thu và gửi Email xác nhận.
    /// </summary>
    [HttpPost("{id:guid}/confirm")]
    [Authorize(Roles = "ADMINISTRATOR,Administrator")]
    public async Task<ActionResult<ApiResponse<InvoiceResponseDto>>> ConfirmPayment(
        Guid id,
        [FromBody] InvoiceConfirmDto? dto = null,
        CancellationToken ct = default)
    {
        var scope = User.GetUserScope();
        if (scope.OrganizationId.HasValue || !scope.IsSystemAdministrator)
            return StatusCode(403, ApiResponse<InvoiceResponseDto>.Fail("Chỉ Quản trị viên hệ thống (System Admin) mới có quyền xác nhận thanh toán."));

        var result = await _invoiceService.ConfirmPaymentAsync(id, dto, scope, ct);
        return result.Success ? Ok(result) : BadRequest(result);
    }

    /// <summary>
    /// Hủy hoặc từ chối hóa đơn chưa thanh toán.
    /// </summary>
    [HttpPost("{id:guid}/cancel")]
    [Authorize(Roles = "ADMINISTRATOR,Administrator")]
    public async Task<ActionResult<ApiResponse<InvoiceResponseDto>>> Cancel(
        Guid id,
        [FromBody] InvoiceCancelDto? dto = null,
        CancellationToken ct = default)
    {
        var scope = User.GetUserScope();
        var result = await _invoiceService.CancelAsync(id, dto, scope, ct);
        if (!result.Success)
        {
            if (result.Message.Contains("không có quyền", StringComparison.OrdinalIgnoreCase))
                return StatusCode(403, result);
            return BadRequest(result);
        }
        return Ok(result);
    }
}
