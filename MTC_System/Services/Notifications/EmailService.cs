using System.Net;
using System.Net.Mail;
using System.Text;

namespace MTC_System.Services.Notifications;

public sealed class EmailService : IEmailService
{
    private static readonly IReadOnlyDictionary<string, (string Subject, string Body)> Templates = new Dictionary<string, (string, string)>
    {
        ["EML-01"] = ("Registration Confirmation - Explore MTC with Your Package", "Xin chào {OrganizationName},\n\nGói cước {PackageName} của tổ chức bạn đã được đăng ký và kích hoạt thành công trên hệ thống MTC.\nChúc bạn có trải nghiệm tuyệt vời!"),
        ["EML-02"] = ("Successful Package Renewal Confirmation", "Xin chào,\n\nGói cước {PackageName} của bạn đã được gia hạn thành công.\nThời hạn sử dụng mới đến hết ngày: {EndDate}."),
        ["EML-03"] = ("Successful Package Upgrade Confirmation", "Xin chào {OrganizationName},\n\nGói cước của tổ chức bạn đã được thay đổi / nâng cấp thành công sang gói: {PackageName}.\nThời hạn hiệu lực mới: {EndDate}."),
        ["EML-04"] = ("Reminder: Your Subscription is About to Expire", "Xin chào {OrganizationName},\n\nGói cước {PackageName} của bạn sẽ hết hạn trong 3 ngày tới (ngày {EndDate}).\nVui lòng gia hạn để không gián đoạn lịch phát sóng."),
        ["EML-05"] = ("Warning: Your Subscription Has Expired", "Xin chào {OrganizationName},\n\nGói cước {PackageName} của bạn đã hết hạn vào ngày {EndDate}.\nVui lòng thanh toán gia hạn để tiếp tục sử dụng đầy đủ dịch vụ."),
        ["EML-06"] = ("Warning: Subscription Renewal Failed", "Xin chào {OrganizationName},\n\nHệ thống không thể tự động gia hạn cho gói cước {PackageName}.\nVui lòng kiểm tra lại hợp đồng thuê bao trên trang quản trị MTC."),
        ["EML-07"] = ("Auto-Renewal Successfully Canceled", "Xin chào,\n\nTính năng tự động gia hạn cho gói cước {PackageName} đã được tắt thành công."),
        ["EML-08"] = ("Auto-Renewal Successfully Activated", "Xin chào,\n\nTính năng tự động gia hạn cho gói cước {PackageName} đã được bật thành công.")
    };

    private readonly IConfiguration _configuration;
    public EmailService(IConfiguration configuration) => _configuration = configuration;

    public async Task SendTemplateAsync(string templateCode, string recipient, IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken = default)
    {
        if (!Templates.TryGetValue(templateCode, out var template)) throw new ArgumentOutOfRangeException(nameof(templateCode), templateCode, "Unknown email template.");
        await SendAsync(recipient, Apply(template.Subject, values), Apply(template.Body, values), cancellationToken);
    }

    public async Task SendAsync(string recipient, string subject, string content, CancellationToken cancellationToken = default)
    {
        var host = _configuration["Email:SmtpHost"]?.Trim();
        var sender = _configuration["Email:Sender"]?.Trim();
        var senderName = _configuration["Email:SenderName"]?.Trim();
        if (string.IsNullOrWhiteSpace(senderName)) senderName = "MTC System";
        var username = _configuration["Email:Username"]?.Trim();
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(sender))
            throw new InvalidOperationException("SMTP is not configured (Email:SmtpHost and Email:Sender are required).");

        using var message = new MailMessage
        {
            From = new MailAddress(sender, senderName, Encoding.UTF8),
            Subject = subject,
            SubjectEncoding = Encoding.UTF8,
            Body = BuildHtmlBody(subject, content),
            BodyEncoding = Encoding.UTF8,
            IsBodyHtml = true
        };
        message.To.Add(recipient.Trim());

        var port = int.TryParse(_configuration["Email:Port"], out var parsedPort) ? parsedPort : 587;
        var enableSsl = !bool.TryParse(_configuration["Email:EnableSsl"], out var ssl) || ssl;
        var password = _configuration["Email:Password"];

        using var client = new SmtpClient(host, port)
        {
            DeliveryMethod = SmtpDeliveryMethod.Network,
            UseDefaultCredentials = false,
            EnableSsl = enableSsl,
            Timeout = 15000
        };
        if (!string.IsNullOrWhiteSpace(password))
            client.Credentials = new NetworkCredential(string.IsNullOrWhiteSpace(username) ? sender : username, password);

        cancellationToken.ThrowIfCancellationRequested();
        await client.SendMailAsync(message, cancellationToken);
    }

    private static string Apply(string template, IReadOnlyDictionary<string, string> values)
    {
        foreach (var pair in values) template = template.Replace("{" + pair.Key + "}", (pair.Value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' '), StringComparison.OrdinalIgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(template, "\\{[A-Za-z]+\\}", string.Empty);
    }

    private static string BuildHtmlBody(string subject, string plainContent)
    {
        var encodedSubject = WebUtility.HtmlEncode(subject);
        var encodedBody = WebUtility.HtmlEncode(plainContent).Replace("\r\n", "\n").Replace("\n", "<br/>");
        return $"""
            <!DOCTYPE html>
            <html lang="vi">
            <head><meta charset="utf-8" /></head>
            <body style="margin:0;padding:24px;background-color:#f4f6f9;font-family:Arial,Helvetica,sans-serif;color:#1f2937;">
              <div style="max-width:600px;margin:0 auto;background:#ffffff;border-radius:10px;overflow:hidden;border:1px solid #e5e7eb;">
                <div style="background:#1d4ed8;padding:18px 24px;color:#ffffff;">
                  <div style="font-size:18px;font-weight:700;letter-spacing:0.3px;">MTC System</div>
                  <div style="font-size:12px;opacity:0.9;margin-top:4px;">Hệ thống Quản trị &amp; Điều hành Nội dung Phát sóng Tập trung</div>
                </div>
                <div style="padding:24px;">
                  <h2 style="margin:0 0 14px 0;font-size:17px;color:#111827;">{encodedSubject}</h2>
                  <p style="margin:0;font-size:14px;line-height:1.65;color:#374151;">{encodedBody}</p>
                </div>
                <div style="padding:14px 24px;background:#f9fafb;border-top:1px solid #e5e7eb;font-size:12px;color:#6b7280;">
                  Email này được gửi tự động từ hệ thống MTC (Alta Media). Vui lòng không trả lời trực tiếp email này.
                </div>
              </div>
            </body>
            </html>
            """;
    }
}
