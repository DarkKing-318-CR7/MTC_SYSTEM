namespace MTC_System.Services.Notifications;

public interface IEmailService
{
    Task SendTemplateAsync(string templateCode, string recipient, IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken = default);
    Task SendAsync(string recipient, string subject, string content, CancellationToken cancellationToken = default);
}
