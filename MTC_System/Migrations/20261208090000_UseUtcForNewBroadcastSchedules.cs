using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MTC_System.Data;

namespace MTC_System.Migrations;

[DbContext(typeof(MyDbContext))]
[Migration("20261208090000_UseUtcForNewBroadcastSchedules")]
public sealed class UseUtcForNewBroadcastSchedules : Migration
{
    protected override void Up(MigrationBuilder migration)
    {
        migration.AddColumn<string>("LegacyTimeZoneId", "BroadcastSchedules", "text", nullable: true);

        // Giữ nguyên thời điểm phát theo giờ địa phương của các lịch đã tồn tại.
        migration.Sql("""
            UPDATE "BroadcastSchedules" AS schedule
            SET "LegacyTimeZoneId" = COALESCE(settings."SettingValue", 'SE Asia Standard Time')
            FROM "Broadcasts" AS broadcast
            LEFT JOIN "SystemSettings" AS settings
                ON settings."OrganizationId" = broadcast."OrganizationId"
                AND settings."SettingKey" = 'TIMEZONE'
                AND NOT settings."IsDeleted"
            WHERE broadcast."Id" = schedule."BroadcastId";
            """);
    }

    protected override void Down(MigrationBuilder migration)
    {
        migration.DropColumn("LegacyTimeZoneId", "BroadcastSchedules");
    }
}
