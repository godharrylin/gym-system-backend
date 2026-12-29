using Dapper;
using gym_system.Application.MembersUseCase.Commands.RegisterMember;
using gym_system.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class PaymentSqlTests
{
    [Fact]
    public async Task Payment_02_06_ShouldKeepQueuedRenewalSource()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        await f.Buy(f.Cart(user, await f.AddPlan(), PaymentState.Paid));
        var source = Assert.Single(await f.Issuance(user));
        f.Clock.Value = f.Clock.Now().AddDays(25);
        var order = await f.Buy(f.Cart(user, await f.AddPlan(rule: "RENEWAL")));
        var renewal = Assert.Single(await f.Issuance(user), x => x.OrderId == order);
        Assert.Equal(source.PassSn, renewal.Source);
        Assert.Equal("UnActive", renewal.Status);
        Assert.Equal(source.PassId, renewal.CurrentId);
        f.Clock.Value = f.Clock.Now().AddHours(1);
        await f.CollectOriginal(user, order);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Payment_02_13_ShouldSettleOnlyOnceWithoutReplacingUsedPass(bool registration)
    {
        await using var f = new TicketSqlFixture();
        var plan = await f.AddPlan(type: "PACK");
        string user;
        if (registration)
        {
            using var scope = f.Provider.CreateScope();
            var result = await scope.ServiceProvider.GetRequiredService<RegisterMemberHandler>().Handle(new()
            {
                Members = [new() { Name = f.Marker, Phone = f.NewPhone() }],
                TicketPurchase = new() { TicketPlanKindId = plan, PaymentStatus = PaymentState.UnPaid }
            });
            user = Assert.Single(result.MemberIds);
            f.TrackUser(user);
        }
        else
        {
            user = await f.AddStudent();
            await f.Buy(f.Cart(user, plan));
        }
        var row = Assert.Single(await f.Issuance(user));
        using var db = f.Open();
        var usage = await db.QuerySingleAsync<int>("""
            INSERT dbo.sdt_ticket_usage_log(pass_id,usage_dt,usage_type,deducted_credits,operator_id,remark)
            OUTPUT inserted.usage_sn VALUES(@PassId,@Created,'Class',1,@Marker,@Marker)
            """, new { row.PassId, row.Created, f.Marker });
        try
        {
            f.Clock.Value = f.Clock.Now().AddDays(1);
            await f.CollectOriginal(user, row.OrderId);
            var paid = await f.ReadPayment(user, row.OrderId);
            var actor = await f.Operator("Staff");
            f.Clock.Value = f.Clock.Now().AddDays(1);
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Pay(row.OrderId, actor));
            Assert.Equal(paid, await f.ReadPayment(user, row.OrderId));
        }
        finally
        {
            await db.ExecuteAsync("DELETE dbo.sdt_ticket_usage_log WHERE usage_sn=@usage AND remark=@Marker",
                new { usage, f.Marker });
        }
    }

    [Fact]
    public async Task Payment_05_01_ShouldCollectThreeTicketsAsOneReceivable()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var order = await Singles(f, user, false);
        var rows = await f.Issuance(user);
        Assert.Equal(3, rows.Length);
        Assert.Equal(900m, Assert.Single(rows.DistinctBy(x => x.ItemSn)).ItemAmount);
        await f.CollectOriginal(user, order);
    }

    internal static async Task<string> Singles(TicketSqlFixture f, string user, bool split, bool keepCatalogPrice = false)
    {
        var order = await f.Buy(f.Cart(user, "SINGLE", quantity: 3));
        using var db = f.Open();
        var rows = await f.Issuance(user);
        var price = keepCatalogPrice ? rows[0].ItemAmount / 3m : 300m;
        var keys = new { rows[0].OrderSn, rows[0].ItemSn, rows[2].PassSn, user, split, f.Marker, price };
        await db.ExecuteAsync("""
            UPDATE dbo.orders SET orders_total_amount=3*@price, orders_actual_amount=3*@price
            WHERE orders_sn=@OrderSn AND orders_buyer_id=@user;
            UPDATE dbo.order_items SET order_items_unit_price=@price,
                order_items_quantity=CASE WHEN @split=1 THEN 2 ELSE 3 END,
                order_items_total_amount=CASE WHEN @split=1 THEN 2*@price ELSE 3*@price END,
                order_items_actual_amount=CASE WHEN @split=1 THEN 2*@price ELSE 3*@price END
            WHERE orders_sn=@OrderSn AND order_items_sn=@ItemSn;
            IF @split=1
            BEGIN
                INSERT dbo.order_items(orders_sn,order_items_buy_date,order_items_type,order_items_ref_id,
                    order_items_name,order_items_payment_state,order_items_payment_method,order_items_unit_price,
                    order_items_total_amount,order_items_actual_amount,order_items_quantity)
                SELECT orders_sn,order_items_buy_date,'Ticket','SINGLE',@Marker,'UnPaid','Cash',@price,@price,@price,1
                FROM dbo.order_items WHERE order_items_sn=@ItemSn AND orders_sn=@OrderSn;
                DECLARE @second int=CONVERT(int,SCOPE_IDENTITY());
                UPDATE dbo.sdt_ticket_pass SET order_items_sn=@second WHERE pass_sn=@PassSn AND owner_id=@user;
                UPDATE s SET sdt_cur_ticket_id=p.pass_id,sdt_cur_ticket_valid_state=p.valid_status,
                    sdt_cur_ticket_payment_state='UnPaid',sdt_cur_ticket_remain_count=p.credits_remaining,
                    sdt_cur_ticket_expire_dt=p.valid_edate FROM dbo.sdt_profile s
                    JOIN dbo.sdt_ticket_pass p ON p.owner_id=s.usr_id WHERE s.usr_id=@user AND p.pass_sn=@PassSn;
            END
            """, keys);
        f.Clock.Value = f.Clock.Now().AddHours(2);
        return order;
    }

    [Theory]
    [InlineData("Expire")]
    [InlineData("Depleted")]
    public async Task Payment_05_03_ShouldKeepEndedPassAndOriginalAmount(string status)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var code = await f.AddPlan(type: "PACK", price: 2100m);
        var now = f.Clock.Now();
        var pass = await f.SeedPass(user, code, status, now.AddDays(-31), now.AddDays(-2),
            endedAt: now.AddDays(-2), reason: status, remaining: 0, orderCreatedAt: now.AddDays(-31),
            paymentState: PaymentState.UnPaid);
        using var db = f.Open();
        await db.ExecuteAsync("""
            UPDATE dbo.orders SET orders_total_amount=1960,orders_actual_amount=1960 WHERE orders_sn=@OrderSn;
            UPDATE dbo.order_items SET order_items_unit_price=1960,order_items_total_amount=1960,
                order_items_actual_amount=1960 WHERE order_items_sn=@ItemSn;
            """, pass);
        await f.CollectOriginal(user, await f.OrderId(pass));
    }

    [Fact]
    public async Task Payment_05_03_ShouldNotOverwriteActiveSnapshotForHistoricalDebt()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        await f.Buy(f.Cart(user, plan));
        var now = f.Clock.Now().Date;
        var old = await f.SeedPass(user, plan, "Expire", now.AddDays(-32), now.AddDays(-3),
            endedAt: now.AddDays(-3), reason: "Expire", orderCreatedAt: now.AddDays(-32),
            paymentState: PaymentState.UnPaid);
        await f.CollectOriginal(user, await f.OrderId(old));
    }

    [Fact]
    public async Task Payment_05_05_ShouldSettleAfterDelisting()
        => await ChangedConditions("delist");

    [Fact]
    public async Task Payment_05_06_ShouldKeepDiscountWhenNewOnlyExpires()
        => await ChangedConditions("discount");

    [Fact]
    public async Task Payment_05_07_ShouldKeepExpiredRenewalTerms()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan(rule: "RENEWAL");
        var end = f.Clock.Now().Date.AddDays(-60);
        var source = await f.SeedPass(user, plan, "Expire", end.AddDays(-29), end,
            endedAt: end, reason: "Expire", orderCreatedAt: end.AddDays(-29));
        var pass = await f.SeedPass(user, plan, "Expire", end.AddDays(1), end.AddDays(30),
            source: source.Sn, endedAt: end.AddDays(30), reason: "Expire",
            orderCreatedAt: end.AddDays(-1), paymentState: PaymentState.UnPaid);
        await f.CollectOriginal(user, await f.OrderId(pass));
    }

    [Fact]
    public async Task Payment_05_08_ShouldCollectWithoutReactivatingStudent()
        => await ChangedConditions("disabled");

    private static async Task ChangedConditions(string scenario)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var order = await f.Buy(f.Cart(user, plan));
        using var db = f.Open();
        if (scenario == "delist")
            await db.ExecuteAsync("UPDATE dbo.ticket_plan_kind SET ticket_plan_kind_default_is_active='N' WHERE ticket_plan_kind_code=@plan", new { plan });
        if (scenario == "discount")
        {
            await f.AddRule(plan, "NEW_ONLY");
            await db.ExecuteAsync("""
                UPDATE dbo.orders SET orders_actual_amount=80 WHERE orders_id=@order;
                UPDATE i SET order_items_actual_amount=80,discount_type='Percent',discount_rate=0.8
                FROM dbo.order_items i JOIN dbo.orders o ON i.orders_sn=o.orders_sn WHERE o.orders_id=@order;
                """, new { order });
        }
        if (scenario == "disabled")
            await db.ExecuteAsync("UPDATE dbo.users SET usr_active=0 WHERE usr_id=@user", new { user });
        f.Clock.Value = f.Clock.Now().AddDays(40);
        await f.CollectOriginal(user, order);
        if (scenario == "disabled")
            Assert.False(await db.QuerySingleAsync<bool>("SELECT usr_active FROM dbo.users WHERE usr_id=@user", new { user }));
    }

    [Fact]
    public async Task Payment_05_10_ShouldNotReplaceCurrentWhenEarlierQueuePaysLast()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        await f.Buy(f.Cart(user, plan));
        f.Clock.Value = f.Clock.Now().AddHours(1);
        var b = await f.SeedPass(user, plan, paymentState: PaymentState.UnPaid);
        f.Clock.Value = f.Clock.Now().AddHours(1);
        await f.SeedPass(user, plan);
        await f.CollectOriginal(user, await f.OrderId(b));
        f.Clock.Value = f.Clock.Now().AddDays(31);
        var next = await f.Transaction(sp => sp.GetRequiredService<gym_system.Application.TicketsUseCase.Services.ICurrentTicketService>()
            .ReconcileAsync(user, f.Clock.Now(), f.Marker));
        Assert.Equal(b.Id, next?.TicketId);
    }

    [Fact]
    public async Task Payment_05_11_ShouldPayBothItemsAndMatchThirdTicket()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var order = await Singles(f, user, true);
        var rows = await f.Issuance(user);
        Assert.Equal(2, rows.Select(x => x.ItemSn).Distinct().Count());
        Assert.Equal(rows[2].PassId, rows[2].CurrentId);
        await f.CollectOriginal(user, order);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Payment_05_11_ShouldMatchDepletedOrLeaveNullSnapshot(bool matches)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var pass = await f.SeedPass(user, await f.AddPlan(type: "PACK"), "Depleted", remaining: 0,
            endedAt: f.Clock.Now(), reason: "Depleted", paymentState: PaymentState.UnPaid);
        using var db = f.Open();
        await db.ExecuteAsync("""
            UPDATE dbo.sdt_profile SET sdt_cur_ticket_id=@id,sdt_cur_ticket_payment_state='UnPaid',
                sdt_cur_ticket_valid_state='Depleted',sdt_cur_ticket_remain_count=0,sdt_cur_ticket_up_dt=@at
            WHERE usr_id=@user
            """, new { user, id = matches ? pass.Id : null, at = f.Clock.Now().AddMinutes(-5) });
        await f.CollectOriginal(user, await f.OrderId(pass));
    }

    [Fact]
    public async Task Payment_05_13_ShouldUndoSnapshotAndPaymentWhenCommitFails()
    {
        var hooks = new PaymentHooks();
        await using var f = new TicketSqlFixture(hooks.Register);
        var user = await f.AddStudent();
        var order = await f.Buy(f.Cart(user, await f.AddPlan()));
        var actor = await f.Operator();
        var before = await f.ReadPayment(user, order);
        string? staged = null;
        hooks.BeforeCommit = async sp =>
        {
            var tx = TicketSqlFixture.ActiveTransaction(sp);
            staged = await tx.Connection!.QuerySingleAsync<string>("""
                SELECT sdt_cur_ticket_payment_state FROM dbo.sdt_profile WHERE usr_id=@user
                """, new { user }, tx);
            throw new PaymentAbort();
        };
        await Assert.ThrowsAsync<PaymentAbort>(() => f.Pay(order, actor));
        Assert.Equal("Paid", staged);
        Assert.Equal(before, await f.ReadPayment(user, order));
    }

    [Fact]
    public async Task Payment_05_15_ShouldSerializePurchaseWithCollection()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var order = await f.Buy(f.Cart(user, await f.AddPlan()));
        var actor = await f.Operator();
        var cart = f.Cart(user, "SINGLE", PaymentState.Paid);
        await Task.WhenAll(f.Pay(order, actor), f.Buy(cart)).WaitAsync(TimeSpan.FromSeconds(25));
        var rows = await f.Issuance(user);
        Assert.Equal(2, rows.Length);
        Assert.All(rows, x => Assert.Equal("Paid", x.OrderState));
        Assert.Equal("Active", Assert.Single(rows, x => x.OrderId == order).Status);
    }
}
