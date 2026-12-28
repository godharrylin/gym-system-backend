using gym_system.Domain.Entities.Members;
using gym_system.Domain.Entities.Orders;
using gym_system.Domain.Entities.Tickets;
using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;
using gym_system.Infrastructures;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace gym_system.Api.Tests;

// Exercises the actual in-memory repository through DI, not a test double.
public sealed class InMemoryTicketPassReconcileTests
{
    private static readonly DateOnly Today = new(2026, 9, 7);
    private static readonly DateTime Now = new(2026, 9, 7, 10, 0, 0);

    [Theory]
    [InlineData(0, "current", "direct")]
    [InlineData(1, "current", "direct")]
    [InlineData(0, "old", "unrelated")]
    [InlineData(0, "missing", "unrelated")]
    public async Task Memory_04_09_ShouldUseOnlyProjectedDepletedSource_WhenNoActivePass(
        int daysLater, string projected, string expected)
    {
        using var fixture = new Fixture();
        await fixture.Seed(Source("old", TicketValidStatus.Expire, Today.AddDays(-2)),
            Source("current", TicketValidStatus.Depleted, Today),
            Queue("unrelated", source: 1, paidAt: Now.AddDays(-10)),
            Queue("direct", source: 2, state: PaymentState.UnPaid));
        await fixture.Project(projected);
        Assert.Equal(expected, (await fixture.Reconcile(Today.AddDays(daysLater)))?.TicketId);
    }

    [Fact] // S09: the just-ended source's direct renewal precedes older unrelated renewals.
    public async Task Reconcile_ShouldPrioritizeDirectSuccessorOfJustEndedSource()
    {
        using var fixture = new Fixture();
        var old = Source("old", TicketValidStatus.Expire, Today.AddDays(-2));
        var current = Source("current", TicketValidStatus.Active, Today.AddDays(-1));
        var unrelated = Queue("unrelated", source: 1, paidAt: Now.AddDays(-10));
        var direct = Queue("direct", source: 2, paidAt: Now.AddDays(-2));
        await fixture.Seed(old, current, unrelated, direct);

        var snapshot = await fixture.Reconcile();

        Assert.Equal("direct", snapshot!.TicketId);
        Assert.Equal(TicketValidStatus.Expire, current.ValidStatus);
        Assert.Equal(TicketValidStatus.UnActive, unrelated.ValidStatus);
        Assert.Equal("direct", (await fixture.Reconcile())!.TicketId);
    }

    [Fact] // S01/S02/S04/S11: preserve single credits, payment and FIFO when yielding/resuming.
    public async Task Single_ShouldYieldWithoutLosingCreditsAndResumeAtOriginalPosition()
    {
        using var fixture = new Fixture();
        var single = Queue("single", code: "SINGLE", paidAt: Now.AddDays(-5));
        single.Activate(Today.AddDays(-5));
        single.UseCredit(Now.AddDays(-1));
        var otherSingle = Queue("other-single", code: "SINGLE", paidAt: Now.AddDays(-4));
        var monthly = Queue("monthly");
        await fixture.Seed(single, otherSingle, monthly);

        Assert.Equal("monthly", (await fixture.Reconcile())!.TicketId);
        Assert.Equal(TicketValidStatus.UnActive, single.ValidStatus);
        Assert.Equal(2, single.CreditsRemaining);
        Assert.Equal(Now.AddDays(-5), single.PaidAt);
        Assert.Null(single.ValidStartDate);
        Assert.Null(single.ValidEndDate);
        Assert.Null(single.EndedAt);
        Assert.Null(single.EndReason);
        Assert.Equal("monthly", (await fixture.Reconcile())!.TicketId);
        Assert.Equal("single", (await fixture.Reconcile(Today.AddDays(30)))!.TicketId);
        Assert.Equal(2, single.CreditsRemaining);
        Assert.Equal(TicketValidStatus.UnActive, otherSingle.ValidStatus);
    }

    [Fact] // S03/S10: paid non-single tickets queue globally; next non-single precedes singles.
    public async Task ActiveNonSingle_ShouldNotBePreemptedByOtherFamily()
    {
        using var fixture = new Fixture();
        var current = Queue("current");
        current.Activate(Today);
        var otherFamily = Queue("other-family", code: "YEAR", family: "YEAR");
        var single = Queue("single", code: "SINGLE", paidAt: Now.AddDays(-5));
        await fixture.Seed(current, otherFamily, single);

        Assert.Equal("current", (await fixture.Reconcile())!.TicketId);
        Assert.Equal(TicketValidStatus.UnActive, otherFamily.ValidStatus);
        Assert.Equal("other-family", (await fixture.Reconcile(Today.AddDays(30)))!.TicketId);
        Assert.Equal(TicketValidStatus.UnActive, single.ValidStatus);
    }

