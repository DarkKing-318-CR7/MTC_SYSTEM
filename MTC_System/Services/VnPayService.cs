using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MTC_System.Common;
using MTC_System.Data;
using MTC_System.DTOs.Payments;

namespace MTC_System.Services;

/// <summary>
/// Tích hợp cổng thanh toán VNPay 2.1.0 (Sandbox / Production):
/// - Tạo URL thanh toán ký HMAC-SHA512
/// - Xác thực chữ ký Return URL & IPN URL
/// - Tự động kích hoạt hóa đơn & gói cước qua IInvoiceService.ConfirmPaymentByGatewayAsync
/// </summary>
public sealed class VnPayService : IVnPayService
{
    private const string DefaultSandboxUrl = "https://sandbox.vnpaytest.vn/paymentv2/vpcpay.html";
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    private readonly MyDbContext _db;
    private readonly IInvoiceService _invoiceService;
    private readonly IConfiguration _configuration;
    private readonly ILogger<VnPayService> _logger;

    public VnPayService(
        MyDbContext db,
        IInvoiceService invoiceService,
        IConfiguration configuration,
        ILogger<VnPayService> logger)
    {
        _db = db;
        _invoiceService = invoiceService;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<ApiResponse<VnPayCreatePaymentResponseDto>> CreatePaymentUrlAsync(
        VnPayCreatePaymentRequestDto dto,
        UserScopeContext scope,
        string clientIp,
        string fallbackReturnUrl,
        CancellationToken ct = default)
    {
        var tmnCode = _configuration["VnPay:TmnCode"];
        var hashSecret = _configuration["VnPay:HashSecret"];
        var baseUrl = _configuration["VnPay:BaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = DefaultSandboxUrl;

        if (string.IsNullOrWhiteSpace(tmnCode) || string.IsNullOrWhiteSpace(hashSecret))
            return ApiResponse<VnPayCreatePaymentResponseDto>.Fail("Cổng thanh toán VNPay chưa được cấu hình (thiếu VnPay:TmnCode hoặc VnPay:HashSecret).");

        var invoice = await _db.Invoices.AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == dto.InvoiceId && !i.IsDeleted, ct);

        if (invoice == null)
            return ApiResponse<VnPayCreatePaymentResponseDto>.Fail("Không tìm thấy hóa đơn.");

        if (scope.OrganizationId.HasValue && scope.OrganizationId.Value != invoice.OrganizationId)
            return ApiResponse<VnPayCreatePaymentResponseDto>.Fail("Bạn không có quyền thanh toán hóa đơn của tổ chức khác.");

        if (invoice.Status == InvoiceService.StatusPaid)
            return ApiResponse<VnPayCreatePaymentResponseDto>.Fail("Hóa đơn này đã được thanh toán trước đó.");

        if (invoice.Status == InvoiceService.StatusCanceled)
            return ApiResponse<VnPayCreatePaymentResponseDto>.Fail("Hóa đơn đã bị hủy, không thể tạo link thanh toán.");

        if (invoice.AmountDue < 5000m)
            return ApiResponse<VnPayCreatePaymentResponseDto>.Fail("VNPay yêu cầu số tiền thanh toán tối thiểu là 5.000 VNĐ.");

        var returnUrl = !string.IsNullOrWhiteSpace(dto.ReturnUrl)
            ? dto.ReturnUrl.Trim()
            : (!string.IsNullOrWhiteSpace(_configuration["VnPay:ReturnUrl"])
                ? _configuration["VnPay:ReturnUrl"]!.Trim()
                : fallbackReturnUrl);

        var nowUtc = DateTimeOffset.UtcNow;
        var nowVn = nowUtc.ToOffset(VietnamOffset);
        var expireVn = nowVn.AddMinutes(15);

        // Dùng hậu tố giờ-phút-giây để khách thanh toán lại trên cùng 1 hóa đơn không bị VNPay báo trùng TxnRef
        var txnRef = $"{invoice.InvoiceCode}_{nowVn:HHmmss}";
        var amountX100 = ((long)Math.Round(invoice.AmountDue * 100m, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture);

        var vnpParams = new SortedList<string, string>(StringComparer.Ordinal)
        {
            ["vnp_Version"] = "2.1.0",
            ["vnp_Command"] = "pay",
            ["vnp_TmnCode"] = tmnCode.Trim(),
            ["vnp_Amount"] = amountX100,
            ["vnp_CreateDate"] = nowVn.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture),
            ["vnp_CurrCode"] = "VND",
            ["vnp_IpAddr"] = NormalizeIpAddress(clientIp),
            ["vnp_Locale"] = string.Equals(dto.Locale, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "vn",
            ["vnp_OrderInfo"] = $"Thanh toan hoa don {invoice.InvoiceCode}",
            ["vnp_OrderType"] = "other",
            ["vnp_ReturnUrl"] = returnUrl,
            ["vnp_TxnRef"] = txnRef,
            ["vnp_ExpireDate"] = expireVn.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
        };

        if (!string.IsNullOrWhiteSpace(dto.BankCode))
        {
            vnpParams["vnp_BankCode"] = dto.BankCode.Trim();
        }

        var queryString = BuildEncodedQuery(vnpParams);
        var secureHash = ComputeHmacSha512(hashSecret.Trim(), queryString);
        var paymentUrl = $"{baseUrl.TrimEnd('?')}?{queryString}&vnp_SecureHash={secureHash}";

        return ApiResponse<VnPayCreatePaymentResponseDto>.Ok(
            new VnPayCreatePaymentResponseDto
            {
                InvoiceId = invoice.Id,
                InvoiceCode = invoice.InvoiceCode,
                TxnRef = txnRef,
                AmountDue = invoice.AmountDue,
                PaymentUrl = paymentUrl,
                ExpiresAt = expireVn
            },
            "Tạo liên kết thanh toán VNPay thành công.");
    }

    public async Task<VnPayCallbackResultDto> ProcessReturnAsync(
        IQueryCollection query,
        CancellationToken ct = default)
    {
        var parsed = ParseAndVerifyQuery(query);
        if (!parsed.IsValidSignature)
        {
            return new VnPayCallbackResultDto
            {
                IsValidSignature = false,
                IsSuccess = false,
                ResponseCode = parsed.ResponseCode,
                TransactionStatus = parsed.TransactionStatus,
                TxnRef = parsed.TxnRef,
                InvoiceCode = parsed.InvoiceCode,
                TransactionNo = parsed.TransactionNo,
                BankCode = parsed.BankCode,
                AmountVnd = parsed.AmountVnd,
                Message = "Chữ ký bảo mật VNPay không hợp lệ (Invalid Checksum)."
            };
        }

        if (parsed.ResponseCode != "00" || (!string.IsNullOrEmpty(parsed.TransactionStatus) && parsed.TransactionStatus != "00"))
        {
            return new VnPayCallbackResultDto
            {
                IsValidSignature = true,
                IsSuccess = false,
                ResponseCode = parsed.ResponseCode,
                TransactionStatus = parsed.TransactionStatus,
                TxnRef = parsed.TxnRef,
                InvoiceCode = parsed.InvoiceCode,
                TransactionNo = parsed.TransactionNo,
                BankCode = parsed.BankCode,
                AmountVnd = parsed.AmountVnd,
                Message = DescribeVnPayResponseCode(parsed.ResponseCode)
            };
        }

        // Xác nhận idempotent: nếu IPN chưa chạy kịp (hoặc đang test local không qua public IPN), Return URL sẽ kích hoạt luôn
        var (rspCode, message, invoice) = await _invoiceService.ConfirmPaymentByGatewayAsync(
            parsed.InvoiceCode,
            parsed.AmountVnd,
            "VNPAY",
            parsed.TransactionNo,
            parsed.BankCode,
            ct);

        var isConfirmed = rspCode is "00" or "02";
        return new VnPayCallbackResultDto
        {
            IsValidSignature = true,
            IsSuccess = isConfirmed,
            ResponseCode = parsed.ResponseCode,
            TransactionStatus = parsed.TransactionStatus,
            TxnRef = parsed.TxnRef,
            InvoiceCode = parsed.InvoiceCode,
            TransactionNo = parsed.TransactionNo,
            BankCode = parsed.BankCode,
            AmountVnd = parsed.AmountVnd,
            Invoice = invoice,
            Message = isConfirmed
                ? "Thanh toán VNPay thành công và đã kích hoạt gói cước."
                : $"Thanh toán VNPay thành công nhưng cập nhật đơn gặp lỗi: {message}"
        };
    }

    public async Task<VnPayIpnResponseDto> ProcessIpnAsync(
        IQueryCollection query,
        CancellationToken ct = default)
    {
        try
        {
            var parsed = ParseAndVerifyQuery(query);
            if (!parsed.IsValidSignature)
            {
                _logger.LogWarning("VNPay IPN invalid signature for TxnRef={TxnRef}", parsed.TxnRef);
                return new VnPayIpnResponseDto { RspCode = "97", Message = "Invalid signature" };
            }

            if (string.IsNullOrWhiteSpace(parsed.InvoiceCode))
                return new VnPayIpnResponseDto { RspCode = "01", Message = "Order not found" };

            if (parsed.ResponseCode != "00" || (!string.IsNullOrEmpty(parsed.TransactionStatus) && parsed.TransactionStatus != "00"))
            {
                // VNPay báo giao dịch thất bại/khách hủy -> vẫn kiểm tra tồn tại đơn & số tiền theo đặc tả IPN
                var existing = await _db.Invoices.AsNoTracking()
                    .FirstOrDefaultAsync(i => i.InvoiceCode == parsed.InvoiceCode && !i.IsDeleted, ct);
                if (existing == null)
                    return new VnPayIpnResponseDto { RspCode = "01", Message = "Order not found" };
                if (Math.Abs(existing.AmountDue - parsed.AmountVnd) >= 1m)
                    return new VnPayIpnResponseDto { RspCode = "04", Message = "Invalid amount" };
                if (existing.Status == InvoiceService.StatusPaid)
                    return new VnPayIpnResponseDto { RspCode = "02", Message = "Order already confirmed" };

                _logger.LogInformation("VNPay IPN received non-success code {Code} for Invoice {InvoiceCode}", parsed.ResponseCode, parsed.InvoiceCode);
                return new VnPayIpnResponseDto { RspCode = "00", Message = "Confirm Success" };
            }

            var (rspCode, message, _) = await _invoiceService.ConfirmPaymentByGatewayAsync(
                parsed.InvoiceCode,
                parsed.AmountVnd,
                "VNPAY",
                parsed.TransactionNo,
                parsed.BankCode,
                ct);

            return new VnPayIpnResponseDto { RspCode = rspCode, Message = message };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error while processing VNPay IPN");
            return new VnPayIpnResponseDto { RspCode = "99", Message = "Unknown error" };
        }
    }

    private (bool IsValidSignature, string TxnRef, string InvoiceCode, string ResponseCode, string TransactionStatus, string? TransactionNo, string? BankCode, decimal AmountVnd)
        ParseAndVerifyQuery(IQueryCollection query)
    {
        var hashSecret = _configuration["VnPay:HashSecret"]?.Trim() ?? string.Empty;
        var vnpData = new SortedList<string, string>(StringComparer.Ordinal);
        string receivedHash = string.Empty;

        foreach (var pair in query)
        {
            var key = pair.Key;
            var val = pair.Value.ToString();
            if (string.IsNullOrEmpty(key) || !key.StartsWith("vnp_", StringComparison.Ordinal))
                continue;

            if (key.Equals("vnp_SecureHash", StringComparison.OrdinalIgnoreCase))
            {
                receivedHash = val;
                continue;
            }
            if (key.Equals("vnp_SecureHashType", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!string.IsNullOrEmpty(val))
                vnpData[key] = val;
        }

        var signData = BuildEncodedQuery(vnpData);
        var expectedHash = ComputeHmacSha512(hashSecret, signData);
        var isValid = !string.IsNullOrEmpty(hashSecret)
            && !string.IsNullOrEmpty(receivedHash)
            && CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expectedHash.ToLowerInvariant()),
                Encoding.UTF8.GetBytes(receivedHash.ToLowerInvariant()));

        vnpData.TryGetValue("vnp_TxnRef", out var txnRef);
        vnpData.TryGetValue("vnp_ResponseCode", out var responseCode);
        vnpData.TryGetValue("vnp_TransactionStatus", out var transactionStatus);
        vnpData.TryGetValue("vnp_TransactionNo", out var transactionNo);
        vnpData.TryGetValue("vnp_BankCode", out var bankCode);
        vnpData.TryGetValue("vnp_Amount", out var amountRaw);

        txnRef ??= string.Empty;
        var invoiceCode = txnRef.Contains('_') ? txnRef.Split('_')[0] : txnRef;
        decimal amountVnd = long.TryParse(amountRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rawLong)
            ? rawLong / 100m
            : 0m;

        return (isValid, txnRef, invoiceCode, responseCode ?? string.Empty, transactionStatus ?? string.Empty, transactionNo, bankCode, amountVnd);
    }

    private static string BuildEncodedQuery(SortedList<string, string> parameters)
    {
        var sb = new StringBuilder();
        foreach (var kv in parameters)
        {
            if (string.IsNullOrEmpty(kv.Value)) continue;
            if (sb.Length > 0) sb.Append('&');
            sb.Append(WebUtility.UrlEncode(kv.Key));
            sb.Append('=');
            sb.Append(WebUtility.UrlEncode(kv.Value));
        }
        return sb.ToString();
    }

    private static string ComputeHmacSha512(string key, string inputData)
    {
        var keyBytes = Encoding.UTF8.GetBytes(key);
        var inputBytes = Encoding.UTF8.GetBytes(inputData);
        using var hmac = new HMACSHA512(keyBytes);
        var hashValue = hmac.ComputeHash(inputBytes);
        return Convert.ToHexString(hashValue).ToLowerInvariant();
    }

    private static string NormalizeIpAddress(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip) || ip == "::1" || ip.Contains(':'))
            return "127.0.0.1";
        return ip.Trim();
    }

    private static string DescribeVnPayResponseCode(string code) => code switch
    {
        "00" => "Giao dịch thành công.",
        "07" => "Trừ tiền thành công nhưng giao dịch bị nghi ngờ.",
        "09" => "Thẻ/Tài khoản chưa đăng ký dịch vụ InternetBanking.",
        "10" => "Xác thực thông tin thẻ/tài khoản sai quá 3 lần.",
        "11" => "Đã hết hạn chờ thanh toán.",
        "12" => "Thẻ/Tài khoản bị khóa.",
        "13" => "Nhập sai mật khẩu xác thực giao dịch (OTP).",
        "24" => "Khách hàng đã hủy giao dịch.",
        "51" => "Tài khoản không đủ số dư để thực hiện giao dịch.",
        "65" => "Tài khoản đã vượt quá hạn mức giao dịch trong ngày.",
        "75" => "Ngân hàng thanh toán đang bảo trì.",
        "79" => "Nhập sai mật khẩu thanh toán quá số lần quy định.",
        _ => $"Thanh toán VNPay thất bại (Mã lỗi: {code})."
    };
}
