using gym_system.Application.Common.Authorization;
using gym_system.Application.OrdersUseCase.Services;
using gym_system.Application.TicketsUseCase.Services;
using gym_system.Application.TicketPlansUseCase.Queries;
using gym_system.Domain.Entities.Members;
using gym_system.Domain.Entities.Orders;
using gym_system.Domain.Entities.Tickets;
using gym_system.Domain.Entities.Users;
using gym_system.Domain.Enums;
using gym_system.Domain.Exceptions;
using gym_system.Domain.Repositories;
using Xunit;

namespace gym_system.Application.Tests;

public sealed class UnpaidTicketOrderPaymentServiceTests
{
    private static readonly DateTime PaidAt = new(2026, 9, 3, 14, 30, 0);

    [Fact]
    public async Task Payment_05_14_ShouldPreserveOriginalPassWithoutReconcile()
    {
        var f = new Fixture();
        var original = Assert.Single(f.PassRepository.Passes);
        await f.Service.PayAsync("ORD-1", "Cash", "ADMIN-1");
        Assert.Equal(PaidAt, f.OrderRepository.MarkedPaidAt);
        Assert.Same(original, Assert.Single(f.PassRepository.Passes));
        Assert.Equal(0, f.PassRepository.ReconcileCalls);
        Assert.Equal("Paid", f.ProfileRepository.Profile.CurrentTicket?.TicketPaymentState);
    }

    [Fact]
    public async Task Payment_05_03_ShouldCollectOriginalAmountAfterPriceIncrease()
        => await Collect(new Fixture(planPrice: 2100m));

    [Fact]
    public async Task Payment_05_06_ShouldCollectAfterEligibilityLapses()
        => await Collect(new Fixture(canPurchase: false));

    [Fact]
    public async Task Payment_05_05_ShouldCollectDelistedPlanWithoutReplacingAnotherSnapshot()
        => await Collect(new Fixture(delisted: true));

    [Theory]
    [InlineData(30, false)]
    [InlineData(2, true)]
    public async Task Payment_05_06_ShouldKeepDiscountAfterNewOnlyExpires(int days, bool used)
        => await Collect(new Fixture(newOnlyAtPayment: true, assignedAt: PaidAt.AddDays(-days),
            hasPass: used, amount: used ? 1700m : 1960m));

    [Fact]
    public void Payment_05_14_ShouldNeverCallLifecycleService()
    {
        Assert.DoesNotContain(typeof(UnpaidTicketOrderPaymentService).GetConstructors()
            .SelectMany(c => c.GetParameters()), p => p.ParameterType == typeof(ICurrentTicketService));
    }

    private static async Task Collect(Fixture f)
    {
        await f.AssertChangedPurchaseConditionsAsync();
        var before = Assert.Single(f.PassRepository.Passes);
        var profile = f.ProfileRepository.Profile;
        profile.UpdateCurrentTicket(new CurrentTicketSnapshot { TicketId = "OTHER", TicketPaymentState = "UnPaid" });
        await f.Service.PayAsync("ORD-1", "Cash", "ADMIN-1");
        Assert.Equal(PaidAt, f.OrderRepository.MarkedPaidAt);
        Assert.Equal(0, f.PassRepository.ReconcileCalls);
        Assert.Same(before, Assert.Single(f.PassRepository.Passes));
        Assert.Equal("OTHER", profile.CurrentTicket?.TicketId);
        Assert.Equal("UnPaid", profile.CurrentTicket?.TicketPaymentState);
    }

    private sealed class FakeWork : IUnitOfWork
    {
        public Task BeginAsync(CancellationToken ct) => Task.CompletedTask;
        public Task CommitAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Fixture
    {
        public Fixture(decimal planPrice = 1960m, bool canPurchase = true,
            bool newOnlyAtPayment = false, DateTime? assignedAt = null, bool hasPass = false,
            bool delisted = false, decimal amount = 1960m)
        {
            var plan = new TicketPlanKind
            {
                Id = "MONTHLY",
                Name = "月票",
                FamilyCode = "MONTHLY",
                Type = TicketPlanType.MPass,
                Price = planPrice,
                DefaultExpireDays = 30,
                IsActive = true
            };
            PassRepository = new FakeTicketPassRepository();
            ProfileRepository = new FakeStudentProfileRepository();
            OrderRepository = new FakeOrderRepository(amount, PassRepository, ProfileRepository.Profile);
            var pass = TicketPass.IssueQueued("ORIGINAL", "U1", "ORD-1", "ITEM-1",
                plan, PaymentState.UnPaid, PaidAt.AddDays(-2));
            pass.Activate(DateOnly.FromDateTime(PaidAt.AddDays(-2)));
            PassRepository.Passes.Add(pass);
            ProfileRepository.Profile.UpdateCurrentTicket(pass.ToSnapshot(PaidAt.AddDays(-2)));
            var roles = new FakeUserRoleRepository(assignedAt ?? PaidAt.AddMonths(-1));
            _plans = new FakeTicketPlanRepository(delisted ? null : plan);
            _catalog = new FakeTicketPlanCatalogQueryService(plan, newOnlyAtPayment);
            _eligibility = newOnlyAtPayment
                ? new TicketPlanEligibilityService(ProfileRepository, roles, new FakeClock(),
                    [new NewOnlyTicketPlanEligibilityRule(new FakePurchaseHistory(hasPass))])
                : new FakeEligibilityService(canPurchase);
            Service = new UnpaidTicketOrderPaymentService(new FakeUserRepository(),
                new UserPermissionService(roles), OrderRepository, PassRepository, new FakeWork(), new FakeClock());
        }

        private readonly FakeTicketPlanRepository _plans;
        private readonly FakeTicketPlanCatalogQueryService _catalog;
        private readonly ITicketPlanEligibilityService _eligibility;

        // The fixture checks today's purchase conditions independently of collection.
        public async Task AssertChangedPurchaseConditionsAsync()
        {
            var plan = Assert.Single(await _catalog.GetActiveTicketPlansAsync(default));
            var active = await _plans.GetActiveByIdAsync(plan.Id, default);
            var context = await _eligibility.GetEligibilityContextAsync("U1", default);
            Assert.NotNull(context);
            var eligible = await _eligibility.CanPurchaseAsync(context, plan, default);
            Assert.True(active is null || plan.Price > 1960m || !eligible);
        }

        public UnpaidTicketOrderPaymentService Service { get; }
        public FakeOrderRepository OrderRepository { get; }
        public FakeTicketPassRepository PassRepository { get; }
        public FakeStudentProfileRepository ProfileRepository { get; }
    }

