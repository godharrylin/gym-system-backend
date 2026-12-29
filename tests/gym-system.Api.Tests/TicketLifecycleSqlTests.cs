using Dapper;
using gym_system.Application.TicketsUseCase.Services;
using gym_system.Domain.Entities.Members;
using gym_system.Domain.Enums;
using gym_system.Domain.Exceptions;
using gym_system.Domain.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class TicketLifecycleSqlTests
{
    private static readonly DateTime Dec = new(2026, 12, 1);

    private static Task<CurrentTicketSnapshot?> Reconcile(TicketSqlFixture f, string user) =>
        f.Transaction(sp => sp.GetRequiredService<ICurrentTicketService>().ReconcileAsync(user, f.Clock.Now(), f.Marker));

    private static async Task CheckCurrent(TicketSqlFixture f, string user, string id, string payment)
    {
        var rows = await f.Issuance(user);
        var active = Assert.Single(rows, x => x.Status == "Active");
        Assert.Equal(id, active.PassId);
        Assert.Equal(id, active.CurrentId);
        Assert.Equal("Active", active.CurrentStatus);
        Assert.Equal(payment, active.CurrentPayment);
        Assert.Equal(payment, active.ItemState);
        Assert.Equal(active.End, active.CurrentExpiry);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lifecycle_03_01_ShouldUseFullCreationTimeThenPassSn_WhenPaymentOrderReverses(bool collect)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan(type: "PACK");
        var first = Dec.AddDays(9).AddHours(10).AddSeconds(1).AddMilliseconds(123);
        var later = first.AddSeconds(1);
        // Insert B,C,A. B and C tie on creation time but C is issued and paid first.
        var b = await f.SeedPass(user, plan, orderCreatedAt: later, issuedAt: later.AddMinutes(1), paidAt: Dec.AddDays(15));
        var c = await f.SeedPass(user, plan, orderCreatedAt: later, issuedAt: later, paidAt: Dec.AddDays(14));
        var a = await f.SeedPass(user, plan, orderCreatedAt: first, issuedAt: later.AddMinutes(2), paymentState: PaymentState.UnPaid);
        Assert.True(b.Sn < c.Sn && c.Sn < a.Sn);
        f.Clock.Value = Dec.AddDays(29);
        if (collect) await f.Collect(a, f.Clock.Now());
        var expected = new[] { a, b, c };
        foreach (var pass in expected)
        {
            Assert.Equal(pass.Id, (await Reconcile(f, user))?.TicketId);
            await CheckCurrent(f, user, pass.Id, pass == a && !collect ? "UnPaid" : "Paid");
            if (pass != c) await Exhaust(f, pass);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lifecycle_03_01_ShouldKeepDecemberQueue_WhenFirstOrderIsCollectedLast(bool collect)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var code = await f.AddPlan();
        f.Clock.Value = Dec.AddDays(14);
        await f.SeedPass(user, code, "Active", Dec, Dec.AddDays(29));
        var b = await f.SeedPass(user, code, orderCreatedAt: Dec.AddDays(9), paymentState: PaymentState.UnPaid);
        var c = await f.SeedPass(user, code, orderCreatedAt: Dec.AddDays(14));
        await Reconcile(f, user);
        Assert.Equal("UnActive", (await f.Pass(b.Sn)).Status);
        f.Clock.Value = Dec.AddDays(29);
        if (collect) await f.Collect(b, f.Clock.Now());
        f.Clock.Value = Dec.AddDays(30);
        Assert.Equal(b.Id, (await Reconcile(f, user))?.TicketId);
        Assert.Equal("UnActive", (await f.Pass(c.Sn)).Status);
    }

    [Fact]
    public async Task Lifecycle_03_01_ShouldPreserveActiveDatesAndQueueAfterCollection()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan(type: "PACK", days: 30);
        f.Clock.Value = Dec.AddDays(14);
        var b = await f.SeedPass(user, plan, orderCreatedAt: Dec.AddDays(9), paymentState: PaymentState.UnPaid);
        var c = await f.SeedPass(user, plan, orderCreatedAt: f.Clock.Now());
        Assert.Equal(b.Id, (await Reconcile(f, user))?.TicketId);
        await CheckCurrent(f, user, b.Id, "UnPaid");
        var before = await f.Pass(b.Sn);
        Assert.NotNull(before.Start);
        Assert.NotNull(before.End);
        f.Clock.Value = Dec.AddDays(29);
        await f.Collect(b, f.Clock.Now());
        Assert.Equal(b.Id, (await Reconcile(f, user))?.TicketId);
        await CheckCurrent(f, user, b.Id, "Paid");
        var after = await f.Pass(b.Sn);
        Assert.Equal(before.Start, after.Start);
        Assert.Equal(before.End, after.End);
        Assert.Equal(before.Remaining, after.Remaining);
        Assert.Equal("UnActive", (await f.Pass(c.Sn)).Status);
        await Exhaust(f, b);
        Assert.Equal(c.Id, (await Reconcile(f, user))?.TicketId);
    }

    [Fact]
    public async Task Lifecycle_03_06_ShouldRejectMixedActivePasses()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var today = f.Clock.Now().Date;
        await f.SeedPass(user, plan, "Active", today, today.AddDays(29));
        await f.SeedPass(user, plan, "Active", today, today.AddDays(29), paymentState: PaymentState.UnPaid);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Reconcile(f, user));
        Assert.Contains("多張 Active", error.Message);
        Assert.All(await f.Issuance(user), row => Assert.Null(row.CurrentId));
    }

    [Fact]
    public async Task Lifecycle_03_02_ShouldYieldSingleToUnpaidMonthlyAndResume()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var single = await f.SeedPass(user, "SINGLE", "Active", f.Clock.Now().Date, remaining: 1);
        var monthly = await f.SeedPass(user, await f.AddPlan(days: 30), paymentState: PaymentState.UnPaid);
        Assert.Equal(monthly.Id, (await Reconcile(f, user))?.TicketId);
        await CheckCurrent(f, user, monthly.Id, "UnPaid");
        Assert.Equal("UnActive", (await f.Pass(single.Sn)).Status);
        f.Clock.Value = f.Clock.Now().AddDays(30);
        Assert.Equal(single.Id, (await Reconcile(f, user))?.TicketId);
        Assert.Equal(1, (await f.Pass(single.Sn)).Remaining);
        await CheckCurrent(f, user, single.Id, "Paid");
    }

    [Theory]
    [InlineData(0, PaymentState.UnPaid)]
    [InlineData(1, PaymentState.UnPaid)]
    [InlineData(2, PaymentState.UnPaid)]
    [InlineData(3, PaymentState.UnPaid)]
    [InlineData(0, PaymentState.Paid)]
    [InlineData(1, PaymentState.Paid)]
    [InlineData(2, PaymentState.Paid)]
    [InlineData(3, PaymentState.Paid)]
    public async Task Lifecycle_03_02_ShouldChooseHighestPriority_WhenEarlierOrdersRankLower(int rank, PaymentState preferred)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var today = f.Clock.Now().Date;
        var other = await f.SeedPass(user, plan, "Expire", today.AddDays(-31), today.AddDays(-2), reason: "Expire");
        var current = await f.SeedPass(user, plan, "Active", today.AddDays(-30), today.AddDays(-1));
        // Each row omits the higher-priority candidates of the previous row.
        SqlPassState? winner = null;
        for (var i = 3; i >= rank; i--)
        {
            var state = i == rank ? preferred : preferred == PaymentState.UnPaid ? PaymentState.Paid : PaymentState.UnPaid;
            winner = await f.SeedPass(user, i == 3 ? "SINGLE" : plan,
                source: i switch { 0 => current.Sn, 1 => other.Sn, _ => null },
                orderCreatedAt: today.AddDays(-i - 2), paymentState: state);
        }
        Assert.Equal(winner!.Id, (await Reconcile(f, user))?.TicketId);
        await CheckCurrent(f, user, winner.Id, preferred.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lifecycle_03_02_ShouldRankSourcesByLatestStartThenHighestSn(bool forUpdate)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var start = f.Clock.Now().Date.AddDays(-31);
        await f.SeedPass(user, plan, "Expire", start, start.AddDays(29),
            orderCreatedAt: start.AddDays(-1), reason: "Expire");
        var expected = await f.SeedPass(user, plan, "Expire", start, start.AddDays(29),
            orderCreatedAt: start.AddDays(-2), reason: "Expire", paymentState: PaymentState.UnPaid);
        await f.SeedPass(user, plan, "Expire", start.AddDays(-30), start.AddDays(-1),
            orderCreatedAt: start.AddDays(-30), reason: "Expire");
        var source = await f.Transaction(sp => sp.GetRequiredService<ITicketPassRepository>()
            .FindLatestRenewalSourceAsync(user, "MONTHLY", forUpdate, default));
        Assert.Equal(expected.Sn, source?.PassSn);
    }

    [Theory]
    [InlineData(null, "Paid")]
    [InlineData("Cancel", "Paid")]
    [InlineData("PartialPaid", "Paid")]
    [InlineData("UnPaid", "Paid")]
    [InlineData("Paid", "UnPaid")]
    [InlineData("Paid", "Cancel")]
    [InlineData("Cancel", "Cancel")]
    public async Task Lifecycle_03_02_ShouldExcludeInvalidPaymentPairs_WhenSelectingPassOrSource(
        string? header, string item)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var code = await f.AddPlan();
        var bad = await f.SeedPass(user, code);
        using var db = f.Open();
        var keys = new { bad.OrderSn, bad.ItemSn, bad.Sn, header, item, today = f.Clock.Now().Date };
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE dbo.orders SET orders_overall_payment_state=@header WHERE orders_sn=@OrderSn
            """, keys));
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE dbo.order_items SET order_items_payment_state=@item,
              order_items_paid_at=CASE WHEN @item='Paid' THEN order_items_paid_at END WHERE order_items_sn=@ItemSn
            """, keys));
        var queued = await f.Transaction(sp => sp.GetRequiredService<ITicketPassRepository>().HasQueuedPassAsync(user, default));
        var selected = await Reconcile(f, user);
        var after = await f.Pass(bad.Sn);
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE dbo.sdt_ticket_pass SET valid_status='Active',valid_sdate=@today,valid_edate=DATEADD(day,29,@today)
            WHERE pass_sn=@Sn
            """, keys));
        var source = await f.Transaction(sp => sp.GetRequiredService<ITicketPassRepository>()
            .FindLatestRenewalSourceAsync(user, "MONTHLY", false, default));
        var active = await Reconcile(f, user);
        Assert.Null(source);
        Assert.False(queued);
        Assert.Null(selected);
        Assert.Equal("UnActive", after.Status);
        Assert.Null(active);
        Assert.Null(Assert.Single(await f.Issuance(user)).CurrentId);
    }

    [Theory]
    [InlineData(20, 86399, PaymentState.Paid)]
    [InlineData(20, 86399, PaymentState.UnPaid)]
    [InlineData(31, 86399, PaymentState.UnPaid)]
    [InlineData(32, 0, PaymentState.UnPaid)]
    public Task Renewal_03_03_ShouldStartOnJanuaryFirst_WhenSourceExpiresOnDecemberLast(
        int day, int seconds, PaymentState state) =>
        CheckRenewal(false, 31, day, seconds, 32, state);

    [Theory]
    [InlineData(33, 86399, PaymentState.Paid)]
    [InlineData(33, 86399, PaymentState.UnPaid)]
    [InlineData(34, 0, PaymentState.UnPaid)]
    [InlineData(34, 86399, PaymentState.UnPaid)]
    public Task Renewal_03_04_ShouldUseTaipeiOrderDate_WhenBuyingInGracePeriod(
        int day, int seconds, PaymentState state) =>
        CheckRenewal(false, 31, day, seconds, day, state);

    [Theory]
    [InlineData(20, 86399, PaymentState.UnPaid)]
    [InlineData(24, 86399, PaymentState.Paid)]
    [InlineData(25, 0, PaymentState.UnPaid)]
    public Task Renewal_03_05_ShouldStartOnDepletionDay_WhenOrderedBeforeDepletion(
        int day, int seconds, PaymentState state) =>
        CheckRenewal(true, 25, day, seconds, 25, state);

    [Theory]
    [InlineData(26, 86399, PaymentState.Paid)]
    [InlineData(26, 86399, PaymentState.UnPaid)]
    [InlineData(27, 0, PaymentState.UnPaid)]
    [InlineData(27, 86399, PaymentState.UnPaid)]
    public Task Renewal_03_08_ShouldNotBackdateOrWaitForPayment_WhenOrderedAfterDepletion(
        int day, int seconds, PaymentState state) =>
        CheckRenewal(true, 25, day, seconds, day, state);

    // Day numbers continue into January (32 = Jan 1). The SQL values are already Taiwan local time.
    [Fact]
    public Task Payment_03_03_ShouldKeepJanuaryFirstAfterCollection() =>
        CheckRenewal(false, 31, 20, 86399, 32, PaymentState.UnPaid, true);

    [Fact]
    public Task Payment_03_04_ShouldKeepGraceDateAfterCollection() =>
        CheckRenewal(false, 31, 34, 0, 34, PaymentState.UnPaid, true);

    [Fact]
    public Task Payment_03_08_ShouldKeepOrderDateAfterCollection() =>
        CheckRenewal(true, 25, 27, 0, 27, PaymentState.UnPaid, true);

    [Fact]
    public async Task Payment_03_01_ShouldPreserveQueueBeforeNextReconcile()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan(type: "PACK");
        var later = Dec.AddDays(9).AddHours(12);
        var c = await f.SeedPass(user, plan, orderCreatedAt: later);
        var d = await f.SeedPass(user, plan, orderCreatedAt: later);
        var b = await f.SeedPass(user, plan, orderCreatedAt: later.AddSeconds(-1), paymentState: PaymentState.UnPaid);
        f.Clock.Value = Dec.AddDays(29);
        await f.CollectOriginal(user, await f.OrderId(b));
        foreach (var pass in new[] { b, c, d })
        {
            Assert.Equal(pass.Id, (await Reconcile(f, user))?.TicketId);
            await CheckCurrent(f, user, pass.Id, "Paid");
            if (pass != d) await Exhaust(f, pass);
        }
    }

    private static async Task CheckRenewal(bool depleted, int endDay, int orderDay, int seconds,
        int startDay, PaymentState state, bool useHandler = false)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan(type: "PACK", days: 30);
        var end = Dec.AddDays(endDay - 1);
        var ordered = Dec.AddDays(orderDay - 1).AddSeconds(seconds);
        var expected = Dec.AddDays(startDay - 1);
        var source = await f.SeedPass(user, plan, depleted ? "Depleted" : "Expire",
            end.AddDays(-29), depleted ? end.AddDays(5) : end, orderCreatedAt: end.AddDays(-29),
            endedAt: depleted ? end.AddHours(12) : end, reason: depleted ? "Depleted" : "Expire", remaining: 0);
        var child = await f.SeedPass(user, plan, source: source.Sn, orderCreatedAt: ordered, paymentState: state);
        f.Clock.Value = ordered > expected.AddHours(12) ? ordered : expected.AddHours(12);
        Assert.Equal(child.Id, (await Reconcile(f, user))?.TicketId);
        var first = await f.Pass(child.Sn);
        Assert.Equal(expected, first.Start);
        Assert.Equal(expected.AddDays(29), first.End);
        Assert.Equal(10, first.Remaining);
        await CheckCurrent(f, user, child.Id, state.ToString());
        using var db = f.Open();
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE dbo.sdt_ticket_pass SET credits_remaining=7 WHERE pass_sn=@Sn AND valid_status='Active'
            """, new { child.Sn }));
        f.Clock.Value = depleted ? Dec.AddDays(29) : expected.AddDays(3);
        if (state == PaymentState.UnPaid)
        {
            Assert.Null(first.PaidAt);
            if (useHandler)
            {
                await f.CollectOriginal(user, await f.OrderId(child));
                await CheckCurrent(f, user, child.Id, "Paid");
                var immediate = await f.Pass(child.Sn);
                Assert.Equal(7, immediate.Remaining);
                Assert.Equal(expected, immediate.Start);
                Assert.Equal(source.Sn, immediate.Source);
            }
            else await f.Collect(child, f.Clock.Now());
        }
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(child.Id, (await Reconcile(f, user))?.TicketId);
            var saved = await f.Pass(child.Sn);
            Assert.Equal(first.Start, saved.Start);
            Assert.Equal(first.End, saved.End);
            Assert.Equal(7, saved.Remaining);
            Assert.Equal(source.Sn, saved.Source);
            Assert.Equal(state == PaymentState.UnPaid ? f.Clock.Now() : ordered, saved.PaidAt);
            await CheckCurrent(f, user, child.Id, "Paid");
        }
    }

    [Fact]
    public async Task Lifecycle_03_06_ShouldKeepActiveThenSwitchOnce_WhenUnpaidWaits()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var today = f.Clock.Now().Date;
        var a = await f.SeedPass(user, plan, "Active", today.AddDays(-29), today);
        var b = await f.SeedPass(user, plan, paymentState: PaymentState.UnPaid);
        Assert.Equal(a.Id, (await Reconcile(f, user))?.TicketId);
        Assert.Equal("UnActive", (await f.Pass(b.Sn)).Status);
        f.Clock.Value = f.Clock.Now().AddDays(1);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(b.Id, (await Reconcile(f, user))?.TicketId);
            await CheckCurrent(f, user, b.Id, "UnPaid");
            Assert.Equal("Expire", (await f.Pass(a.Sn)).Status);
            Assert.Equal(today.AddDays(1), (await f.Pass(b.Sn)).Start);
            f.Clock.Value = f.Clock.Now().AddDays(1);
        }
    }

    [Fact]
    public async Task Lifecycle_03_07_ShouldSelectLaterUnpaidRenewal_WhenFirstIsNotDue()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var code = await f.AddPlan();
        var today = f.Clock.Now().Date;
        var first = await f.SeedPass(user, code, "Expire", today.AddDays(-29), today, reason: "Expire");
        var second = await f.SeedPass(user, code, "Expire", today.AddDays(-30), today.AddDays(-1), reason: "Expire");
        var future = await f.SeedPass(user, code, source: first.Sn, orderCreatedAt: today.AddDays(-3));
        var ready = await f.SeedPass(user, code, source: second.Sn, orderCreatedAt: today.AddDays(-2),
            paymentState: PaymentState.UnPaid);
        Assert.Equal(ready.Id, (await Reconcile(f, user))?.TicketId);
        Assert.Equal("UnActive", (await f.Pass(future.Sn)).Status);
        Assert.Null((await f.Pass(future.Sn)).Start);
        await CheckCurrent(f, user, ready.Id, "UnPaid");
    }

    private static async Task Exhaust(TicketSqlFixture f, SqlPassState pass)
    {
        using var db = f.Open();
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE dbo.sdt_ticket_pass SET credits_remaining=0,ended_at=@now
            WHERE pass_sn=@Sn AND valid_status='Active'
            """, new { pass.Sn, now = f.Clock.Now() }));
    }

    [Theory]
    [InlineData(false, 20, 32, 35)]
    [InlineData(false, 34, 34, 36)]
    [InlineData(true, 20, 25, 30)]
    [InlineData(true, 27, 27, 30)]
    public async Task Renewal_03_08_ShouldUseOrderDate_WhenCollectedBeforeFirstReconcile(
        bool depleted, int orderDay, int startDay, int paymentDay)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var code = await f.AddPlan(type: "PACK");
        var end = Dec.AddDays(depleted ? 24 : 30);
        var source = await f.SeedPass(user, code, depleted ? "Depleted" : "Expire", end.AddDays(-29), end,
            endedAt: end, reason: depleted ? "Depleted" : "Expire", remaining: 0, orderCreatedAt: end.AddDays(-29));
        var child = await f.SeedPass(user, code, source: source.Sn, paymentState: PaymentState.UnPaid,
            orderCreatedAt: Dec.AddDays(orderDay).AddSeconds(-1));
        f.Clock.Value = Dec.AddDays(paymentDay - 1);
        await f.Collect(child, f.Clock.Now());
        Assert.Equal(child.Id, (await Reconcile(f, user))?.TicketId);
        Assert.Equal(Dec.AddDays(startDay - 1), (await f.Pass(child.Sn)).Start);
    }

    [Theory]
    [InlineData(PaymentState.Paid, PaymentState.Paid)]
    [InlineData(PaymentState.Paid, PaymentState.UnPaid)]
    [InlineData(PaymentState.UnPaid, PaymentState.Paid)]
    [InlineData(PaymentState.UnPaid, PaymentState.UnPaid)]
    public async Task Purchase_02_06_ShouldBindActualSource_WhenPaymentStatesVary(
        PaymentState sourceState, PaymentState renewalState)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        await f.Buy(f.Cart(user, plan, sourceState));
        var source = Assert.Single(await f.Issuance(user));
        await CheckCurrent(f, user, source.PassId!, sourceState.ToString());
        f.Clock.Value = f.Clock.Now().AddDays(25);
        var renewal = await f.AddPlan(rule: "RENEWAL");
        var order = await f.Buy(f.Cart(user, renewal, renewalState));
        var rows = await f.Issuance(user);
        Assert.Equal(2, rows.Length);
        Assert.Equal(source, rows[0]);
        rows[1].Verify(user, order, renewal, renewalState, f.Clock.Now());
        Assert.Equal(source.PassSn, rows[1].Source);
        Assert.Equal("UnActive", rows[1].Status);
        var error = await Assert.ThrowsAsync<TicketPurchaseRejectedException>(() => f.Buy(f.Cart(user, renewal)));
        Assert.Equal("RENEWAL_SOURCE_ALREADY_USED", error.Code);
        Assert.Equal(rows, await f.Issuance(user));
    }

    [Fact]
    public async Task Purchase_02_06_ShouldRejectRenewal_WhenUnpaidMonthlyIsQueued()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        await f.Buy(f.Cart(user, await f.AddPlan(), PaymentState.Paid));
        await f.Buy(f.Cart(user, await f.AddPlan()));
        var before = await f.Issuance(user);
        Assert.Equal(2, before.Length);
        var renewal = await f.AddPlan(rule: "RENEWAL");
        var error = await Assert.ThrowsAsync<TicketPurchaseRejectedException>(() => f.Buy(f.Cart(user, renewal)));
        Assert.Equal("RENEWAL_QUEUE_CONFLICT", error.Code);
        Assert.Equal(before, await f.Issuance(user));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task Purchase_02_07_ShouldAdvanceOneSingleAtATime_WhenUnpaid(int quantity)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        await f.Buy(f.Cart(user, "SINGLE", quantity: quantity));
        var rows = await f.Issuance(user);
        Assert.Equal(quantity, rows.Length);
        foreach (var row in rows.OrderBy(x => x.PassSn))
        {
            await CheckCurrent(f, user, row.PassId!, "UnPaid");
            var pass = await f.Pass(row.PassSn!.Value);
            Assert.Null(pass.PaidAt);
            await Exhaust(f, pass);
            await Reconcile(f, user);
            Assert.Equal("Depleted", (await f.Pass(pass.Sn)).Status);
        }
        Assert.All(await f.Issuance(user), x =>
        {
            Assert.Equal("Depleted", x.Status);
            Assert.Null(x.CurrentId);
            Assert.Null(x.CurrentPayment);
        });
    }
}
