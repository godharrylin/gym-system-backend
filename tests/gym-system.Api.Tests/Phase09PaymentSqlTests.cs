using System.Net.Http.Json;
using Dapper;
using gym_system.Application.TicketsUseCase.Services;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class Phase09PaymentSqlTests
{
    private static Task<HttpResponseMessage> Pay(HttpClient client, string order) =>
        client.PostAsJsonAsync($"/api/v1/orders/{order}/pay", new { paymentMethod = "Cash" });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Payment_09_18_05_03_ShouldKeepThreePassesAndCollectOriginal900(bool split)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var order = await PaymentSqlTests.Singles(f, user, split);
        using var db = f.Open();
        // Seed the old receipt at 300 per ticket without changing the shared SINGLE catalogue.
        Assert.NotEqual(300m, await db.QuerySingleAsync<decimal>(
            "SELECT ticket_plan_kind_price FROM dbo.ticket_plan_kind WHERE ticket_plan_kind_code='SINGLE'"));
        var rows = await f.Issuance(user);
        Assert.Equal(3, rows.Length);
        var items = rows.DistinctBy(r => r.ItemSn).ToArray();
        Assert.Equal(split ? 2 : 1, items.Length);
        Assert.Equal(3, items.Sum(r => r.Quantity));
        Assert.Equal(900m, items.Sum(r => r.ItemAmount));
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE dbo.sdt_ticket_pass SET credits_remaining=0,ended_at=@now
            WHERE pass_sn=@sn AND owner_id=@user AND credits_remaining=1 AND valid_status='Active'
            """, new { sn = rows[0].PassSn, user, now = f.Clock.Now() }));
        await f.Transaction(sp => sp.GetRequiredService<ICurrentTicketService>()
            .ReconcileAsync(user, f.Clock.Now(), f.Marker));
        rows = await f.Issuance(user);
        Assert.Equal(new[] { "Depleted", "Active", "UnActive" }, rows.Select(r => r.Status));
        Assert.Equal(rows[1].PassId, rows[0].CurrentId);
        var before = await f.ReadPayment(user, order);
        var actor = await f.Operator();
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(actor, "Admin");
        using var response = await Pay(client, order);
        Assert.Equal(204, (int)response.StatusCode);
        var after = await f.ReadPayment(user, order);
        Assert.Equal(before.Passes, after.Passes);
        Assert.Equal(before.Profile, after.Profile);
        Assert.Equal(before.Usage, after.Usage);
        Assert.Equal(before.Amounts, after.Amounts);
        Assert.Equal("Paid", after.Payment);
        Assert.Equal(900m, rows[0].Amount);
        Assert.Equal(rows.Select(r => r with { OrderState = "Paid", ItemState = "Paid",
            PaidAt = f.Clock.Now(), CurrentPayment = "Paid" }).ToArray(), await f.Issuance(user));
        await f.CheckAudit(order, actor, f.Clock.Now());
        Assert.Equal(0, await f.AuditCount(order));
    }

    [Theory]
    [InlineData(null, true, 401)]
    [InlineData("Student", true, 403)]
    [InlineData("Instructor", true, 403)]
    [InlineData("Admin", false, 403)]
    [InlineData("Staff", false, 403)]
    [InlineData("Admin", true, 204)]
    [InlineData("Staff", true, 204)]
    public async Task Payment_09_18_05_09_ShouldProtectInactiveBuyer(string? role, bool active, int expected)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var order = await f.Buy(f.Cart(user, await f.AddPlan()));
        using var db = f.Open();
        Assert.Equal(1, await db.ExecuteAsync(
            "UPDATE dbo.users SET usr_active=0 WHERE usr_id=@user AND usr_name=@Marker", new { user, f.Marker }));
        var actor = role == null ? null : await f.Operator(role, active);
        var before = await f.ReadPayment(user, order);
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(actor, role);
        using var response = await Pay(client, order);
        Assert.Equal(expected, (int)response.StatusCode);
        Assert.False(await db.QuerySingleAsync<bool>("SELECT usr_active FROM dbo.users WHERE usr_id=@user", new { user }));
        var after = await f.ReadPayment(user, order);
        if (expected != 204) Assert.Equal(before, after);
        else
        {
            await f.CheckAudit(order, actor!, f.Clock.Now());
            Assert.Equal("Paid", after.Payment);
            Assert.Equal(before.Passes, after.Passes);
            Assert.Equal(before.Profile, after.Profile);
            Assert.Equal(before.Amounts, after.Amounts);
        }
        Assert.Equal(0, await f.AuditCount(order));
    }

    [Theory]
    [InlineData("afterHeader")]
    [InlineData("shortItems")]
    [InlineData("beforeSnapshot")]
    [InlineData("beforeCommit")]
    public async Task Payment_09_18_05_13_ShouldRollbackAndReleaseLocks(string stage)
    {
        var hooks = new PaymentHooks();
        await using var f = new TicketSqlFixture(hooks.Register);
        var user = await f.AddStudent();
        var order = await PaymentSqlTests.Singles(f, user, true);
        var actor = await f.Operator();
        var before = await f.ReadPayment(user, order);
        Assert.Equal("UnPaid", before.Payment);
        var injected = false;
        if (stage == "beforeCommit")
            hooks.BeforeCommit = async sp =>
            {
                var tx = TicketSqlFixture.ActiveTransaction(sp);
                Assert.Equal("Paid", await tx.Connection!.QuerySingleAsync<string>(
                    "SELECT sdt_cur_ticket_payment_state FROM dbo.sdt_profile WHERE usr_id=@user", new { user }, tx));
                injected = true;
                throw new PaymentAbort();
            };

        using (var trace = new PaymentLockSqlTests.PaymentTrace
        {
            OnCommand = (cmd, sql) =>
            {
                if (injected || cmd.Transaction == null || !sql.StartsWith("update ")) return;
                var items = sql.Contains("order_items_payment_state");
                var snapshot = sql.Contains("sdt_cur_ticket_payment_state");
                if (items && stage == "shortItems")
                    cmd.CommandText = cmd.CommandText.Replace("UPDATE dbo.order_items", "UPDATE TOP (1) dbo.order_items");
                else if ((items && stage == "afterHeader") || (snapshot && stage == "beforeSnapshot"))
                    cmd.CommandText = "THROW 51009, 'PHASE09_PAYMENT_ABORT', 1;";
                else return;
                injected = true;
            }
        })
        {
            var error = await Record.ExceptionAsync(() => f.Pay(order, actor));
            Assert.True(injected);
            if (stage == "shortItems")
                Assert.Contains("明細付款狀態", Assert.IsType<InvalidOperationException>(error).Message);
            else if (stage == "beforeCommit") Assert.IsType<PaymentAbort>(error);
            else Assert.Equal(51009, Assert.IsType<SqlException>(error).Number);
        }
        hooks.BeforeCommit = null;
        Assert.Equal(before, await f.ReadPayment(user, order));
        Assert.Equal(0, await f.AuditCount(order));
        await f.Pay(order, actor).WaitAsync(TimeSpan.FromSeconds(10));
        await f.CheckAudit(order, actor, f.Clock.Now());
        Assert.Equal("Paid", (await f.ReadPayment(user, order)).Payment);
    }
}