    [Theory] // S05: a future renewal cannot block the single or a later usable standard ticket.
    [InlineData(false)]
    [InlineData(true)]
    public async Task FutureRenewal_ShouldNotBlockAvailableTicket(bool addStandard)
    {
        using var fixture = new Fixture();
        var source = Source("source", TicketValidStatus.Expire, Today);
        var future = Queue("future", source: 1, paidAt: Now.AddDays(-1));
        var single = Queue("single", code: "SINGLE");
        single.Activate(Today);
        var standard = Queue("standard");
        await fixture.Seed(addStandard ? [source, future, single, standard] : [source, future, single]);

        Assert.Equal(addStandard ? "standard" : "single", (await fixture.Reconcile())!.TicketId);
        Assert.Equal(TicketValidStatus.UnActive, future.ValidStatus);
    }

    [Fact] // S05/S09: expire an unusable candidate and give its successor priority.
    public async Task ExpiredCandidate_ShouldBeSkippedAndItsSuccessorActivated()
    {
        using var fixture = new Fixture();
        var source = Source("source", TicketValidStatus.Expire, Today.AddDays(-60));
        var expired = Queue("expired", source: 1, paidAt: Now.AddDays(-60));
        var child = Queue("child", source: 2, paidAt: Now.AddDays(-5));
        var standard = Queue("standard");
        var single = Queue("single", code: "SINGLE");
        single.Activate(Today);
        await fixture.Seed(source, expired, child, standard, single);

        Assert.Equal("child", (await fixture.Reconcile())!.TicketId);
        Assert.Equal(TicketValidStatus.Expire, expired.ValidStatus);
        Assert.Equal(TicketValidStatus.UnActive, single.ValidStatus);
        Assert.Equal(TicketValidStatus.UnActive, standard.ValidStatus);
    }

    [Theory] // S06/S07/A06: only SKU SINGLE is exempt, regardless of family name.
    [InlineData("SINGLE", "OTHER", false)]
    [InlineData("PACK_10", "SINGLE", true)]
    [InlineData("MONTHLY", "MONTHLY", true)]
    public async Task QueueConflict_ShouldUseSkuNotFamily(string code, string family, bool conflict)
    {
        using var fixture = new Fixture();
        await fixture.Seed(Queue("queued", code, family));
        Assert.Equal(conflict, await fixture.Repository.HasQueuedPassAsync("U1", CancellationToken.None));
    }

    [Fact] // A06: a non-SINGLE SKU must never use the single's yield operation.
    public void NonSingleWithSingleFamily_ShouldKeepValidityAndRejectYield()
    {
        var pass = Queue("pack", code: "PACK_10", family: "SINGLE");
        pass.Activate(Today);
        Assert.Equal(Today.AddDays(29), pass.ValidEndDate);
        Assert.Throws<InvalidOperationException>(pass.YieldSingleToQueue);
        Assert.Equal(TicketValidStatus.Active, pass.ValidStatus);
    }

    [Fact]
    public async Task DepletedSource_ShouldActivatePaidRenewalOnSameDay_AndUseSuppliedTaiwanTime()
    {
        using var fixture = new Fixture();
        var source = Source("source", TicketValidStatus.Depleted, Today);
        var renewal = Queue("renewal", source: 1, paidAt: Now.AddDays(-2));
        var single = Queue("single", code: "SINGLE");
        single.Activate(Today);
        await fixture.Seed(source, renewal, single);

        var result = await fixture.Reconcile();

        Assert.Equal("renewal", result!.TicketId);
        Assert.Equal("MONTHLY", result.PlanCode);
        Assert.Equal(Today, result.TicketStartDate);
        Assert.Equal(Today.AddDays(29), result.TicketExpireDate);
        Assert.Equal(Now, result.UpdatedAt);
        Assert.Equal(TicketValidStatus.UnActive, single.ValidStatus);
        Assert.Equal(3, single.CreditsRemaining);
        Assert.Equal("renewal", (await fixture.Reconcile())!.TicketId);
    }

    [Fact]
    public async Task ExpiryDayActiveTicket_ShouldRemainActive_UntilFollowingDay()
    {
        using var fixture = new Fixture();
        var source = Source("source", TicketValidStatus.Active, Today);
        var renewal = Queue("renewal", source: 1, paidAt: Now.AddDays(-2));
        await fixture.Seed(source, renewal);

        Assert.Equal("source", (await fixture.Reconcile())!.TicketId);
        var next = await fixture.Reconcile(Today.AddDays(1));
        Assert.Equal("renewal", next!.TicketId);
        Assert.Equal(Today.AddDays(1), next.TicketStartDate);
        Assert.Equal(TicketValidStatus.Expire, source.ValidStatus);
    }

