using Microsoft.EntityFrameworkCore;
using MTC_System.Data;
using MTC_System.Services;

namespace MTC_System.Common;

internal sealed class BroadcastAccess
{
    private readonly UserScopeContext _user;
    private readonly Dictionary<Guid, Guid?> _activeFacilities;

    private BroadcastAccess(UserScopeContext user, Dictionary<Guid, Guid?> activeFacilities)
    {
        _user = user;
        _activeFacilities = activeFacilities;
    }

    public static async Task<BroadcastAccess> LoadAsync(
        MyDbContext db, UserScopeContext user, CancellationToken cancellationToken)
    {
        if (!user.UserId.HasValue || (!user.OrganizationId.HasValue && !user.IsSystemAdministrator))
            throw DeviceModuleException.Forbidden("Không xác định được phạm vi bản tin của người dùng.");

        var facilities = await db.Facilities.AsNoTracking()
            .Where(f => !f.IsDeleted && f.IsActive &&
                (!user.OrganizationId.HasValue || f.OrganizationId == user.OrganizationId.Value))
            .ToDictionaryAsync(f => f.Id, f => f.ParentId, cancellationToken);
        var access = new BroadcastAccess(user, facilities);
        if (user.FacilityId.HasValue && !access.IsActive(user.FacilityId.Value))
            throw DeviceModuleException.Forbidden("Cơ sở của người dùng hoặc cơ sở cấp trên đã ngừng hoạt động.");
        return access;
    }

    public Guid[] ReadableFacilities() => _activeFacilities.Keys.Where(CanRead).ToArray();

    public bool CanManage(Guid facilityId) =>
        IsActive(facilityId) && (!_user.FacilityId.HasValue || _user.FacilityId == facilityId);

    public bool CanRead(Guid facilityId)
    {
        if (!IsActive(facilityId))
            return false;
        return !_user.FacilityId.HasValue ||
            IsUnder(facilityId, _user.FacilityId.Value) || IsUnder(_user.FacilityId.Value, facilityId);
    }

    public void RequireFacility(Guid facilityId, bool write)
    {
        if (!(write ? CanManage(facilityId) : CanRead(facilityId)))
            throw DeviceModuleException.Forbidden("Không có quyền thao tác với bản tin của cơ sở này.");
    }

    public bool CanTargetDevice(Guid ownerFacilityId, Guid deviceFacilityId) =>
        IsActive(deviceFacilityId) && IsUnder(deviceFacilityId, ownerFacilityId);

    private bool IsActive(Guid facilityId) => IsUnder(facilityId, null);

    private bool IsUnder(Guid facilityId, Guid? ancestor)
    {
        var visited = new HashSet<Guid>();
        for (Guid? id = facilityId; id.HasValue;)
        {
            if (!visited.Add(id.Value) || !_activeFacilities.TryGetValue(id.Value, out var parentId))
                return false;
            if (id == ancestor)
                return true;
            id = parentId;
        }
        return !ancestor.HasValue;
    }
}
