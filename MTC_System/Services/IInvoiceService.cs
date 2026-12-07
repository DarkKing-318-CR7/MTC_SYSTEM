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
}
