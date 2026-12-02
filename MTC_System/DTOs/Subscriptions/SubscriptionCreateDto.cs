using System;
using System.ComponentModel.DataAnnotations;

namespace MTC_System.DTOs.Subscriptions
{
    public class SubscriptionCreateDto
    {
        [Required]
        public Guid OrganizationId { get; set; }

        [Required]
        public Guid? PackageId { get; set; }

        [Required]
        public DateTimeOffset StartDate { get; set; }

        [Required]
        public DateTimeOffset EndDate { get; set; }

        [Required]
        [StringLength(50)]
        public string Status { get; set; } = "Đang hoạt động";

        public bool AutoRenew { get; set; } = true;







        [Range(0, double.MaxValue)]
        public decimal ActualPrice { get; set; }

        [StringLength(1000)]
        public string? Notes { get; set; }
    }
}
