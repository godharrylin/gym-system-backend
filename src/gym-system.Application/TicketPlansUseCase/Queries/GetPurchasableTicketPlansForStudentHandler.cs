using gym_system.Application.Common.Authorization;
using gym_system.Domain.Repositories;

namespace gym_system.Application.TicketPlansUseCase.Queries
{
    public sealed class GetPurchasableTicketPlansForStudentHandler
    {
        private readonly ITicketPlanCatalogQueryService _ticketPlanCatalogQueryService;
        private readonly IUserPermissionService _permissions;
        private readonly IUserRepository _users;
        private readonly ITicketPlanEligibilityService _ticketPlanEligibilityService;

        public GetPurchasableTicketPlansForStudentHandler(
            ITicketPlanCatalogQueryService ticketPlanCatalogQueryService,
            ITicketPlanEligibilityService ticketPlanEligibilityService,
            IUserPermissionService permissions,
            IUserRepository users)
        {
            _permissions = permissions;
            _users = users;
            _ticketPlanCatalogQueryService = ticketPlanCatalogQueryService;
            _ticketPlanEligibilityService = ticketPlanEligibilityService;
        }

        public async Task<IReadOnlyList<TicketPlanResult>> Handle(string studentId, string operatorId, CancellationToken ct = default)
        {
            await ActiveAdminAuthorization.EnsureAsync(operatorId, _permissions, _users, ct);
            if (string.IsNullOrWhiteSpace(studentId))
            {
                throw new InvalidOperationException("學生 ID 必填");
            }

            var ticketPlans = await _ticketPlanCatalogQueryService.GetActiveTicketPlansAsync(ct);
            var context = await _ticketPlanEligibilityService.GetEligibilityContextAsync(studentId, ct);
            if (context is null)
            {
                return [];
            }

            var purchasablePlans = new List<TicketPlanResult>();

            foreach (var ticketPlan in ticketPlans)
            {
                if (await _ticketPlanEligibilityService.CanPurchaseAsync(context, ticketPlan, ct))
                {
                    purchasablePlans.Add(ticketPlan);
                }
            }

            return purchasablePlans;
        }
    }
}
