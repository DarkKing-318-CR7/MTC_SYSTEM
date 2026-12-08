using System;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using MTC_System.DTOs.Invoices;

namespace MTC_System.DTOs.Payments;

public sealed class VnPayCreatePaymentRequestDto
{
    [Required(ErrorMessage = "Vui lòng truyền mã hóa đơn (InvoiceId).")]
    public Guid InvoiceId { get; set; }

    /// <summary>Ngôn ngữ giao diện cổng VNPay: "vn" hoặc "en"</summary>
    [StringLength(10)]
    public string Locale { get; set; } = "vn";

    /// <summary>Tùy chọn chọn sẵn ngân hàng trên VNPay (VD: "NCB", "VNPAYQR", "INTCARD")</summary>
    [StringLength(30)]
    public string? BankCode { get; set; }

    /// <summary>Tùy chọn ghi đè URL quay về (mặc định đọc từ VnPay:ReturnUrl)</summary>
    [StringLength(500)]
    public string? ReturnUrl { get; set; }
}

public sealed class VnPayCreatePaymentResponseDto
{
    public Guid InvoiceId { get; set; }
    public string InvoiceCode { get; set; } = string.Empty;
    public string TxnRef { get; set; } = string.Empty;
    public decimal AmountDue { get; set; }
    public string PaymentUrl { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class VnPayCallbackResultDto
{
    public bool IsValidSignature { get; set; }
    public bool IsSuccess { get; set; }
    public string ResponseCode { get; set; } = string.Empty;
    public string TransactionStatus { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string TxnRef { get; set; } = string.Empty;
    public string InvoiceCode { get; set; } = string.Empty;
    public string? TransactionNo { get; set; }
    public string? BankCode { get; set; }
    public decimal AmountVnd { get; set; }
    public InvoiceResponseDto? Invoice { get; set; }
}

/// <summary>
/// Format JSON chuẩn bắt buộc theo đặc tả VNPay IPN: {"RspCode":"00","Message":"Confirm Success"}
/// </summary>
public sealed class VnPayIpnResponseDto
{
    [JsonPropertyName("RspCode")]
    public string RspCode { get; set; } = "99";

    [JsonPropertyName("Message")]
    public string Message { get; set; } = "Unknown error";
}