    private sealed class FakeOrderRepository(decimal amount, FakeTicketPassRepository passes, StudentProfile profile)
        : IOrderRepository
    {
        public DateTime? MarkedPaidAt { get; private set; }

        public Task<OrderBuyer?> FindBuyerAsync(string orderId, CancellationToken ct) =>
            Task.FromResult<OrderBuyer?>(new("U1"));

        public Task<OrderHeader?> LockOrderAsync(string orderId, CancellationToken ct) =>
            Task.FromResult<OrderHeader?>(new(1, orderId, "U1", "UnPaid", amount));

        public Task<IReadOnlyList<OrderLine>> LockItemsAsync(int orderSn, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<OrderLine>>([new(orderSn, 2, "Ticket", "UnPaid", null, 1, 1960m, 1960m, amount)]);

        public Task<IReadOnlyList<OrderPass>> ReadPassesAsync(int orderSn, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<OrderPass>>(passes.Passes.Select(p => new OrderPass(orderSn, 2, p.OwnerId)).ToArray());

        public Task MarkPaidAsync(LockedOrder order, DateTime paidAt, string operatorId, CancellationToken ct)
        {
            Assert.Equal(amount, Assert.Single(order.Items).ActualAmount);
            MarkedPaidAt = paidAt;
            if (profile.CurrentTicket is { } current && passes.Passes.Any(p => p.Id == current.TicketId))
                profile.UpdateCurrentTicket(new CurrentTicketSnapshot
                {
                    TicketId = current.TicketId, TicketPaymentState = "Paid", UpdatedAt = current.UpdatedAt
                });
            return Task.CompletedTask;
        }

        public Task<OrderPersistenceResult> AddAsync(Order order, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class FakeTicketPassRepository : ITicketPassRepository
    {
        public int ReconcileCalls { get; private set; }
        public List<TicketPass> Passes { get; } = [];

        public Task<IReadOnlyList<TicketPassPersistenceResult>> AddRangeAsync(
            IReadOnlyList<TicketPass> passes,
            OrderPersistenceResult orderPersistence,
            CancellationToken ct)
        {
            Passes.AddRange(passes);
            IReadOnlyList<TicketPassPersistenceResult> result = passes
                .Select((pass, index) => new TicketPassPersistenceResult
                {
                    ClientPassId = pass.Id,
                    OwnerId = pass.OwnerId,
                    PassSn = index + 1,
                    PassId = pass.Id
                })
                .ToList();
            return Task.FromResult(result);
        }

        public Task LockOwnerAsync(string ownerId, CancellationToken ct) => Task.CompletedTask;

        public Task<RenewalSourcePass?> FindLatestRenewalSourceAsync(
            string ownerId,
            string familyCode,
            bool acquireLock,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> HasQueuedPassAsync(string ownerId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<CancelledTicketPassResult?> CancelQueuedRenewalAsync(
            string passId,
            DateTime cancelledAt,
            string operatorId,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<CurrentTicketSnapshot?> ReconcileCurrentAsync(
            string ownerId,
            DateOnly today,
            DateTime updatedAt,
            string operatorId,
            CancellationToken ct)
        {
            ReconcileCalls++;
            var pass = Assert.Single(Passes);
            pass.Activate(today);
            return Task.FromResult<CurrentTicketSnapshot?>(pass.ToSnapshot(updatedAt));
        }
    }

    private sealed class FakeStudentProfileRepository : IStudentProfileRepository
    {
        public StudentProfile Profile { get; } = StudentProfile.Create("U1");

        public Task<StudentProfile?> FindByUserIdAsync(string userId, CancellationToken ct) =>
            Task.FromResult<StudentProfile?>(Profile);

        public Task<bool> UpdateCurrentTicketAsync(
            string userId,
            CurrentTicketSnapshot snapshot,
            CancellationToken ct)
        {
            Profile.UpdateCurrentTicket(snapshot);
            return Task.FromResult(true);
        }

        public Task<bool> ClearCurrentTicketAsync(string userId, DateTime updatedAt, CancellationToken ct) =>
            Task.FromResult(true);
        public Task AddAsync(StudentProfile profile, CancellationToken ct) => throw new NotSupportedException();
        public Task AddRangeAsync(IReadOnlyList<StudentProfile> profiles, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> UpdateLastVisitAsync(string userId, DateTime lastVisitAt, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class FakeUserRepository : IUserRepository
    {
        public Task<User?> FindUserByIdAsync(string userId, CancellationToken ct) =>
            Task.FromResult<User?>(User.Rehydrate(userId, "User", "0900000000", "pwd", true));
        public Task<IReadOnlyList<string>> GetExistingPhonesAsync(IReadOnlyList<string> phones, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> AddAsync(User user, CancellationToken ct) => throw new NotSupportedException();
        public Task<User?> FindUserByPhoneAsync(string phone, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ExistsPhoneForOtherUserAsync(string userId, string phone, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> UpdateBasicProfileAsync(string userId, string name, string phone, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class FakeUserRoleRepository(DateTime assignedAt) : IUserRoleRepository
    {
        public Task<UserRole?> GetUserRoleAsync(string userId, UserRoleCode roleType, CancellationToken ct) =>
            Task.FromResult<UserRole?>(userId == "ADMIN-1" && roleType == UserRoleCode.Admin || userId == "U1" && roleType == UserRoleCode.Student
                ? UserRole.Assign(userId, roleType, assignedAt, true) : null);
        public Task<IReadOnlyList<UserRole>> GetActiveRolesAsync(string userId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> AddRoleAsync(UserRole userRole, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ReactivateRoleAsync(string userId, UserRoleCode roleType, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> SetRoleActiveAsync(string userId, UserRoleCode roleType, bool isActive, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class FakeTicketPlanRepository : ITicketPlanRepository
    {
        private readonly TicketPlanKind? _plan;
        public FakeTicketPlanRepository(TicketPlanKind? plan) => _plan = plan;
        public Task<TicketPlanKind?> GetActiveByIdAsync(string ticketPlanKindId, CancellationToken ct) =>
            Task.FromResult<TicketPlanKind?>(_plan);
    }

    private sealed class FakeTicketPlanCatalogQueryService : ITicketPlanCatalogQueryService
    {
        private readonly TicketPlanKind _plan;
        private readonly bool _newOnly;
        public FakeTicketPlanCatalogQueryService(TicketPlanKind plan, bool newOnly)
        {
            _plan = plan;
            _newOnly = newOnly;
        }
        public Task<IReadOnlyList<TicketPlanResult>> GetActiveTicketPlansAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TicketPlanResult>>(
            [
                new TicketPlanResult
                {
                    Id = _plan.Id,
                    Name = _plan.Name,
                    FamilyCode = _plan.FamilyCode,
                    Type = "MONTHLY",
                    Price = _plan.Price,
                    Days = _plan.DefaultExpireDays,
                    Sessions = _plan.DefaultCredit,
                    EligibilityRuleCodes = _newOnly ? ["NEW_ONLY"] : []
                }
            ]);
    }

    private sealed class FakeEligibilityService : ITicketPlanEligibilityService
    {
        private readonly bool _canPurchase;
        public FakeEligibilityService(bool canPurchase) => _canPurchase = canPurchase;

        public Task<StudentTicketPlanEligibilityContext?> GetEligibilityContextAsync(
            string studentId,
            CancellationToken ct) => Task.FromResult<StudentTicketPlanEligibilityContext?>(
            new StudentTicketPlanEligibilityContext
            {
                StudentId = studentId,
                Kind = TicketPlanEligibilityContextKind.ExistingMember,
                IsActiveStudent = true,
                Now = PaidAt
            });

        public StudentTicketPlanEligibilityContext CreateRegistrationContext() =>
            new()
            {
                Kind = TicketPlanEligibilityContextKind.Registration,
                IsActiveStudent = false,
                Now = PaidAt
            };

        public Task<bool> CanPurchaseAsync(
            StudentTicketPlanEligibilityContext context,
            TicketPlanResult ticketPlan,
            CancellationToken ct) => Task.FromResult(_canPurchase);
    }

    private sealed class FakeClock : IClock
    {
        public DateTime Now() => PaidAt;
        public DateOnly Today() => DateOnly.FromDateTime(PaidAt);
    }

    private sealed class FakePurchaseHistory(bool hasPass) : IStudentTicketPurchaseHistoryQueryService
    {
        public Task<bool> HasPurchasedTicketPlanAsync(string studentId, string code, CancellationToken ct)
            => Task.FromResult(hasPass);
    }
}
