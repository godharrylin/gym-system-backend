using Dapper;
using gym_system.Application.TicketPlansUseCase.Queries;
using gym_system.Application.TicketsUseCase.Services;
using gym_system.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static gym_system.Api.Tests.PaymentLockSqlTests;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class CancellationSqlTests
{
    [Fact]
    public async Task Cancel_06_01_ShouldPreserveCurrentAndSnapshotTime()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        await f.Buy(f.Cart(user, plan, PaymentState.Paid));
        var active = Assert.Single(await f.Issuance(user));
        Assert.Equal(active.PassId, active.CurrentId);
        var pass = await f.SeedPass(user, plan, paymentState: PaymentState.UnPaid);
        var order = await f.OrderId(pass);
        var before = await f.ReadPayment(user, order);
        f.Clock.Value = f.Clock.Now().AddHours(2);
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(await f.Operator());
        using var response = await client.Cancel(order);
        Assert.Equal(204, (int)response.StatusCode);
        var after = await f.ReadPayment(user, order);
        Assert.Equal(before.Profile, after.Profile);
        Assert.Equal(before.Payment, after.Payment);
        Assert.Contains(active, await f.Issuance(user));
        Assert.Equal("Cancelled", (await f.Pass(pass.Sn)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_06_02_ShouldPromoteQueueOrClearAllFields(bool queued)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var order = await f.Buy(f.Cart(user, plan));
        f.Clock.Value = f.Clock.Now().AddDays(10);
        var next = queued ? await f.SeedPass(user, plan) : null;
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(await f.Operator());
        using var response = await client.Cancel(order);
        Assert.Equal(204, (int)response.StatusCode);
        var rows = await f.Issuance(user);
        Assert.Equal("Cancelled", Assert.Single(rows, r => r.OrderId == order).Status);
        if (next != null)
        {
            var current = Assert.Single(rows, r => r.Status == "Active");
            Assert.Equal(next.Id, current.CurrentId);
            Assert.Equal("Paid", current.CurrentPayment);
            Assert.Equal(f.Clock.Now().Date, current.Start);
        }
        else
        {
            using var db = f.Open();
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
                SELECT COUNT(*) FROM dbo.sdt_profile WHERE usr_id=@user AND sdt_cur_ticket_id IS NULL
                AND sdt_cur_ticket_type IS NULL AND sdt_cur_ticket_valid_state IS NULL
                AND sdt_cur_ticket_payment_state IS NULL AND sdt_cur_ticket_remain_count IS NULL
                AND sdt_cur_ticket_expire_dt IS NULL AND sdt_cur_ticket_up_dt=@now
                """, new { user, now = f.Clock.Now() }));
        }
    }

    [Fact]
    public async Task Cancel_06_03_ShouldPreserveExpiredRenewalWithoutReopeningGrace()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var end = new DateTime(2026, 1, 31);
        var source = await f.SeedPass(user, plan, "Expire", end.AddDays(-59), end.AddDays(-30),
            orderCreatedAt: end.AddDays(-59), reason: "Expire", endedAt: end.AddDays(-29));
        var pass = await f.SeedPass(user, plan, "Expire", end.AddDays(-29), end,
            source: source.Sn, endedAt: end.AddDays(1), reason: "Expire",
            orderCreatedAt: end.AddDays(-29), paymentState: PaymentState.UnPaid);
        var order = await f.OrderId(pass);
        var before = await f.ReadPayment(user, order);
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(await f.Operator());
        using var response = await client.Cancel(order);
        Assert.Equal(204, (int)response.StatusCode);
        var row = await f.Pass(pass.Sn);
        Assert.Equal((pass.Id, pass.Source, pass.Start, pass.End, pass.Remaining),
            (row.Id, row.Source, row.Start, row.End, row.Remaining));
        Assert.Equal("Cancelled", row.Status);
        Assert.Equal("Cancelled", row.Reason);
        Assert.Equal(f.Clock.Now(), row.EndedAt);
        Assert.Equal(before.Amounts, (await f.ReadPayment(user, order)).Amounts);
        using var scope = f.Provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<RenewalTicketPassEligibilityService>();
        Assert.Equal("RENEWAL_WINDOW_EXPIRED",
            (await service.EvaluateAsync(user, "MONTHLY", f.Clock.Now(), false, default)).FailureCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_06_08_06_15_06_19_ShouldAuditAllRowsWithOneLockPerLayer(bool split)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var actor = await f.Operator();
        var order = await PaymentSqlTests.Singles(f, user, split);
        var before = await f.ReadPayment(user, order);
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(actor);
        using var trace = new PaymentTrace();
        using var response = await client.Cancel(order);
        Assert.Equal(204, (int)response.StatusCode);
        var locks = trace.Commands.Where(c => c.Sql.Contains("updlock") || c.Sql.Contains("holdlock")).ToArray();
        Assert.Equal(new[] { "sdt_profile", "orders", "order_items", "sdt_ticket_pass" }, locks.Select(x => x.Table));
        Assert.NotNull(locks[0].Transaction);
        Assert.All(locks, c =>
        {
            Assert.Contains("updlock", c.Sql);
            Assert.Contains("holdlock", c.Sql);
            Assert.DoesNotContain(" join ", c.Sql);
            Assert.Same(locks[0].Transaction, c.Transaction);
            Assert.Equal(locks[0].Connection, c.Connection);
        });
        Assert.Matches(@"order by (\w+\.)?order_items_sn", locks[2].Sql);
        Assert.Matches(@"order by (\w+\.)?pass_sn", locks[3].Sql);
        Assert.Contains(user, locks[3].Values);
        Assert.Contains("owner_id", locks[3].Sql);
        Assert.All(trace.Commands.Where(c => c.Sql.StartsWith("update ") || c.Sql.StartsWith("insert ")),
            c => Assert.Same(locks[0].Transaction, c.Transaction));
        var rows = await f.Issuance(user);
        Assert.Equal(3, rows.Length);
        Assert.All(rows, r =>
        {
            Assert.Equal("Cancel", r.OrderState);
            Assert.Equal("Cancel", r.ItemState);
            Assert.Null(r.PaidAt);
            Assert.Equal("Cancelled", r.Status);
        });
        Assert.Equal(before.Amounts, (await f.ReadPayment(user, order)).Amounts);
        using var db = f.Open();
        var args = new { rows[0].OrderSn, actor, now = f.Clock.Now() };
        Assert.Equal(3, await db.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM dbo.orders o JOIN dbo.order_items i ON i.orders_sn=o.orders_sn
            JOIN dbo.sdt_ticket_pass p ON p.orders_sn=o.orders_sn AND p.order_items_sn=i.order_items_sn
            WHERE o.orders_sn=@OrderSn AND o.orders_up_pn=@actor AND o.orders_up_dt=@now
            AND i.order_items_up_pn=@actor AND i.order_items_up_dt=@now AND p.update_pn=@actor
            AND p.update_dt=@now AND p.ended_at=@now AND p.end_reason='Cancelled'
            """, args));
        var logs = (await db.QueryAsync<(string Batch, string Target, string Column, string? Item)>("""
            SELECT batch_id,target_table,target_column,order_items_sn
            FROM dbo.order_audit_logs WHERE orders_sn=CONVERT(nvarchar(50),@OrderSn) AND old_value='UnPaid' AND new_value='Cancel'
            AND remark=N'櫃台誤購' AND operator_id=@actor AND log_dt=@now
            """, args)).ToArray();
        Assert.Equal(split ? 3 : 2, logs.Length);
        Assert.Equal(logs.Length, await f.AuditCount(order));
        Assert.False(string.IsNullOrWhiteSpace(Assert.Single(logs.Select(x => x.Batch).Distinct())));
        Assert.Single(logs, x => x.Target == "orders" && x.Column == "orders_overall_payment_state" && x.Item == null);
        foreach (var item in rows.Select(r => r.ItemSn).Distinct())
            Assert.Single(logs, x => x.Target == "order_items" && x.Column == "order_items_payment_state" && x.Item == item.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Cancel_06_15_ShouldRefusePartialSelection()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var order = await PaymentSqlTests.Singles(f, user, true);
        var before = await f.ReadPayment(user, order);
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(await f.Operator());
        using var response = await client.Cancel(order, new { reason = "部分", passIds = new[] { (await f.Issuance(user))[1].PassId } });
        Assert.Contains((int)response.StatusCode, new[] { 400, 409 });
        Assert.Equal(before, await f.ReadPayment(user, order));
        Assert.Equal(0, await f.AuditCount(order));
    }

    [Theory]
    [InlineData(false, PaymentState.Paid)]
    [InlineData(false, PaymentState.UnPaid)]
    [InlineData(true, PaymentState.Paid)]
    [InlineData(true, PaymentState.UnPaid)]
    public async Task Cancel_06_12_06_13_06_16_ShouldRecheckNewChild(bool split, PaymentState payment)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var order = split ? await PaymentSqlTests.Singles(f, user, true) : await f.Buy(f.Cart(user, plan));
        var source = (await f.Issuance(user))[^1];
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(await f.Operator());
        var child = await f.SeedPass(user, plan, source: source.PassSn, paymentState: payment);
        await f.Reject(client, user, order, "ORDER_RENEWAL_BOUND", child.Id);
    }

    [Theory]
    [InlineData("paid", "ORDER_NOT_UNPAID")]
    [InlineData("cancelled", "ORDER_ALREADY_CANCELLED")]
    [InlineData("used", "ORDER_TICKET_USED")]
    [InlineData("quantity", "ORDER_INCONSISTENT")]
    [InlineData("owner", "ORDER_INCONSISTENT")]
    public async Task Cancel_06_05_06_14_06_20_ShouldRejectEntireOrder(string defect, string reason)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var other = await f.AddStudent();
        var order = await PaymentSqlTests.Singles(f, user, true);
        var last = (await f.Issuance(user))[^1];
        using var db = f.Open();
        var sql = defect switch
        {
            "owner" => "UPDATE dbo.sdt_ticket_pass SET owner_id=@other WHERE pass_sn=@PassSn",
            "quantity" => "UPDATE dbo.order_items SET order_items_quantity=7 WHERE order_items_sn=@ItemSn",
            "used" => "UPDATE dbo.sdt_ticket_pass SET credits_remaining=0,valid_status='Depleted' WHERE pass_sn=@PassSn",
            "paid" => "UPDATE dbo.orders SET orders_overall_payment_state='Paid' WHERE orders_sn=@OrderSn",
            _ => "UPDATE dbo.orders SET orders_overall_payment_state='Cancel' WHERE orders_sn=@OrderSn"
        };
        Assert.Equal(1, await db.ExecuteAsync(sql, new { other, last.PassSn, last.OrderSn, last.ItemSn }));
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(await f.Operator());
        try
        {
            using var trace = new PaymentTrace();
            await f.Reject(client, user, order, reason);
            Assert.Single(trace.Commands, c => c.Table == "sdt_profile" && c.Sql.Contains("updlock"));
        }
        finally
        {
            if (defect == "owner")
                await db.ExecuteAsync("UPDATE dbo.sdt_ticket_pass SET owner_id=@user WHERE pass_sn=@PassSn AND owner_id=@other",
                    new { user, other, last.PassSn });
        }
    }
}
