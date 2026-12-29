using System.Data;
using Dapper;
using gym_system.Domain.Enums;
using gym_system.Domain.Exceptions;
using gym_system.Domain.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using gym_system.Application.MembersUseCase.Commands.RegisterMember;
using gym_system.Application.TicketsUseCase.Services;
using gym_system.Domain.Entities.Members;
using gym_system.Domain.Entities.Orders;
using gym_system.Domain.Entities.Tickets;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class TicketPurchaseIssuanceSqlTests
{
    [Fact]
    public async Task Purchase_02_02_ShouldIssueOnce_WhenBuyingAfterRegistration()
    {
        await using var f = new TicketSqlFixture();
        using var scope = f.Provider.CreateScope();
        var registration = await scope.ServiceProvider.GetRequiredService<RegisterMemberHandler>().Handle(new()
        {
            Members = [new() { Name = f.Marker, Phone = f.NewPhone() }]
        });
        var user = Assert.Single(registration.MemberIds);
        f.TrackUser(user);
        Assert.Null(registration.OrderId);
        Assert.Empty(await f.Issuance(user));
        var plan = await f.AddPlan();
        var order = await f.Buy(f.Cart(user, plan));
        var row = Assert.Single(await f.Issuance(user));
        row.Verify(user, order, plan, PaymentState.UnPaid, f.Clock.Now());
        Assert.Equal(1, row.Quantity);
        Assert.Equal(100m, row.Amount);
    }

    [Fact]
    public async Task Purchase_02_03_ShouldKeepCurrentPass_WhenAddingUnpaidMonthly()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var first = await f.AddPlan();
        var second = await f.AddPlan(price: 1960);
        var paid = await f.Buy(f.Cart(user, first, PaymentState.Paid));
        var before = Assert.Single(await f.Issuance(user));
        before.Verify(user, paid, first, PaymentState.Paid, f.Clock.Now());
        Assert.Equal("Active", before.Status);
        Assert.Equal(before.PassId, before.CurrentId);
        f.Clock.Value = f.Clock.Value.AddDays(1);
        var unpaid = await f.Buy(f.Cart(user, second));
        var after = await f.Issuance(user);
        Assert.Equal(2, after.Length);
        Assert.Equal(before, after[0]);
        var b = after[1];
        b.Verify(user, unpaid, second, PaymentState.UnPaid, f.Clock.Now());
        Assert.NotEqual(before.PassSn, b.PassSn);
        Assert.Equal("UnActive", b.Status);
        Assert.Null(b.Start);
        Assert.Null(b.End);
        Assert.Equal(1960m, b.Amount);
        Assert.Equal(before.PassId, b.CurrentId);
        Assert.Equal("Paid", b.CurrentPayment);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Purchase_02_04_ShouldActivatePaidMonthly_WhenPurchased(bool registration)
    {
        await using var f = new TicketSqlFixture();
        var plan = await f.AddPlan(days: 30);
        string user;
        string? order;
        if (registration)
        {
            using var scope = f.Provider.CreateScope();
            var result = await scope.ServiceProvider.GetRequiredService<RegisterMemberHandler>().Handle(new()
            {
                Members = [new() { Name = f.Marker, Phone = f.NewPhone() }],
                TicketPurchase = new() { TicketPlanKindId = plan, PaymentStatus = PaymentState.Paid }
            });
            user = Assert.Single(result.MemberIds);
            f.TrackUser(user);
            order = result.OrderId;
        }
        else
        {
            user = await f.AddStudent();
            order = await f.Buy(f.Cart(user, plan, PaymentState.Paid));
        }
        var row = Assert.Single(await f.Issuance(user));
        row.Verify(user, order, plan, PaymentState.Paid, f.Clock.Now());
        Assert.Equal("Active", row.Status);
        Assert.Equal(row.PassId, row.CurrentId);
        Assert.Equal(f.Clock.Now().Date, row.Start);
        Assert.Equal(f.Clock.Now().Date.AddDays(29), row.End);
        Assert.Equal(row.End, row.CurrentExpiry);
    }

    [Fact]
    public async Task Purchase_02_05_ShouldPreserveDebt_WhenBuyingAgain()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var a = await f.AddPlan(price: 1960);
        var b = await f.AddPlan(price: 2100);
        var first = await f.Buy(f.Cart(user, a));
        var original = Assert.Single(await f.Issuance(user));
        original.Verify(user, first, a, PaymentState.UnPaid, f.Clock.Now());
        f.Clock.Value = f.Clock.Value.AddSeconds(1);
        var second = await f.Buy(f.Cart(user, b));
        var rows = await f.Issuance(user);
        Assert.Equal(2, rows.Length);
        Assert.Equal(original, rows[0]);
        rows[1].Verify(user, second, b, PaymentState.UnPaid, f.Clock.Now());
        Assert.NotEqual(first, second);
        Assert.NotEqual(original.PassSn, rows[1].PassSn);
        Assert.Equal(1960m, rows[0].Amount);
        Assert.Equal(2100m, rows[1].Amount);
    }

    [Fact]
    public async Task Purchase_02_06_ShouldBindSource_WhenRenewalIsUnpaid()
    {
        var calls = new List<string>();
        await using var f = new TicketSqlFixture(services =>
            Decorate<ITicketPassRepository>(services, (sp, inner) => new Passes(inner, sp, calls: calls)));
        var user = await f.AddStudent();
        await f.Buy(f.Cart(user, await f.AddPlan(), PaymentState.Paid));
        calls.Clear();
        var original = Assert.Single(await f.Issuance(user));
        Assert.Equal("Active", original.Status);
        var renewal = await f.AddPlan(rule: "RENEWAL");
        f.Clock.Value = f.Clock.Value.AddDays(25);
        var order = await f.Buy(f.Cart(user, renewal));
        Assert.Equal(new[] { "Owner:" + user, "Source:" + user, "Insert" }, calls);
        var rows = await f.Issuance(user);
        Assert.Equal(2, rows.Length);
        Assert.Equal(original, rows[0]);
        rows[1].Verify(user, order, renewal, PaymentState.UnPaid, f.Clock.Now());
        Assert.Equal(original.PassSn, rows[1].Source);
        Assert.Equal("UnActive", rows[1].Status);
        Assert.Equal(original.PassId, rows[1].CurrentId);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task Purchase_02_07_ShouldIssueDistinctSingles_WhenUnpaid(int quantity)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        using var db = f.Open();
        var price = await db.QuerySingleAsync<decimal>(
            "SELECT ticket_plan_kind_price FROM dbo.ticket_plan_kind WHERE ticket_plan_kind_code='SINGLE'");
        var order = await f.Buy(f.Cart(user, "SINGLE", quantity: quantity));
        var rows = await f.Issuance(user);
        Assert.Equal(quantity, rows.Length);
        Assert.Single(rows.Select(x => x.ItemSn).Distinct());
        Assert.All(rows, row =>
        {
            row.Verify(user, order, "SINGLE", PaymentState.UnPaid, f.Clock.Now());
            Assert.Equal(quantity, row.Quantity);
            Assert.Equal(quantity * price, row.Amount);
            Assert.Contains(row.Status, new[] { "Active", "UnActive" });
        });
        Assert.Equal(quantity, rows.Select(x => x.PassId).Distinct().Count());
        Assert.Equal(quantity, rows.Select(x => x.PassSn).Distinct().Count());
        Assert.Equal(rows.Select(x => x.PassSn).Order(), rows.Select(x => x.PassSn));
        // Phase 03 will require a winner. Here only check exclusivity and consistency if activated.
        var active = rows.SingleOrDefault(x => x.Status == "Active");
        Assert.Equal(active?.PassId, rows[0].CurrentId);
        if (active is not null) Assert.Equal(rows[0].PassSn, active.PassSn);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 6)]
    [InlineData(false, 2)]
    public async Task Purchase_02_08_ShouldRejectWithoutWrites_WhenQuantityInvalid(bool single, int quantity)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = single ? "SINGLE" : await f.AddPlan();
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Buy(f.Cart(user, plan, quantity: quantity)));
        await AssertClean(f, user);
    }

    [Theory]
    [InlineData("NEW_ONLY", PaymentState.Paid)]
    [InlineData("NEW_ONLY", PaymentState.UnPaid)]
    [InlineData("RENEWAL", PaymentState.Paid)]
    [InlineData("RENEWAL", PaymentState.UnPaid)]
    public async Task Purchase_02_09_ShouldRejectWithoutWrites_WhenIneligible(string rule, PaymentState state)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent(f.Clock.Now().AddDays(-40));
        var plan = await f.AddPlan(rule: rule);
        var failure = await Assert.ThrowsAsync<TicketPurchaseRejectedException>(() => f.Buy(f.Cart(user, plan, state)));
        Assert.Equal("TICKET_PLAN_NOT_AVAILABLE", failure.Code);
        await AssertClean(f, user);
    }

    public enum FailurePoint { AfterItem, BeforeThirdPass, AfterReconcile }

    [Theory]
    [InlineData(FailurePoint.AfterItem, PaymentState.UnPaid)]
    [InlineData(FailurePoint.BeforeThirdPass, PaymentState.UnPaid)]
    [InlineData(FailurePoint.AfterReconcile, PaymentState.UnPaid)]
    [InlineData(FailurePoint.AfterItem, PaymentState.Paid)]
    [InlineData(FailurePoint.BeforeThirdPass, PaymentState.Paid)]
    [InlineData(FailurePoint.AfterReconcile, PaymentState.Paid)]
    public async Task Purchase_02_10_ShouldRollbackAllWrites_WhenInterrupted(FailurePoint point, PaymentState state)
    {
        var probe = new FailureProbe(point);
        await using var f = new TicketSqlFixture(services =>
        {
            Decorate<IOrderRepository>(services, (sp, inner) => new Orders(inner, sp, probe));
            Decorate<ITicketPassRepository>(services, (sp, inner) => new Passes(inner, sp, probe));
            Decorate<ICurrentTicketService>(services, (sp, inner) => new Current(inner, sp, probe));
        });
        var user = await f.AddStudent();
        using var observer = f.Open();
        await Assert.ThrowsAsync<InjectedFailure>(() => f.Buy(f.Cart(user, "SINGLE", state, 3)));
        Assert.NotSame(observer, probe.Connection);
        Assert.Equal(point switch { FailurePoint.AfterItem => 0, FailurePoint.BeforeThirdPass => 2, _ => 3 },
            probe.PassIds.Length);
        Assert.Equal(0, await observer.ExecuteScalarAsync<int>("""
            SELECT (SELECT COUNT(*) FROM dbo.orders WHERE orders_sn=@OrderSn)
                 + (SELECT COUNT(*) FROM dbo.order_items WHERE order_items_sn=@ItemSn OR orders_sn=@OrderSn)
                 + (SELECT COUNT(*) FROM dbo.sdt_ticket_pass WHERE pass_sn IN @PassIds OR orders_sn=@OrderSn)
            """, new { probe.OrderSn, probe.ItemSn, probe.PassIds }));
        await AssertClean(f, user);
    }

    private static async Task AssertClean(TicketSqlFixture f, string user)
    {
        using var db = f.Open();
        Assert.Equal(0, await db.QuerySingleAsync<int>("""
            SELECT (SELECT COUNT(*) FROM dbo.orders WHERE orders_buyer_id=@user)
                 + (SELECT COUNT(*) FROM dbo.order_items i JOIN dbo.orders o ON o.orders_sn=i.orders_sn
                    WHERE o.orders_buyer_id=@user)
                 + (SELECT COUNT(*) FROM dbo.sdt_ticket_pass WHERE owner_id=@user)
            """, new { user }));
        Assert.Equal(1, await db.QuerySingleAsync<int>("""
            SELECT COUNT(*) FROM dbo.sdt_profile WHERE usr_id=@user AND sdt_cur_ticket_id IS NULL
              AND sdt_cur_ticket_valid_state IS NULL AND sdt_cur_ticket_payment_state IS NULL
              AND sdt_cur_ticket_expire_dt IS NULL AND sdt_cur_ticket_up_dt IS NULL
            """, new { user }));
    }

    private static void Decorate<T>(IServiceCollection services, Func<IServiceProvider, T, T> wrap) where T : class
    {
        var original = services.Last(x => x.ServiceType == typeof(T)).ImplementationType!;
        services.AddScoped<T>(sp => wrap(sp, (T)ActivatorUtilities.CreateInstance(sp, original)));
    }

    private sealed class InjectedFailure : Exception;

    private sealed class FailureProbe(FailurePoint point)
    {
        public FailurePoint Point => point;
        public IDbConnection? Connection { get; private set; }
        private IDbTransaction? transaction;
        public int OrderSn { get; private set; }
        public int ItemSn { get; private set; }
        public int[] PassIds { get; private set; } = [];

        public void Record(IServiceProvider sp, OrderPersistenceResult order)
        {
            transaction = TicketSqlFixture.ActiveTransaction(sp);
            Connection = transaction.Connection;
            OrderSn = order.OrderSn;
            ItemSn = Assert.Single(order.Items).OrderItemSn;
        }

        public async Task Interrupt(IServiceProvider sp)
        {
            var tx = TicketSqlFixture.ActiveTransaction(sp);
            Assert.Same(transaction, tx);
            var db = tx.Connection!;
            var keys = new { OrderSn, ItemSn };
            Assert.Equal(1, await db.QuerySingleAsync<int>("""
                SELECT COUNT(*) FROM dbo.orders o JOIN dbo.order_items i ON o.orders_sn=i.orders_sn
                WHERE o.orders_sn=@OrderSn AND i.order_items_sn=@ItemSn
                """, keys, tx));
            PassIds = (await db.QueryAsync<int>("""
                SELECT pass_sn FROM dbo.sdt_ticket_pass
                WHERE orders_sn=@OrderSn AND order_items_sn=@ItemSn ORDER BY pass_sn
                """, keys, tx)).ToArray();
            throw new InjectedFailure();
        }
    }

    private sealed class Orders(IOrderRepository inner, IServiceProvider sp, FailureProbe probe) : IOrderRepository
    {
        public async Task<OrderPersistenceResult> AddAsync(Order order, CancellationToken ct)
        {
            var result = await inner.AddAsync(order, ct);
            probe.Record(sp, result);
            if (probe.Point == FailurePoint.AfterItem) await probe.Interrupt(sp);
            return result;
        }

        public Task<OrderBuyer?> FindBuyerAsync(string orderId, CancellationToken ct) =>
            inner.FindBuyerAsync(orderId, ct);
        public Task<OrderHeader?> LockOrderAsync(string orderId, CancellationToken ct) =>
            inner.LockOrderAsync(orderId, ct);
        public Task<IReadOnlyList<OrderLine>> LockItemsAsync(int orderSn, CancellationToken ct) =>
            inner.LockItemsAsync(orderSn, ct);
        public Task<IReadOnlyList<OrderPass>> ReadPassesAsync(int orderSn, CancellationToken ct) =>
            inner.ReadPassesAsync(orderSn, ct);
        public Task MarkPaidAsync(LockedOrder order, DateTime paidAt, string operatorId, CancellationToken ct) =>
            inner.MarkPaidAsync(order, paidAt, operatorId, ct);
    }

    private sealed class Passes(ITicketPassRepository inner, IServiceProvider sp,
        FailureProbe? probe = null, List<string>? calls = null) : ITicketPassRepository
    {
        public async Task<IReadOnlyList<TicketPassPersistenceResult>> AddRangeAsync(
            IReadOnlyList<TicketPass> passes, OrderPersistenceResult order, CancellationToken ct)
        {
            calls?.Add("Insert");
            if (probe?.Point == FailurePoint.BeforeThirdPass)
            {
                Assert.Equal(3, passes.Count);
                var written = await inner.AddRangeAsync(passes.Take(2).ToArray(), order, ct);
                Assert.Equal(2, written.Count);
                await probe.Interrupt(sp);
            }
            return await inner.AddRangeAsync(passes, order, ct);
        }

        public async Task LockOwnerAsync(string owner, CancellationToken ct)
        {
            await inner.LockOwnerAsync(owner, ct);
            calls?.Add("Owner:" + owner);
        }

        public async Task<RenewalSourcePass?> FindLatestRenewalSourceAsync(string owner, string family, bool acquireLock, CancellationToken ct)
        {
            var source = await inner.FindLatestRenewalSourceAsync(owner, family, acquireLock, ct);
            if (acquireLock) calls?.Add("Source:" + owner);
            return source;
        }
        public Task<bool> HasQueuedPassAsync(string owner, CancellationToken ct) => inner.HasQueuedPassAsync(owner, ct);
        public Task<CancelledTicketPassResult?> CancelQueuedRenewalAsync(string id, DateTime at, string op, CancellationToken ct) =>
            inner.CancelQueuedRenewalAsync(id, at, op, ct);
        public Task<CurrentTicketSnapshot?> ReconcileCurrentAsync(string owner, DateOnly today, DateTime at, string op, CancellationToken ct) =>
            inner.ReconcileCurrentAsync(owner, today, at, op, ct);
    }

    private sealed class Current(ICurrentTicketService inner, IServiceProvider sp, FailureProbe probe) : ICurrentTicketService
    {
        public async Task<CurrentTicketSnapshot?> ReconcileAsync(string user, DateTime at, string op, CancellationToken ct)
        {
            var snapshot = await inner.ReconcileAsync(user, at, op, ct);
            if (probe.Point == FailurePoint.AfterReconcile) await probe.Interrupt(sp);
            return snapshot;
        }
    }
}