    [Fact]
    public async Task Memory_03_01_ShouldUseBuyAt_WhenIssueAndPaymentOrderDiffer()
    {
        using var fixture = new Fixture();
        await fixture.SeedOrder("later", Now.AddDays(-3), Now.AddDays(-3), Now.AddDays(-2));
        await fixture.SeedOrder("earlier", Now.AddDays(-4), Now.AddDays(-1), Now);
        Assert.Equal("earlier", (await fixture.Reconcile())?.TicketId);
    }

    [Fact]
    public async Task Memory_03_01_ShouldUseBuyAtForUnpaidOrders()
    {
        using var fixture = new Fixture();
        await fixture.SeedOrder("later", Now.AddSeconds(-2), Now.AddSeconds(-2), null);
        await fixture.SeedOrder("earlier", Now.AddSeconds(-3), Now, null);
        var current = await fixture.Reconcile();
        Assert.Equal("earlier", current?.TicketId);
        Assert.Equal("UnPaid", current?.TicketPaymentState);
    }

    [Fact]
    public async Task Memory_03_01_ShouldUseIssuedAt_WhenOrdersAreAbsent()
    {
        using var fixture = new Fixture();
        var later = Queue("later", paidAt: Now.AddDays(-1));
        var earlier = Queue("earlier", issuedAt: Now.AddDays(-2), paidAt: Now);
        await fixture.Seed(later, earlier);
        Assert.Equal("earlier", (await fixture.Reconcile())?.TicketId);
    }

    [Fact]
    public async Task Memory_03_01_ShouldReturnGlobalPassNumbers_WhenAddingMultipleBatches()
    {
        using var fixture = new Fixture();
        var first = await fixture.Seed(Queue("first"), Queue("second"));
        var second = await fixture.Seed(Queue("third"), Queue("fourth"));
        Assert.Equal(new[] { 1, 2, 3, 4 }, first.Concat(second).Select(x => x.PassSn));
        Assert.Equal("first", (await fixture.Reconcile())?.TicketId);
    }

    [Fact]
    public async Task Memory_03_02_ShouldPreferUnpaidDirectRenewal_WhenSourceJustExpired()
    {
        using var fixture = new Fixture();
        var old = Source("old", TicketValidStatus.Expire, Today.AddDays(-2));
        var source = Source("source", TicketValidStatus.Active, Today.AddDays(-1));
        var direct = TicketPass.IssueQueued("direct", "U1", "new", "new-item", Plan("MONTHLY"),
            PaymentState.UnPaid, Now.AddDays(-1), renewedFromPassSn: 2);
        await fixture.Seed(old, source, Queue("other", source: 1, paidAt: Now.AddDays(-3)), direct);
        var selected = await fixture.Reconcile();
        Assert.Equal("direct", selected?.TicketId);
        Assert.Equal("UnPaid", selected?.TicketPaymentState);
        Assert.Equal(Today, direct.ValidStartDate);
    }

    [Fact]
    public async Task Memory_03_06_ShouldIncludeUnpaidInQueueAndSources_WhenEligible()
    {
        using var fixture = new Fixture();
        var pass = TicketPass.IssueQueued("pending", "U1", "order", "item", Plan("MONTHLY"),
            PaymentState.UnPaid, Now);
        await fixture.Seed(pass);
        Assert.True(await fixture.Repository.HasQueuedPassAsync("U1", default));
        for (var i = 0; i < 3; i++)
        {
            var current = await fixture.Reconcile(Today.AddDays(i));
            Assert.Equal(pass.Id, current?.TicketId);
            Assert.Equal("UnPaid", current?.TicketPaymentState);
            Assert.Equal(Today, current?.TicketStartDate);
        }
        var source = await fixture.Repository.FindLatestRenewalSourceAsync("U1", "MONTHLY", false, default);
        Assert.Equal(1, source?.PassSn);
    }

    [Fact]
    public async Task Memory_03_08_ShouldUseBuyDate_WhenRenewalPaidAfterDepletion()
    {
        using var fixture = new Fixture();
        await fixture.Seed(Source("source", TicketValidStatus.Depleted, Today.AddDays(-5)));
        await fixture.SeedOrder("renewal", Now.AddDays(-3), Now.AddDays(-1), Now, source: 1);
        var current = await fixture.Reconcile();
        Assert.Equal("renewal", current?.TicketId);
        Assert.Equal(Today.AddDays(-3), current?.TicketStartDate);
    }

