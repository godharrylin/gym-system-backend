using Dapper;
using gym_system.Api.Contracts.TicketPasses;
using gym_system.Api.Controllers;
using gym_system.Application.TicketsUseCase.Queries;
using gym_system.Domain.Entities.Orders;
using gym_system.Domain.Entities.Tickets;
using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class TicketPassDomainSqlTests
{
    [Fact]
    public async Task Order_01_02_ShouldCountOneReceivable_WhenThreeSinglePassesShareAnItem()
    {
        await using var f = new TicketSqlFixture();
        var owner = await f.AddStudent();
        // Use the SINGLE domain code without modifying a shared catalog record.
        var plan = new TicketPlanKind
        {
            Id = "SINGLE", Type = TicketPlanType.Pack, Name = f.Marker,
            Price = 300m, DefaultCredit = 1, IsActive = true
        };
        var order = await Save(f, owner, plan, f.Clock.Now(), quantity: 3);
        var rows = await Read(f, owner);
        Assert.Equal(3, rows.Length);
        Assert.Equal(3, rows.Select(r => r.PassSn).Distinct().Count());
        Assert.Equal(3, rows.Select(r => r.PassId).Distinct().Count());
        Assert.All(rows, row =>
        {
            Assert.Equal(owner, row.Owner);
            Assert.Equal(order.OrderSn, row.OrderSn);
            Assert.Equal(Assert.Single(order.Items).OrderItemSn, row.ItemSn);
            Assert.Equal(1, row.Remaining);
            Assert.Null(row.PaidAt);
        });
        var debt = await FindDebt(f, order);
        Assert.Equal(3, debt.Quantity);
        Assert.Equal(300m, debt.UnitPrice);
        Assert.Equal(900m, debt.ActualAmount);
        Assert.Equal(900m, rows[0].OrderAmount);
    }

    [Fact]
    public async Task Order_01_03_ShouldKeepOriginalAmount_WhenCatalogPriceChanges()
    {
        await using var f = new TicketSqlFixture();
        var owner = await f.AddStudent();
        var plan = await Monthly(f);
        var order = await Save(f, owner, plan, f.Clock.Now());
        using var db = f.Open();
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE dbo.ticket_plan_kind SET ticket_plan_kind_price=2100
            WHERE ticket_plan_kind_code=@Id AND ticket_plan_kind_cname=@Marker
            """, new { plan.Id, f.Marker }));
        var debt = await FindDebt(f, order);
        Assert.Equal(1960m, debt.UnitPrice);
        Assert.Equal(1960m, debt.TotalAmount);
        Assert.Equal(1960m, debt.ActualAmount);
        Assert.Equal(1960m, Assert.Single(await Read(f, owner)).OrderAmount);
    }

    [Theory]
    [InlineData(PaymentState.Paid)]
    [InlineData(PaymentState.UnPaid)]
    public async Task IssueQueued_01_04_ShouldRoundTripStateAndIndependentIssuedAt(PaymentState state)
    {
        await using var f = new TicketSqlFixture();
        var owner = await f.AddStudent();
        var bought = f.Clock.Now();
        var issued = bought.AddSeconds(3);
        await Save(f, owner, await Monthly(f), bought, state, issuedAt: issued);
        var row = Assert.Single(await Read(f, owner));
        Assert.Equal("UnActive", row.Status);
        Assert.Equal(state.ToString(), row.OrderState);
        Assert.Equal(state.ToString(), row.ItemState);
        Assert.Equal(bought, row.Created);
        Assert.Equal(issued, row.Issued);
        Assert.Equal(state == PaymentState.Paid ? bought : (DateTime?)null, row.PaidAt);
    }

    [Fact]
    public async Task TicketPass_01_14_ShouldPreserveTaipeiDates_WhenCollectedTwoDaysLater()
    {
        await using var f = new TicketSqlFixture();
        var taipei = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");
        var bought = TimeZoneInfo.ConvertTimeFromUtc(
            new DateTime(2026, 12, 28, 15, 59, 0, DateTimeKind.Utc), taipei);
        var paid = TimeZoneInfo.ConvertTimeFromUtc(
            new DateTime(2026, 12, 29, 16, 0, 7, DateTimeKind.Utc), taipei);
        Assert.Equal(new DateTime(2026, 12, 28, 23, 59, 0), bought);
        Assert.Equal(new DateTime(2026, 12, 30, 0, 0, 7), paid);
        f.Clock.Value = bought;
        var owner = await f.AddStudent();
        var order = await Save(f, owner, await Monthly(f), bought,
            activateOn: new DateOnly(2026, 12, 29));
        var before = Assert.Single(await Read(f, owner));
        Assert.Null(before.PaidAt);
        Assert.Equal("UnPaid", before.ItemState);
        Assert.Equal("Active", before.Status);
        Assert.Equal(bought, before.Created);
        Assert.Equal(bought, before.Issued);
        Assert.Equal(new DateTime(2026, 12, 29), before.Start);

        f.Clock.Value = paid;
        await Collect(f, order, paid);
        var after = Assert.Single(await Read(f, owner));
        Assert.Equal(before with { OrderState = "Paid", ItemState = "Paid", PaidAt = paid }, after);

        using var scope = f.Provider.CreateScope();
        var controller = new StudentTicketPassesController(
            scope.ServiceProvider.GetRequiredService<GetStudentTicketPassesHandler>());
        controller.ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
            {
                User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                    [new System.Security.Claims.Claim("sub", await f.Operator())], "Test"))
            }
        };
        var response = await controller.GetAsync(owner, default);
        var ok = Assert.IsType<OkObjectResult>(response.Result);
        var dto = Assert.Single(Assert.IsType<GetStudentTicketPassesResponse>(ok.Value).TicketPasses);
        Assert.Equal(before.PassId, dto.PassId);
        Assert.Equal("2026-12-29", dto.ValidStartDate);
        Assert.Equal("2026-12-30", dto.PaidAt);
        Assert.Equal("2026-12-30T00:00:07+08:00", dto.PaidAtTimestamp);
    }

    [Fact]
    public async Task TicketPass_01_15_ShouldKeepCreationOrder_WhenEarlierOrderIsPaidLast()
    {
        await using var f = new TicketSqlFixture();
        var owner = await f.AddStudent();
        var plan = await Monthly(f);
        var first = new DateTime(2026, 12, 28, 12, 0, 1, 123);
        var second = first.AddSeconds(1);
        // Insert B first so sorting only by pass_sn, date or payment time is observable.
        var b = await Save(f, owner, plan, second, PaymentState.Paid);
        var a = await Save(f, owner, plan, first);
        var reversed = await Read(f, owner, reverse: true);
        Assert.Equal(new[] { b.OrderSn, a.OrderSn }, reversed.Select(r => r.OrderSn));
        var before = await Read(f, owner);
        Assert.Equal(reversed.Reverse(), before);
        Assert.Equal(first, before[0].Created);
        Assert.Equal(second, before[1].Created);
        Assert.True(before[0].PassSn > before[1].PassSn);
        Assert.Null(before[0].PaidAt);
        Assert.Equal(second, before[1].PaidAt);

        var paid = second.AddMinutes(10);
        await Collect(f, a, paid);
        var after = await Read(f, owner);
        Assert.Equal(2, after.Length);
        Assert.Equal(before[0] with { PaidAt = paid, OrderState = "Paid", ItemState = "Paid" }, after[0]);
        Assert.Equal(before[1], after[1]);
    }

    private static async Task<TicketPlanKind> Monthly(TicketSqlFixture f)
    {
        var code = await f.AddPlan(price: 1960m);
        return await f.Transaction(async sp => await sp.GetRequiredService<ITicketPlanRepository>()
            .GetActiveByIdAsync(code, default) ?? throw new InvalidOperationException("Missing test plan"));
    }

    private static Task<OrderPersistenceResult> Save(TicketSqlFixture f, string owner,
        TicketPlanKind plan, DateTime bought, PaymentState state = PaymentState.UnPaid,
        int quantity = 1, DateTime? issuedAt = null, DateOnly? activateOn = null) =>
        f.Transaction(async sp =>
        {
            var repository = sp.GetRequiredService<ITicketPassRepository>();
            await repository.LockOwnerAsync(owner, default);
            var amount = plan.Price * quantity;
            var paid = state == PaymentState.Paid;
            var order = Order.Create(Guid.NewGuid().ToString("N"), owner, f.Marker, amount, amount,
                paid ? OrderOverallPaymentState.Paid : OrderOverallPaymentState.UnPaid, f.Marker, bought);
            var item = OrderItem.CreateTicketItem(Guid.NewGuid().ToString("N"), order.Id,
                plan.Id, plan.Name, plan.Price, amount, amount, UnitType.Pieces, quantity,
                0, null, null, null, OrderItemPaymentMethod.Cash,
                paid ? OrderItemPaymentState.Paid : OrderItemPaymentState.UnPaid, bought);
            order.AddItem(item);
            var saved = await sp.GetRequiredService<IOrderRepository>().AddAsync(order, default);
            var passes = Enumerable.Range(0, quantity).Select(_ =>
            {
                var pass = TicketPass.IssueQueued(Guid.NewGuid().ToString("N"), owner, order.Id,
                    item.Id, plan, paymentState: state, issuedAt: issuedAt ?? bought, paidAt: item.PaidAt);
                if (activateOn.HasValue) pass.Activate(activateOn.Value);
                return pass;
            }).ToArray();
            await repository.AddRangeAsync(passes, saved, default);
            return saved;
        });

    private static Task<OrderLine> FindDebt(TicketSqlFixture f, OrderPersistenceResult order) =>
        f.Transaction(async sp => Assert.Single((await LockDebt(sp, order)).Items));

    private static async Task<LockedOrder> LockDebt(IServiceProvider sp, OrderPersistenceResult order)
    {
        var repo = sp.GetRequiredService<IOrderRepository>();
        var buyer = await repo.FindBuyerAsync(order.OrderId, default);
        Assert.NotNull(buyer?.BuyerId);
        await sp.GetRequiredService<ITicketPassRepository>().LockOwnerAsync(buyer.BuyerId, default);
        var header = await repo.LockOrderAsync(order.OrderId, default);
        Assert.NotNull(header);
        Assert.Equal(buyer.BuyerId, header.BuyerId);
        Assert.Equal("UnPaid", header.PaymentState);
        var items = await repo.LockItemsAsync(header.OrderSn, default);
        var item = Assert.Single(items);
        Assert.Equal("Ticket", item.Type);
        Assert.Equal("UnPaid", item.PaymentState);
        return new LockedOrder(header, items);
    }

    private static Task Collect(TicketSqlFixture f, OrderPersistenceResult order, DateTime paid) =>
        f.Transaction(async sp =>
        {
            var debt = await LockDebt(sp, order);
            await sp.GetRequiredService<IOrderRepository>().MarkPaidAsync(debt, paid, f.Marker, default);
            return order.OrderSn;
        });

    private sealed record Row
    {
        public int OrderSn { get; init; }
        public int ItemSn { get; init; }
        public int PassSn { get; init; }
        public string PassId { get; init; } = "";
        public string Owner { get; init; } = "";
        public string OrderState { get; init; } = "";
        public string ItemState { get; init; } = "";
        public string Status { get; init; } = "";
        public decimal OrderAmount { get; init; }
        public DateTime Created { get; init; }
        public DateTime Issued { get; init; }
        public DateTime? PaidAt { get; init; }
        public DateTime? Start { get; init; }
        public DateTime? End { get; init; }
        public int? Remaining { get; init; }
    }

    private static async Task<Row[]> Read(TicketSqlFixture f, string owner, bool reverse = false)
    {
        using var db = f.Open();
        const string sql = """
            SELECT o.orders_sn AS OrderSn, i.order_items_sn AS ItemSn, p.pass_sn AS PassSn,
                p.pass_id AS PassId, p.owner_id AS Owner, o.orders_actual_amount AS OrderAmount,
                o.orders_overall_payment_state AS OrderState, i.order_items_payment_state AS ItemState,
                p.valid_status AS Status, o.orders_create_dt AS Created, p.create_dt AS Issued,
                i.order_items_paid_at AS PaidAt, p.valid_sdate AS Start, p.valid_edate AS [End],
                p.credits_remaining AS Remaining
            FROM dbo.orders o
            JOIN dbo.order_items i ON i.orders_sn=o.orders_sn
            JOIN dbo.sdt_ticket_pass p ON p.order_items_sn=i.order_items_sn AND p.orders_sn=o.orders_sn
            WHERE o.orders_buyer_id=@owner AND p.owner_id=@owner
            """;
        var sort = reverse ? " ORDER BY o.orders_create_dt DESC, p.pass_sn DESC"
                           : " ORDER BY o.orders_create_dt ASC, p.pass_sn ASC";
        return (await db.QueryAsync<Row>(sql + sort, new { owner })).ToArray();
    }
}
