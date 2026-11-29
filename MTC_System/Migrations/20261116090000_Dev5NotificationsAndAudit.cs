using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MTC_System.Data;

#nullable disable

namespace MTC_System.Migrations
{
    [DbContext(typeof(MyDbContext))]
    [Migration("20261116090000_Dev5NotificationsAndAudit")]
    public partial class Dev5NotificationsAndAudit : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(name: "DeliveryChannel", table: "SystemNotifications", type: "character varying(20)", maxLength: 20, nullable: false, defaultValue: "InApp");
            migrationBuilder.AddColumn<string>(name: "DeliveryError", table: "SystemNotifications", type: "character varying(1000)", maxLength: 1000, nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "DeliveryChannel", table: "SystemNotifications");
            migrationBuilder.DropColumn(name: "DeliveryError", table: "SystemNotifications");
        }
    }
}
