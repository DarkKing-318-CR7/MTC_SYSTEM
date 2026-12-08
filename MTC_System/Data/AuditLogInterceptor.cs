using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MTC_System.Common;
using MTC_System.Models;

namespace MTC_System.Data;

/// <summary>Append-only audit trail for the ten SRS-defined CRUD entity groups.</summary>
public sealed class AuditLogInterceptor : SaveChangesInterceptor
{
    private static readonly HashSet<Type> AuditedTypes = new()
    {
        typeof(Facility), typeof(Device), typeof(Media), typeof(Template), typeof(Playlist),
        typeof(Broadcast), typeof(User), typeof(UserRole), typeof(Role), typeof(MediaCategory), typeof(DeviceVendor), typeof(SharedMedia)
    };
    private static readonly Dictionary<Type, string[]> IdentityFields = new()
    {
        [typeof(Facility)] = new[] { "FacilityCode", "FacilityName", "ParentId" },
        [typeof(Device)] = new[] { "DeviceCode", "DeviceName", "InstallationAddress" },
        [typeof(Media)] = new[] { "MediaName", "FileType" },
        [typeof(Template)] = new[] { "TemplateName", "Width", "Height" },
        [typeof(Playlist)] = new[] { "PlaylistName", "TotalDurationSeconds" },
        [typeof(Broadcast)] = new[] { "BroadcastName", "BroadcastType", "ContentType", "MediaId", "PlaylistId" },
        [typeof(User)] = new[] { "Username", "FullName" },
        [typeof(UserRole)] = new[] { "UserId", "RoleId" },
        [typeof(Role)] = new[] { "RoleCode", "RoleName" },
        [typeof(MediaCategory)] = new[] { "CategoryName" },
        [typeof(DeviceVendor)] = new[] { "VendorCode", "VendorName" },
        [typeof(SharedMedia)] = new[] { "MediaId", "FromFacilityId", "ToFacilityId" }
    };

    private readonly IHttpContextAccessor _http;
    public AuditLogInterceptor(IHttpContextAccessor http) => _http = http;

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    { Prepare(eventData.Context); return result; }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    { Prepare(eventData.Context); return ValueTask.FromResult(result); }

