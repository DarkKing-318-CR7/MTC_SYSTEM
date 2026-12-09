using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MTC_System.Data;

namespace MTC_System.Migrations;

[DbContext(typeof(MyDbContext))]
[Migration("20261209090000_AddBroadcastScheduleTimeZone")]
public sealed class AddBroadcastScheduleTimeZone : Migration
{
    protected override void Up(MigrationBuilder migration)
    {
        migration.AddColumn<string>("TimeZoneId", "BroadcastSchedules", "text", nullable: true);
    }

    protected override void Down(MigrationBuilder migration)
    {
        migration.DropColumn("TimeZoneId", "BroadcastSchedules");
    }
}
