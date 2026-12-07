using System;
using System.ComponentModel.DataAnnotations;

namespace MTC_System.DTOs.Invoices;

/// <summary>
/// Yêu cầu khách hàng tạo đơn thanh toán (Checkout) cho gói cước:
/// Đăng ký mới / Gia hạn / Nâng cấp / Hạ cấp.
/// </summary>
public sealed class InvoiceCheckoutRequestDto
{
    /// <summary>
    /// Bắt buộc đối với System Admin khi tạo giúp cho tổ chức;
    /// với Admin tổ chức hệ thống sẽ tự lấy từ JWT claim organizationId.
    /// </summary>
    public Guid? OrganizationId { get; set; }

    [Required(ErrorMessage = "Vui lòng chọn gói cước.")]
    public Guid PackageId { get; set; }

    /// <summary>
    /// Tùy chọn: "Đăng ký mới" | "Gia hạn" | "Nâng cấp" | "Hạ cấp".
    /// Nếu để trống, hệ thống tự xác định dựa theo gói đang dùng của tổ chức.
    /// </summary>
    [StringLength(50)]
    public string? TransactionType { get; set; }

    public bool AutoRenew { get; set; } = true;

    [StringLength(50)]
    public string PaymentMethod { get; set; } = "Chuyển khoản ngân hàng";

    [StringLength(500)]
    public string? Notes { get; set; }
}

/// <summary>
/// Khách hàng bấm "Tôi đã chuyển khoản" để đẩy hóa đơn sang trạng thái "Đang xử lý" chờ Admin xác nhận.
/// </summary>
public sealed class InvoiceSubmitPaymentDto
{
    [StringLength(50)]
    public string? PaymentMethod { get; set; }

    [StringLength(200)]
    public string? PaymentReference { get; set; }

    [StringLength(500)]
    public string? Notes { get; set; }
}

/// <summary>
/// System Admin xác nhận đã nhận thanh toán từ khách hàng.
/// </summary>
public sealed class InvoiceConfirmDto
{
    [StringLength(50)]
    public string? PaymentMethod { get; set; }

    [StringLength(500)]
    public string? Notes { get; set; }
}

/// <summary>
/// Hủy / Từ chối hóa đơn chưa thanh toán.
/// </summary>
public sealed class InvoiceCancelDto
{
    [StringLength(500)]
    public string? Reason { get; set; }
}

public sealed class BankTransferInstructionDto
{
    public string BankName { get; set; } = "Vietcombank (VCB)";
    public string AccountNumber { get; set; } = "1029384756";
    public string AccountHolder { get; set; } = "CONG TY CO PHAN ALTA MEDIA";
    public string TransferContent { get; set; } = string.Empty;
    public decimal AmountDue { get; set; }
}

public sealed class InvoiceResponseDto
{
    public Guid Id { get; set; }
    public string InvoiceCode { get; set; } = string.Empty;
    public Guid OrganizationId { get; set; }
    public string OrganizationName { get; set; } = string.Empty;
    public Guid SubscriptionId { get; set; }
    public Guid? TargetPackageId { get; set; }
    public string? TargetPackageCode { get; set; }
    public string? TargetPackageName { get; set; }
    public decimal Amount { get; set; }
    public decimal Discount { get; set; }
    public decimal AmountDue { get; set; }
    public int BonusDays { get; set; }
    public string Status { get; set; } = string.Empty;
    public string TransactionType { get; set; } = string.Empty;
    public DateTimeOffset? PaidAt { get; set; }
    public string? PaymentMethod { get; set; }
    public string? Notes { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public BankTransferInstructionDto? PaymentInstruction { get; set; }
}
