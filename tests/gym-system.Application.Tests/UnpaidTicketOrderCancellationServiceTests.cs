using gym_system.Application.Common;
using gym_system.Application.Common.Authorization;
using gym_system.Application.OrdersUseCase.Services;
using gym_system.Application.TicketsUseCase.Services;
using gym_system.Application.TicketPlansUseCase.Queries;
using gym_system.Domain.Entities.Members;
using gym_system.Domain.Entities.Orders;
using gym_system.Domain.Entities.Tickets;
using gym_system.Domain.Entities.Users;
using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;
using Xunit;

namespace gym_system.Application.Tests;

public sealed class UnpaidTicketOrderCancellationServiceTests
{
    private static readonly DateTime Now = new(2026, 9, 6);
    private readonly Store store = new();
    private readonly Passes passes = new();
    private UnpaidTicketOrderCancellationService Service => new(new FakeUserRepository(),
        new UserPermissionService(new FakeUserRoleRepository(Now)), store, passes, store,
        new CurrentTicketService(passes, new FakeStudentProfileRepository()), store, store);

    [Theory]
    [InlineData("U1")]
    [InlineData("inactive")]
    public async Task Cancel_06_05_DeniesUnauthorizedActorBeforeLookup(string actor)
    {
        await Assert.ThrowsAsync<ForbiddenException>(() => Service.CancelAsync("O", "原因", actor));
        Assert.Empty(store.Calls);
    }

    [Fact]
    public async Task Cancel_06_07_RequiresReasonBeforeLookup()
    {
        var error = await Assert.ThrowsAsync<OrderCancellationRejectedException>(() => Service.CancelAsync("O", "  ", "ADMIN-1"));
        Assert.Equal("CANCELLATION_REASON_REQUIRED", error.ReasonCode);
        Assert.Empty(store.Calls);
    }

    [Theory]
    [InlineData("changed", "ORDER_OWNER_CHANGED")]
    [InlineData("Paid", "ORDER_NOT_UNPAID")]
    [InlineData("PartialPaid", "ORDER_NOT_UNPAID")]
    [InlineData("Cancel", "ORDER_ALREADY_CANCELLED")]
    [InlineData("amount", "ORDER_INCONSISTENT")]
    [InlineData("foreign", "ORDER_INCONSISTENT")]
    [InlineData("quantity", "ORDER_INCONSISTENT")]
    [InlineData("child", "ORDER_RENEWAL_BOUND")]
    public async Task Cancel_06_05_06_12_06_19_06_20_RejectsBeforeWrite(string defect, string code)
    {
        store.Defect = defect;
        var error = await Assert.ThrowsAsync<OrderCancellationRejectedException>(() => Service.CancelAsync("O", "原因", "ADMIN-1"));
        Assert.Equal(code, error.ReasonCode);
        if (defect == "child") Assert.Equal("B", Assert.Single(error.RelatedPassIds));
        if (defect == "changed") Assert.DoesNotContain("items", store.Calls);
        Assert.Equal("rollback", store.Calls.Last());
        Assert.DoesNotContain("write", store.Calls);
        Assert.Equal(1, passes.Locks);
    }

    [Fact]
    public async Task Cancel_06_05_06_22_InactiveBuyerReconcilesOnceUnderOriginalLocks()
    {
        await Service.CancelAsync("O", " 原因 ", "ADMIN-1");
        Assert.Equal(new[] { "find", "begin", "header", "items", "set", "write", "audit", "commit" }, store.Calls);
        Assert.Equal(1, passes.Locks);
        Assert.Equal(1, passes.Reconciles);
    }

    [Fact]
    public async Task Cancel_06_03_ExpiredChildDoesNotExtendGrace()
    {
        var result = await new RenewalTicketPassEligibilityService(passes).EvaluateAsync("U1", "M", Now, false, default);
        Assert.Equal("RENEWAL_WINDOW_EXPIRED", result.FailureCode);
    }

