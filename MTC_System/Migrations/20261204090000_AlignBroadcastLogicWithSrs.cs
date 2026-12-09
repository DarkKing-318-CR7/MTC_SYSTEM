using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MTC_System.Data;

namespace MTC_System.Migrations;

[DbContext(typeof(MyDbContext))]
[Migration("20261204090000_AlignBroadcastLogicWithSrs")]
public sealed class AlignBroadcastLogicWithSrs : Migration
{
    protected override void Up(MigrationBuilder migration)
    {
        migration.AddColumn<bool>("AllowScheduleOverwrite", "Broadcasts", "boolean", nullable: false, defaultValue: false);
        migration.AddColumn<Guid>("TemplateId", "Broadcasts", "uuid", nullable: true);
        migration.AddColumn<Guid>("MediaId", "TemplateZones", "uuid", nullable: true);
        migration.AddColumn<Guid>("BroadcastId", "SystemNotifications", "uuid", nullable: true);

        migration.CreateIndex("IX_Broadcasts_TemplateId", "Broadcasts", "TemplateId");
        migration.CreateIndex("IX_TemplateZones_MediaId", "TemplateZones", "MediaId");
        migration.CreateIndex("IX_SystemNotifications_BroadcastId", "SystemNotifications", "BroadcastId");

        migration.AddForeignKey("FK_Broadcasts_Templates_TemplateId", "Broadcasts", "TemplateId",
            "Templates", principalColumn: "Id", onDelete: ReferentialAction.Restrict);
        migration.AddForeignKey("FK_TemplateZones_Media_MediaId", "TemplateZones", "MediaId",
            "Media", principalColumn: "Id", onDelete: ReferentialAction.Restrict);
        migration.AddForeignKey("FK_SystemNotifications_Broadcasts_BroadcastId", "SystemNotifications", "BroadcastId",
            "Broadcasts", principalColumn: "Id", onDelete: ReferentialAction.Restrict);

        migration.Sql("""
            WITH RECURSIVE descendants AS (
                SELECT "ParentId" AS ancestor_id, "Id" AS descendant_id, "OrganizationId" AS organization_id
                FROM "Facilities" WHERE "ParentId" IS NOT NULL AND NOT "IsDeleted"
                UNION
                SELECT d.ancestor_id, f."Id", d.organization_id
                FROM descendants d JOIN "Facilities" f
                    ON f."ParentId" = d.descendant_id AND f."OrganizationId" = d.organization_id
                WHERE NOT f."IsDeleted"
            )
            UPDATE "Broadcasts" parent
            SET "AllowScheduleOverwrite" = TRUE
            WHERE EXISTS (
                SELECT 1
                FROM "BroadcastDevices" device
                JOIN "BroadcastSchedules" schedule ON schedule."Id" = device."BroadcastScheduleId"
                JOIN "Broadcasts" child ON child."Id" = schedule."BroadcastId"
                JOIN descendants d ON d.ancestor_id = parent."FacilityId" AND d.descendant_id = child."FacilityId"
                    AND d.organization_id = parent."OrganizationId" AND d.organization_id = child."OrganizationId"
                WHERE device."PreemptedByBroadcastId" = parent."Id" AND device."IsPreempted"
                    AND NOT device."IsDeleted" AND NOT schedule."IsDeleted" AND NOT child."IsDeleted"
            );
            """);
    }

    protected override void Down(MigrationBuilder migration)
    {
        migration.DropForeignKey("FK_Broadcasts_Templates_TemplateId", "Broadcasts");
        migration.DropForeignKey("FK_TemplateZones_Media_MediaId", "TemplateZones");
        migration.DropForeignKey("FK_SystemNotifications_Broadcasts_BroadcastId", "SystemNotifications");
        migration.DropIndex("IX_Broadcasts_TemplateId", "Broadcasts");
        migration.DropIndex("IX_TemplateZones_MediaId", "TemplateZones");
        migration.DropIndex("IX_SystemNotifications_BroadcastId", "SystemNotifications");

        migration.DropColumn("AllowScheduleOverwrite", "Broadcasts");
        migration.DropColumn("TemplateId", "Broadcasts");
        migration.DropColumn("MediaId", "TemplateZones");
        migration.DropColumn("BroadcastId", "SystemNotifications");
    }
}