    [Fact]
    public async Task Memory_03_06_ShouldRejectMixedActivePasses()
    {
        using var fixture = new Fixture();
        var paid = Queue("paid");
        var unpaid = Queue("unpaid", state: PaymentState.UnPaid);
        paid.Activate(Today);
        unpaid.Activate(Today);
        await fixture.Seed(paid, unpaid);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Reconcile());
        Assert.Contains("多張 Active", error.Message);
    }

    [Fact]
    public async Task Memory_03_02_ShouldYieldSingleToUnpaidMonthlyAndResume()
    {
        using var fixture = new Fixture();
        var single = Queue("single", "SINGLE", paidAt: Now.AddDays(-1));
        single.Activate(Today.AddDays(-1));
        single.UseCredit(Now);
        await fixture.Seed(single, Queue("monthly", state: PaymentState.UnPaid));
        Assert.Equal("monthly", (await fixture.Reconcile())?.TicketId);
        Assert.Equal(TicketValidStatus.UnActive, single.ValidStatus);
        Assert.Equal("single", (await fixture.Reconcile(Today.AddDays(30)))?.TicketId);
        Assert.Equal(2, single.CreditsRemaining);
    }

    private static TicketPlanKind Plan(string code, string? family = null) => new()
    {
        Id = code, Name = code, FamilyCode = family ?? code,
        Type = code == "SINGLE" ? TicketPlanType.Pack : TicketPlanType.MPass,
        DefaultCredit = code == "SINGLE" ? 3 : null,
        DefaultExpireDays = code == "SINGLE" ? null : 30,
        Price = 100, IsActive = true
    };

    private static TicketPass Queue(string id, string code = "MONTHLY", string? family = null,
        int? source = null, DateTime? paidAt = null, PaymentState state = PaymentState.Paid,
        DateTime? issuedAt = null) => TicketPass.IssueQueued(
            id, "U1", "order-" + id, "item-" + id, Plan(code, family), state,
            issuedAt: issuedAt ?? paidAt ?? Now, renewedFromPassSn: source,
            paidAt: state == PaymentState.Paid ? paidAt ?? Now : null);

    private static TicketPass Source(string id, TicketValidStatus status, DateOnly end) =>
        TicketPass.Rehydrate(id, "U1", "order-" + id, "item-" + id, Plan("MONTHLY"),
            end.AddDays(-29), end, status, PaymentState.Paid,
            issuedAt: end.AddDays(-29).ToDateTime(TimeOnly.MinValue), creditsTotal: 0, creditsRemaining: 0,
            endedAt: status == TicketValidStatus.Active ? null : end.ToDateTime(TimeOnly.MinValue),
            endReason: status == TicketValidStatus.Active ? null
                : status == TicketValidStatus.Depleted ? TicketEndReason.Depleted : TicketEndReason.Expire,
            paidAt: end.AddDays(-29).ToDateTime(TimeOnly.MinValue));

    private sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider _provider = new ServiceCollection()
            .AddInfrastructureInMemory().BuildServiceProvider();
        public ITicketPassRepository Repository { get; }
        public Fixture() => Repository = _provider.GetRequiredService<ITicketPassRepository>();
        public Task Project(string id) => _provider.GetRequiredService<IStudentProfileRepository>()
            .AddAsync(StudentProfile.Rehydrate("U1", null, new CurrentTicketSnapshot { TicketId = id }), default);

        public async Task SeedOrder(string id, DateTime created, DateTime issued, DateTime? paid, int? source = null)
        {
            var order = Order.Create("order-" + id, "U1", "Student", 100, 100,
                paid.HasValue ? OrderOverallPaymentState.Paid : OrderOverallPaymentState.UnPaid,
                "ADMIN", created);
            var item = OrderItem.CreateTicketItem("item-" + id, order.Id, "MONTHLY", "Monthly", 100, 100, 100,
                UnitType.Pieces, 1, 0, null, null, null, OrderItemPaymentMethod.Cash, OrderItemPaymentState.UnPaid, created);
            if (paid.HasValue) item.MarkPaid(paid.Value);
            order.AddItem(item);
            var persisted = await _provider.GetRequiredService<IOrderRepository>().AddAsync(order, default);
            var pass = TicketPass.IssueQueued(id, "U1", order.Id, item.Id, Plan("MONTHLY"),
                paid.HasValue ? PaymentState.Paid : PaymentState.UnPaid, issued, renewedFromPassSn: source, paidAt: paid);
            await Repository.AddRangeAsync([pass], persisted, default);
        }

        public Task<IReadOnlyList<TicketPassPersistenceResult>> Seed(params TicketPass[] passes) =>
            Repository.AddRangeAsync(passes, new OrderPersistenceResult { OrderSn = 1, OrderId = passes[0].OrderId },
                CancellationToken.None);
        public Task<gym_system.Domain.Entities.Members.CurrentTicketSnapshot?> Reconcile(DateOnly? today = null) =>
            Repository.ReconcileCurrentAsync("U1", today ?? Today, Now, "ADMIN", CancellationToken.None);
        public void Dispose() => _provider.Dispose();
    }
}
