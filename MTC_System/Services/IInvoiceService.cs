using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MTC_System.Common;
using MTC_System.DTOs.Invoices;

namespace MTC_System.Services;

public interface IInvoiceService
{
    Task<ApiResponse<List<InvoiceResponseDto>>> GetAllAsync(
        UserScopeContext scope,
        Guid? organizationId,
        string? status,
        string? transactionType,
        string? search,
        CancellationToken ct = default);

    Task<ApiResponse<InvoiceResponseDto>> GetByIdAsync(
        Guid id,
        UserScopeContext scope,
        CancellationToken ct = default);

    Task<ApiResponse<InvoiceResponseDto>> CheckoutAsync(
        InvoiceCheckoutRequestDto dto,
        UserScopeContext scope,
        CancellationToken ct = default);

    Task<ApiResponse<InvoiceResponseDto>> SubmitPaymentAsync(
        Guid id,
        InvoiceSubmitPaymentDto? dto,
        UserScopeContext scope,
        CancellationToken ct = default);

    Task<ApiResponse<InvoiceResponseDto>> ConfirmPaymentAsync(
        Guid id,
        InvoiceConfirmDto? dto,
        UserScopeContext scope,
        CancellationToken ct = default);

    Task<ApiResponse<InvoiceResponseDto>> CancelAsync(
        Guid id,
        InvoiceCancelDto? dto,
        UserScopeContext scope,
        CancellationToken ct = default);

    /// <summary>
    /// Xác nhận hóa đơn tự động từ cổng thanh toán (VNPay IPN / Return URL) theo mã hóa đơn.
    /// Trả về (RspCode, Message, Invoice) tương thích chuẩn VNPay IPN:
    /// "00" = Thành công, "01" = Không tìm thấy đơn, "02" = Đơn đã xác nhận, "04" = Sai số tiền, "99" = Lỗi khác.
    /// </summary>
    Task<(string RspCode, string Message, InvoiceResponseDto? Invoice)> ConfirmPaymentByGatewayAsync(
        string invoiceCode,
        decimal paidAmountVnd,
        string paymentMethod,
        string? gatewayTransactionNo,
        string? bankCode,
        CancellationToken ct = default);
}