    private void Prepare(DbContext? context)
    {
        if (context == null) return;
        var entries = context.ChangeTracker.Entries<AuditLog>().ToList();
        if (entries.Any(e => e.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Audit logs are append-only and cannot be modified or deleted.");

        var scope = _http.HttpContext;
        // Device JWTs use the device ID as NameIdentifier, not a Users row ID.
        // Keep the audit event and device ID while leaving the nullable UserId FK unset.
        var isDeviceToken = string.Equals(
            scope?.User.FindFirstValue("token_type"),
            "device",
            StringComparison.OrdinalIgnoreCase);
        Guid? userId = !isDeviceToken &&
                       Guid.TryParse(scope?.User.FindFirstValue(ClaimTypes.NameIdentifier), out var uid)
            ? uid
            : null;
        Guid? orgId = Guid.TryParse(scope?.User.FindFirstValue("organizationId"), out var oid) ? oid : null;
        Guid? facilityId = Guid.TryParse(scope?.User.FindFirstValue("facilityId"), out var fid) ? fid : null;
        foreach (var entry in context.ChangeTracker.Entries().Where(e => AuditedTypes.Contains(e.Metadata.ClrType) && e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList())
        {
            var type = entry.Metadata.ClrType;
            var state = entry.State;
            var deletedFlag = entry.Properties.FirstOrDefault(p => p.Metadata.Name == "IsDeleted");
            var isSoftDelete = state == EntityState.Modified &&
                               deletedFlag?.IsModified == true &&
                               deletedFlag.OriginalValue is false &&
                               deletedFlag.CurrentValue is true;
            var actionState = isSoftDelete ? EntityState.Deleted : state;
            var idValues = entry.Properties.Where(p => p.Metadata.IsPrimaryKey() || IdentityFields[type].Contains(p.Metadata.Name))
                .ToDictionary(p => p.Metadata.Name, p => actionState == EntityState.Deleted ? p.OriginalValue : p.CurrentValue);
            string? oldJson = null, newJson = null;
            if (actionState == EntityState.Added)
                newJson = JsonSerializer.Serialize(entry.Properties.Where(p => !p.Metadata.IsShadowProperty() && !IsSecret(p.Metadata.Name)).ToDictionary(p => p.Metadata.Name, p => p.CurrentValue));
            else if (actionState == EntityState.Modified)
            {
                var changed = entry.Properties.Where(p => p.IsModified && !p.Metadata.IsPrimaryKey() && !IsSecret(p.Metadata.Name)).ToList();
                var oldValues = new Dictionary<string, object?>(idValues);
                var newValues = new Dictionary<string, object?>(idValues);
                foreach (var property in changed)
                {
                    oldValues[property.Metadata.Name] = property.OriginalValue;
                    newValues[property.Metadata.Name] = property.CurrentValue;
                }
                oldJson = JsonSerializer.Serialize(oldValues);
                newJson = JsonSerializer.Serialize(newValues);
            }
            else oldJson = JsonSerializer.Serialize(idValues);

            var entityOrg = ReadGuid(entry, "OrganizationId") ?? orgId;
            var entityFacility = ReadGuid(entry, "FacilityId") ?? ResolveAffectedFacility(entry) ?? facilityId;
            var log = new AuditLog
            {
                Action = actionState switch { EntityState.Added => "CREATE", EntityState.Modified => "UPDATE", _ => "DELETE" },
                EntityName = type.Name, EntityId = entry.Properties.FirstOrDefault(p => p.Metadata.IsPrimaryKey())?.CurrentValue?.ToString(),
                OldValueJson = oldJson, NewValueJson = newJson, UserId = userId, OrganizationId = entityOrg,
                FacilityId = entityFacility, IpAddress = scope?.Connection.RemoteIpAddress?.ToString(),
                UserAgent = Limit(scope?.Request.Headers.UserAgent.ToString(), 500)
            };
            log.SizeInBytes = System.Text.Encoding.UTF8.GetByteCount(log.OldValueJson ?? string.Empty) + System.Text.Encoding.UTF8.GetByteCount(log.NewValueJson ?? string.Empty);
            context.Set<AuditLog>().Add(log);
        }
    }

    private static bool IsSecret(string propertyName) => propertyName.Contains("Password", StringComparison.OrdinalIgnoreCase) ||
        propertyName.Contains("Secret", StringComparison.OrdinalIgnoreCase) || propertyName.Contains("BackupCodes", StringComparison.OrdinalIgnoreCase) ||
        propertyName.Contains("TokenHash", StringComparison.OrdinalIgnoreCase) || propertyName.Contains("OtpHash", StringComparison.OrdinalIgnoreCase);

    private static string? Limit(string? value, int max) => value is { Length: > 0 } ? value[..Math.Min(value.Length, max)] : null;

    private static Guid? ReadGuid(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry, string name)
    {
        var property = entry.Properties.FirstOrDefault(p => p.Metadata.Name == name);
        var value = entry.State == EntityState.Deleted ? property?.OriginalValue : property?.CurrentValue;
        return value is Guid id ? id : value as Guid?;
    }

    private static Guid? ResolveAffectedFacility(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry)
    {
        // A Facility row is itself the affected facility; SharedMedia affects the receiving
        // facility first, while both source and destination IDs are retained in the JSON values.
        if (entry.Metadata.ClrType == typeof(Facility))
            return ReadGuid(entry, "Id");
        if (entry.Metadata.ClrType == typeof(SharedMedia))
            return ReadGuid(entry, "ToFacilityId") ?? ReadGuid(entry, "FromFacilityId");
        return null;
    }
}
