using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;

namespace gym_system.Application.Common.Authorization;

internal static class StudentQueryAuthorization
{
    public static async Task EnsureAsync(string? actor, IUserPermissionService permissions,
        IUserRepository users, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(actor)) throw new ForbiddenException("缺少使用者身分");
        actor = actor.Trim();
        await permissions.EnsureHasAnyRoleAsync(actor, [UserRoleCode.Admin, UserRoleCode.Staff], ct);
        if (await users.FindUserByIdAsync(actor, ct) is not { IsActive: true })
            throw new ForbiddenException("操作者帳號不存在或已停用");
    }
}
