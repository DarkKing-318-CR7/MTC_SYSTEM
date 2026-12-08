using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using MTC_System.Common;
using MTC_System.DTOs.Payments;
using MTC_System.Services;

namespace MTC_System.Controllers;

/// <summary>
/// Cổng thanh toán trực tuyến VNPay Sandbox / Production (v2.1.0).
/// Gắn trực tiếp với bảng Invoices & luồng kích hoạt gói cước.
/// </summary>
[Authorize]
[ApiController]
[Route("api/payments")]
public sealed class PaymentsController : ControllerBase
{
    private readonly IVnPayService _vnPayService;
    private readonly IConfiguration _configuration;

    public PaymentsController(IVnPayService vnPayService, IConfiguration configuration)
    {
        _vnPayService = vnPayService;
        _configuration = configuration;
    }

    /// <summary>
    /// Tạo link thanh toán VNPay cho 1 hóa đơn đang ở trạng thái "Chờ thanh toán" / "Đang xử lý".
    /// Frontend nhận PaymentUrl rồi chuyển hướng trình duyệt sang trang VNPay.
    /// </summary>
    [HttpPost("vnpay-create")]
    [Authorize(Roles = "ADMINISTRATOR,Administrator")]
    public async Task<ActionResult<ApiResponse<VnPayCreatePaymentResponseDto>>> CreateVnPayPayment(
        [FromBody] VnPayCreatePaymentRequestDto dto,
        CancellationToken ct = default)
    {
        var scope = User.GetUserScope();
        var clientIp = HttpContext.Request.Headers["X-Forwarded-For"].FirstOrDefault()?.Split(',').FirstOrDefault()?.Trim()
            ?? HttpContext.Connection.RemoteIpAddress?.ToString()
            ?? "127.0.0.1";
        var fallbackReturnUrl = $"{Request.Scheme}://{Request.Host}/api/payments/vnpay-return";

        var result = await _vnPayService.CreatePaymentUrlAsync(dto, scope, clientIp, fallbackReturnUrl, ct);
        return result.Success ? Ok(result) : BadRequest(result);
    }

    /// <summary>
    /// Return URL: Trình duyệt khách hàng quay về đây sau khi hoàn tất hoặc hủy trên cổng VNPay.
    /// Nếu có cấu hình VnPay:FrontendReturnUrl sẽ tự động redirect về trang kết quả của Frontend;
    /// ngược lại trả JSON ApiResponse&lt;VnPayCallbackResultDto&gt;.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("vnpay-return")]
    public async Task<IActionResult> VnPayReturn(CancellationToken ct = default)
    {
        var result = await _vnPayService.ProcessReturnAsync(Request.Query, ct);

        var frontendReturnUrl = _configuration["VnPay:FrontendReturnUrl"];
        if (!string.IsNullOrWhiteSpace(frontendReturnUrl))
        {
            var separator = frontendReturnUrl.Contains('?') ? "&" : "?";
            var redirectUrl =
                $"{frontendReturnUrl}{separator}success={(result.IsSuccess ? "true" : "false")}" +
                $"&invoiceCode={WebUtility.UrlEncode(result.InvoiceCode)}" +
                $"&responseCode={WebUtility.UrlEncode(result.ResponseCode)}" +
                $"&message={WebUtility.UrlEncode(result.Message)}";
            return Redirect(redirectUrl);
        }

        if (!result.IsValidSignature)
            return BadRequest(ApiResponse<VnPayCallbackResultDto>.Fail(result.Message));

        return result.IsSuccess
            ? Ok(ApiResponse<VnPayCallbackResultDto>.Ok(result, result.Message))
            : BadRequest(ApiResponse<VnPayCallbackResultDto>.Fail(result.Message));
    }

    /// <summary>
    /// IPN URL (Server-to-Server): VNPay tự động gọi ngầm về đây để xác nhận kết quả thanh toán.
    /// URL đăng ký với VNPay: https://&lt;domain-hoac-devtunnel&gt;/api/payments/vnpay-ipn
    /// Bắt buộc trả JSON {"RspCode":"00","Message":"Confirm Success"} đúng chuẩn VNPay.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("vnpay-ipn")]
    public async Task<ActionResult<VnPayIpnResponseDto>> VnPayIpn(CancellationToken ct = default)
    {
        var ipnResponse = await _vnPayService.ProcessIpnAsync(Request.Query, ct);
        return Ok(ipnResponse);
    }
}
