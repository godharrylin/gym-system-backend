using gym_system.Application.Common;
using gym_system.Application.Common.Authorization;
using gym_system.Application.MembersUseCase.Queries.GetStudentMemberList;
using gym_system.Application.TicketsUseCase.Queries;
using gym_system.Application.TicketsUseCase.Services;
using gym_system.Domain.Entities.Members;
using gym_system.Domain.Entities.Users;
using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;
using Xunit;

namespace gym_system.Application.Tests;

public sealed class StudentTicketAccountQueryTests
{
    private static readonly DateTime Created = new(2026, 12, 29, 23, 59, 59);

    private static AccountPass Pass(int sn, int? source = null) =>
        new(new(sn, $"P{sn}", 1, 1, "S", "UnActive", source, 1, 1, true), "PACK", "Single", "PACK", null, null);

    private static StudentTicketAccountResult Read(AccountPass[] passes, int quantity = 1, decimal amount = 300,
        string payment = "UnPaid", DateTime? paid = null, params UsageEvidence[] evidence) =>
        StudentTicketAccountPolicy.Evaluate("S", [new(new(1, "ORD", "S", payment, amount), Created)],
            [new(1, 1, "Ticket", payment, paid, quantity, 300, 300 * quantity, 300 * quantity)], passes, evidence);

    [Fact]
    public void Policy_07_16_ShouldCountThreeTicketsOnce()
    {
        var result = Read([Pass(1), Pass(2), Pass(3)], 3, 900);
        Assert.Equal(900m, result.TotalOutstandingAmount);
        Assert.Equal(3, Assert.Single(result.Orders).TicketCount);
        Assert.Equal(new[] { "P3", "P2", "P1" }, result.TicketPasses.Select(p => p.Pass.Ticket.Id));
    }

    [Theory]
    [InlineData(1, 301)]
    [InlineData(2, 600)]
    public void Policy_07_17_ShouldKeepInconsistentDebt(int quantity, int amount)
    {
        var result = Read([Pass(1)], quantity, amount);
        var order = Assert.Single(result.Orders);
        Assert.Equal((decimal)amount, result.TotalOutstandingAmount);
        Assert.Equal("ORDER_INCONSISTENT", order.CancellationReasonCode);
        Assert.False(order.CanCancelOrder);
        Assert.False(order.CanPay);
    }

    [Theory]
    [InlineData("Succeeded", "ORDER_TICKET_USED")]
    [InlineData("CheckIn", "ORDER_TICKET_USED")]
    [InlineData("Consume", "ORDER_TICKET_USED")]
    [InlineData("Reserved", "ORDER_USAGE_PENDING")]
    [InlineData("Unknown", "ORDER_USAGE_REVIEW_REQUIRED")]
    public void Policy_07_20_ShouldCheckEveryTicket(string kind, string reason)
    {
        var order = Assert.Single(Read([Pass(1), Pass(2)], 2, 600,
            evidence: [new("P2", "S", kind, Created)]).Orders);
        Assert.Equal(reason, order.CancellationReasonCode);
        Assert.True(order.CanPay);
        Assert.False(order.CanCancelOrder);
    }

    [Fact]
    public void Policy_07_20_ShouldBlockRenewalParent()
    {
        var child = Pass(2, 1);
        var order = Assert.Single(Read([Pass(1), child with { Ticket = child.Ticket with { OrderSn = 2, ItemSn = 2 } }]).Orders);
        Assert.Equal("P2", Assert.Single(order.RelatedPassIds));
        Assert.Equal("ORDER_RENEWAL_BOUND", order.CancellationReasonCode);
        Assert.False(order.CanCancelOrder);
        Assert.True(order.CanPay);
    }

    [Theory]
    [InlineData("Paid", true, true, true)]
    [InlineData("Paid", false, true, false)]
    [InlineData("Paid", true, false, false)]
    [InlineData("UnPaid", false, true, false)]
    public void Policy_07_19_ShouldRequirePaidRenewal(string payment, bool timestamp, bool source, bool expected)
    {
        var parent = Pass(1);
        var result = Read([parent with { Ticket = parent.Ticket with { OrderSn = 2, ItemSn = 2 } }, Pass(2, source ? 1 : null)],
            payment: payment, paid: timestamp ? Created : null);
        Assert.Equal(expected, Assert.Single(result.TicketPasses).CanCancel);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("inactive")]
    [InlineData("missing")]
    [InlineData("student")]
    public async Task Handler_07_22_ShouldDenyBeforeReadingStudent(string? actor)
    {
        var fake = new Reads();
        var list = new GetStudentMemberListHandler(null!, null!, fake, fake);
        await Assert.ThrowsAsync<ForbiddenException>(() => list.Handle(new(), actor, default));
        await Assert.ThrowsAsync<ForbiddenException>(() => fake.Handler.Handle("S", actor));
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task Handler_07_22_ShouldStopAtMissingProfile()
    {
        var fake = new Reads();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => fake.Handler.Handle("unknown", "staff"));
        Assert.Equal("profile", Assert.Single(fake.Calls));
    }

    [Fact]
    public async Task Handler_07_23_ShouldOnlyReadProfileAndAccount()
    {
        var fake = new Reads();
        var result = await fake.Handler.Handle(" S ", "staff");
        Assert.Equal(new[] { "profile", "account:S" }, fake.Calls);
        Assert.Empty(result.TicketPasses);
        Assert.Empty(result.Orders);
        Assert.Equal(0m, result.TotalOutstandingAmount);
    }

    private sealed class Reads : IStudentTicketAccountQueryService, IStudentProfileRepository, IUserRepository, IUserPermissionService
    {
        public GetStudentTicketPassesHandler Handler => new(this, this, this, this);
        public List<string> Calls { get; } = [];

        public Task EnsureHasAnyRoleAsync(string? id, IReadOnlyCollection<UserRoleCode> roles, CancellationToken ct)
        {
            Assert.Equal(new[] { UserRoleCode.Admin, UserRoleCode.Staff }, roles);
            if (id is null or "student") throw new ForbiddenException("Denied");
            return Task.CompletedTask;
        }

        public Task<User?> FindUserByIdAsync(string id, CancellationToken ct) =>
            Task.FromResult(id == "missing" ? null : User.Rehydrate(id, "Test", "0912345678", "test", id != "inactive"));

        public Task<StudentProfile?> FindByUserIdAsync(string id, CancellationToken ct)
        {
            Calls.Add("profile");
            return Task.FromResult(id == "S" ? StudentProfile.Create(id) : null);
        }

        public Task<StudentTicketAccountResult> GetByStudentIdAsync(string id, CancellationToken ct)
        {
            Calls.Add("account:" + id);
            return Task.FromResult(new StudentTicketAccountResult([], []));
        }

        public Task AddAsync(StudentProfile p, CancellationToken ct) => throw new NotSupportedException();
        public Task AddRangeAsync(IReadOnlyList<StudentProfile> p, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> UpdateLastVisitAsync(string id, DateTime at, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> UpdateCurrentTicketAsync(string id, CurrentTicketSnapshot s, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ClearCurrentTicketAsync(string id, DateTime at, CancellationToken ct) => throw new NotSupportedException();
        public Task<User?> FindUserByPhoneAsync(string phone, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetExistingPhonesAsync(IReadOnlyList<string> phones, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> AddAsync(User u, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ExistsPhoneForOtherUserAsync(string id, string phone, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> UpdateBasicProfileAsync(string id, string name, string phone, CancellationToken ct) => throw new NotSupportedException();
    }
}
