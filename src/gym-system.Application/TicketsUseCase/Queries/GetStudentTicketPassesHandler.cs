using gym_system.Application.Common.Authorization;
using gym_system.Domain.Repositories;

namespace gym_system.Application.TicketsUseCase.Queries;

public sealed class GetStudentTicketPassesHandler(IStudentTicketAccountQueryService accounts,
    IStudentProfileRepository profiles, IUserPermissionService permissions, IUserRepository users)
{
    public async Task<StudentTicketAccountResult> Handle(string studentId, string? actor, CancellationToken ct = default)
    {
        await StudentQueryAuthorization.EnsureAsync(actor, permissions, users, ct);
        var id = studentId.Trim();
        if (id.Length == 0 || await profiles.FindByUserIdAsync(id, ct) is null)
            throw new KeyNotFoundException("學生不存在或沒有 Profile");

        return await accounts.GetByStudentIdAsync(id, ct);
    }
}