    private sealed class Store : IOrderRepository, IOrderCancellationRepository, IUnitOfWork, IClock
    {
        public List<string> Calls { get; } = [];
        public string Defect { get; set; } = "";
        public DateTime Now() => UnpaidTicketOrderCancellationServiceTests.Now;
        public DateOnly Today() => DateOnly.FromDateTime(Now());
        private Task Log(string step) { Calls.Add(step); return Task.CompletedTask; }
        public Task BeginAsync(CancellationToken ct) => Log("begin");
        public Task CommitAsync(CancellationToken ct) => Log("commit");
        public Task RollbackAsync(CancellationToken ct) => Log("rollback");
        public Task<OrderBuyer?> FindBuyerAsync(string id, CancellationToken ct)
        {
            Calls.Add("find");
            return Task.FromResult<OrderBuyer?>(new("U1"));
        }
        public Task<OrderHeader?> LockOrderAsync(string id, CancellationToken ct)
        {
            Calls.Add("header");
            return Task.FromResult<OrderHeader?>(new(1, id, Defect == "changed" ? "U2" : "U1",
                Defect is "Paid" or "PartialPaid" or "Cancel" ? Defect : "UnPaid", 100));
        }
        public Task<IReadOnlyList<OrderLine>> LockItemsAsync(int sn, CancellationToken ct)
        {
            Calls.Add("items");
            return Task.FromResult<IReadOnlyList<OrderLine>>([new(1, 1, "Ticket", "UnPaid", null,
                Defect == "quantity" ? 2 : 1, 100, 100, Defect == "amount" ? 99 : 100)]);
        }
        public Task<CancellationSet> LockPassesAsync(LockedOrder order, CancellationToken ct)
        {
            Calls.Add("set");
            var target = new CancellationPass(1, "A", 1, 1, "U1", "Active", null, 10, 10, true);
            return Task.FromResult(new CancellationSet(Now(), Defect == "child"
                ? [target, target with { Sn = 2, Id = "B", SourceSn = 1, OrderSn = 2, ItemSn = 2 }] : [target],
                Defect == "foreign"));
        }
        public Task<IReadOnlyList<UsageEvidence>> ReadEvidenceAsync(string owner, IReadOnlyList<CancellationPass> targets,
            CancellationToken ct) => Task.FromResult<IReadOnlyList<UsageEvidence>>([]);
        public Task CancelAsync(CancellationWrite change, CancellationToken ct) => Log("write");
        public Task AuditAsync(CancellationWrite change, CancellationToken ct)
        {
            Assert.Equal("原因", change.Reason);
            return Log("audit");
        }
        public Task<OrderPersistenceResult> AddAsync(Order order, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<OrderPass>> ReadPassesAsync(int sn, CancellationToken ct) => throw new NotSupportedException();
        public Task MarkPaidAsync(LockedOrder order, DateTime at, string actor, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Passes : ITicketPassRepository
    {
        public int Locks { get; private set; }
        public int Reconciles { get; private set; }
        public Task LockOwnerAsync(string ownerId, CancellationToken ct)
        {
            Locks++;
            return Task.CompletedTask;
        }
        public Task<CurrentTicketSnapshot?> ReconcileLockedAsync(string ownerId, DateOnly day, DateTime at,
            string actor, CancellationToken ct)
        {
            Reconciles++;
            return Task.FromResult<CurrentTicketSnapshot?>(null);
        }
        public Task<RenewalSourcePass?> FindLatestRenewalSourceAsync(string owner, string family, bool acquireLock, CancellationToken ct) =>
            Task.FromResult<RenewalSourcePass?>(new()
            {
                PassSn = 1, FamilyCode = "M", ValidStatus = TicketValidStatus.Expire,
                ValidStartDate = new(2026, 1, 1), ValidEndDate = new(2026, 1, 31),
                EndReason = TicketEndReason.Expire, EndedAt = new(2026, 1, 31),
                HasCancelledRenewal = true, LastCancelledRenewalAt = Now
            });
        public Task<IReadOnlyList<TicketPassPersistenceResult>> AddRangeAsync(
            IReadOnlyList<TicketPass> passes,
            OrderPersistenceResult orderPersistence,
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
            CancellationToken ct) => throw new NotSupportedException();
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
            Task.FromResult<User?>(User.Rehydrate(userId, "User", "0900000000", "pwd", userId == "ADMIN-1"));
        public Task<IReadOnlyList<string>> GetExistingPhonesAsync(IReadOnlyList<string> phones, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> AddAsync(User user, CancellationToken ct) => throw new NotSupportedException();
        public Task<User?> FindUserByPhoneAsync(string phone, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ExistsPhoneForOtherUserAsync(string userId, string phone, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> UpdateBasicProfileAsync(string userId, string name, string phone, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class FakeUserRoleRepository(DateTime assignedAt) : IUserRoleRepository
    {
        public Task<UserRole?> GetUserRoleAsync(string userId, UserRoleCode roleType, CancellationToken ct) =>
            Task.FromResult<UserRole?>((userId == "ADMIN-1" || userId == "inactive") && roleType == UserRoleCode.Admin || userId == "U1" && roleType == UserRoleCode.Student
                ? UserRole.Assign(userId, roleType, assignedAt, true) : null);
        public Task<IReadOnlyList<UserRole>> GetActiveRolesAsync(string userId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> AddRoleAsync(UserRole userRole, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ReactivateRoleAsync(string userId, UserRoleCode roleType, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> SetRoleActiveAsync(string userId, UserRoleCode roleType, bool isActive, CancellationToken ct) => throw new NotSupportedException();
    }
}
