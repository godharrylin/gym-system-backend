using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;

namespace gym_system.Application.Common.Authorization;

internal static class ActiveAdminAuthorization
{
    public static async Task EnsureAsync(
        string operatorId, IUserPermissionService permissions, IUserRepository users, CancellationToken ct)
    {
        await permissions.EnsureHasAnyRoleAsync(operatorId, [UserRoleCode.Admin], ct);
        var user = await users.FindUserByIdAsync(operatorId.Trim(), ct);
        if (user is not { IsActive: true })
            throw new ForbiddenException("沒有操作權限");
    }
}
