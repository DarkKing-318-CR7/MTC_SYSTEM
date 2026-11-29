using System.Net;
using System.Net.Mail;

namespace MTC_System.Services.Notifications;

public sealed class EmailService : IEmailService
{
    private static readonly IReadOnlyDictionary<string, (string Subject, string Body)> Templates = new Dictionary<string, (string, string)>
    {
        ["EML-01"] = ("Registration Confirmation - Explore MTC with Your Package", "Your MTC package {PackageName} is ready. Organization: {OrganizationName}."),
        ["EML-02"] = ("Successful Package Renewal Confirmation", "Your package {PackageName} was renewed successfully until {EndDate}."),
        ["EML-03"] = ("Successful Package Upgrade Confirmation", "Your package was changed to {PackageName}."),
        ["EML-04"] = ("Reminder: Your Subscription is About to Expire", "Your package {PackageName} expires in 3 days, on {EndDate}."),
        ["EML-05"] = ("Warning: Your Subscription Has Expired", "Your package {PackageName} expired on {EndDate}."),
        ["EML-06"] = ("Warning: Subscription Renewal Failed", "Automatic renewal failed for {PackageName}. Please review your subscription."),
        ["EML-07"] = ("Auto-Renewal Successfully Canceled", "Automatic renewal for {PackageName} has been canceled."),
        ["EML-08"] = ("Auto-Renewal Successfully Activated", "Automatic renewal for {PackageName} has been activated.")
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
        var host = _configuration["Email:SmtpHost"];
        var sender = _configuration["Email:Sender"];
        var username = _configuration["Email:Username"];
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(sender))
            throw new InvalidOperationException("SMTP is not configured (Email:SmtpHost and Email:Sender are required).");

        using var message = new MailMessage(sender, recipient, subject, content) { IsBodyHtml = false };
        using var client = new SmtpClient(host, int.TryParse(_configuration["Email:Port"], out var port) ? port : 587)
        {
            EnableSsl = !bool.TryParse(_configuration["Email:EnableSsl"], out var ssl) || ssl
        };
        var password = _configuration["Email:Password"];
        if (!string.IsNullOrWhiteSpace(password)) client.Credentials = new NetworkCredential(username ?? sender, password);
        cancellationToken.ThrowIfCancellationRequested();
        await client.SendMailAsync(message, cancellationToken);
    }

    private static string Apply(string template, IReadOnlyDictionary<string, string> values)
    {
        foreach (var pair in values) template = template.Replace("{" + pair.Key + "}", (pair.Value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' '), StringComparison.OrdinalIgnoreCase);
        return template;
    }
}
