using System.ComponentModel.DataAnnotations;

namespace MTC_System.DTOs.Notifications;

public class SystemNotificationCreateDto
{
    [Required, StringLength(255)] public string Title { get; set; } = string.Empty;
    [Required, StringLength(510)] public string Content { get; set; } = string.Empty;
    [Required] public List<Guid> OrganizationIds { get; set; } = new();
    [Required, RegularExpression("^(InApp|Email)$")] public string DeliveryChannel { get; set; } = "InApp";
    public DateTimeOffset? ScheduledAt { get; set; }
}

public sealed class SystemNotificationUpdateDto : SystemNotificationCreateDto { }
