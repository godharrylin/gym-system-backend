using gym_system.Application.Common;
using gym_system.Application.Common.Authorization;
using gym_system.Application.MembersUseCase.Commands.RegisterMember;
using gym_system.Application.OrdersUseCase.Commands.CreateOrder;
using gym_system.Application.OrdersUseCase.Services;
using gym_system.Application.TicketPlansUseCase.Queries;
using gym_system.Application.TicketsUseCase.Services;
using gym_system.Domain.Entities.Users;
using gym_system.Domain.Enums;
using Xunit;

namespace gym_system.Application.Tests;

// Reuse the registration fixture's real purchase pipeline and private in-memory repositories.
public sealed partial class RegisterMemberHandlerTests
{
    public sealed class TicketPurchaseAuthorizationTests
    {
        [Theory]
        [InlineData("POST", "inactive")]
        [InlineData("POST", "Staff")]
        [InlineData("POST", "blank")]
        [InlineData("GET", "inactive")]
        [InlineData("GET", "Staff")]
        [InlineData("GET", "blank")]
        [InlineData("GET", "Admin")]
        public async Task Purchase_09_13_08_17_ShouldCheckActorBeforeBusinessAccess(string method, string scenario)
        {
            var f = CreateSut();
            var student = Assert.Single((await f.Handler.Handle(new RegisterMembersCommand
            {
                Members = [new() { Name = "Student", Phone = "0912000001" }]
            })).MemberIds);
            var clock = new FakeClock();
            var actor = scenario == "blank" ? " " : "operator";
            if (scenario != "blank")
            {
                f.UserRepository.StoredUsers.Add(User.Rehydrate(actor, "Operator", "0912000002",
                    "fixture", scenario != "inactive"));
                f.RoleRepository.StoredRoles.Add(UserRole.Assign(actor,
                    scenario == "Staff" ? UserRoleCode.Staff : UserRoleCode.Admin, clock.Now(), true));
            }
            var catalog = new FakeTicketPlanCatalogQueryService();
            var eligibility = new TicketPlanEligibilityService(f.ProfileRepository, f.RoleRepository, clock, []);
            var purchase = new TicketPurchaseService(f.UserRepository, f.RoleRepository, f.ProfileRepository,
                f.TicketPlanRepository, catalog, eligibility, new RenewalTicketPassEligibilityService(f.PassRepository),
                f.OrderRepository, f.PassRepository, clock, new CurrentTicketService(f.PassRepository, f.ProfileRepository));
            var permissions = new UserPermissionService(f.RoleRepository);
            var create = new CreateOrderHandler(purchase, f.UnitOfWork, permissions, f.UserRepository);
            var query = new GetPurchasableTicketPlansForStudentHandler(catalog, eligibility, permissions, f.UserRepository);
            var begins = f.UnitOfWork.BeginCount;
            var calls = f.PassRepository.Calls.ToArray();

            async Task Invoke()
            {
                if (method == "POST")
                    await create.Handle(new CreateOrderCommand
                    {
                        OperatorId = actor, BuyerId = student, PaymentStatus = PaymentState.UnPaid,
                        PaymentMethod = "Cash",
                        TicketPurchase = new() { TicketPlanKindCode = "PACK_10", BeneficiaryStudentIds = [student] }
                    });
                else
                    Assert.NotEmpty(await query.Handle(student, actor));
            }

            if (scenario == "Admin") await Invoke();
            else await Assert.ThrowsAsync<ForbiddenException>(Invoke);
            Assert.Equal(begins, f.UnitOfWork.BeginCount);
            Assert.Equal(calls, f.PassRepository.Calls.ToArray());
            Assert.Empty(f.OrderRepository.StoredOrders);
            Assert.Empty(f.PassRepository.StoredPasses);
            Assert.Empty(f.ProfileRepository.UpdatedSnapshots);
        }
    }
}
