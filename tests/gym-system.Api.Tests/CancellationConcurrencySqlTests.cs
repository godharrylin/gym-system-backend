using Dapper;
using gym_system.Application.OrdersUseCase.Services;
using gym_system.Application.TicketsUseCase.Services;
using gym_system.Domain.Enums;
using gym_system.Domain.Exceptions;
using gym_system.Domain.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static gym_system.Api.Tests.PaymentLockSqlTests;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class CancellationConcurrencySqlTests
{
    [Theory]
    [InlineData("audit")]
    [InlineData("snapshot")]
    [InlineData("items")]
    public async Task Cancel_06_10_06_23_ShouldUndoFailedWriteAndUnlock(string stage)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var order = await PaymentSqlTests.Singles(f, user, true);
        // Project the active ticket before exercising cancellation and queue promotion.
        await f.Transaction(sp => sp.GetRequiredService<ICurrentTicketService>()
            .ReconcileAsync(user, f.Clock.Now(), f.Marker));
        await f.SeedPass(user, await f.AddPlan());
        var before = await f.ReadPayment(user, order);
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(await f.Operator());
        bool injected = false;
        using (var trace = new PaymentTrace
        {
            OnCommand = (cmd, sql) =>
            {
                if (cmd.Transaction == null || injected) return;
                var hit = stage switch
                {
                    "audit" => sql.Contains("insert") && sql.Contains("order_audit_logs"),
                    "items" => sql.StartsWith("update ") && sql.Contains("order_items_payment_state"),
                    _ => sql.StartsWith("update ") && sql.Contains("sdt_cur_ticket_id")
                };
                if (!hit) return;
                injected = true;
                // Change only this test request's command. Never install a database trigger.
                cmd.CommandText = stage == "items" ? "UPDATE dbo.order_items SET order_items_quantity=order_items_quantity WHERE 1=0"
                    : "THROW 51001, 'CANCEL_TEST_INTERNAL', 1;";
            }
        })
        {
            using var failed = await client.Cancel(order);
            if (stage == "items") Assert.Contains((int)failed.StatusCode, new[] { 409, 500 });
            else Assert.Equal(500, (int)failed.StatusCode);
            Assert.True(injected);
            Assert.DoesNotContain("CANCEL_TEST_INTERNAL", await failed.Content.ReadAsStringAsync());
        }
        Assert.Equal(before, await f.ReadPayment(user, order));
        Assert.Equal(0, await f.AuditCount(order));
        using var retry = await client.Cancel(order).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal(204, (int)retry.StatusCode);
        Assert.Equal(3, await f.AuditCount(order));
    }

    [Fact]
    public async Task Cancel_06_20_ShouldRejectChangedBuyerWithoutSecondRoot()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var other = await f.AddStudent();
        var order = await f.Buy(f.Cart(user, await f.AddPlan()));
        var before = await f.ReadPayment(user, order);
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(await f.Operator());
        using var db = f.Open();
        var keys = new { user, other, order };
        host.Hooks.BeforeBegin = async () => Assert.Equal(1, await db.ExecuteAsync(
            "UPDATE dbo.orders SET orders_buyer_id=@other WHERE orders_id=@order AND orders_buyer_id=@user", keys));
        try
        {
            using var trace = new PaymentTrace();
            using var response = await client.Cancel(order);
            await response.Conflict("ORDER_OWNER_CHANGED");
            var root = Assert.Single(trace.Commands, c => c.Sql.Contains("updlock") && c.Table == "sdt_profile");
            Assert.Contains(user, root.Values);
            Assert.DoesNotContain(other, root.Values);
        }
        finally
        {
            await db.ExecuteAsync(
                "UPDATE dbo.orders SET orders_buyer_id=@user WHERE orders_id=@order AND orders_buyer_id=@other", keys);
        }
        Assert.Equal(before, await f.ReadPayment(user, order));
        Assert.Equal(0, await f.AuditCount(order));
    }

    // Stage the winner before commit. Wait for an actual SQL command from the other
    // connection, which can block at buyer lookup if the header has already changed.
    internal static async Task Race(PaymentHooks hooks, Func<Task> first, Func<Task> second)
    {
        var staged = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(12);
        hooks.BeforeCommit = async sp =>
        {
            hooks.BeforeCommit = null;
            var tx = TicketSqlFixture.ActiveTransaction(sp);
            staged.TrySetResult(((Microsoft.Data.SqlClient.SqlConnection)tx.Connection!).ClientConnectionId);
            await release.Task.WaitAsync(timeout);
        };
        var winner = first();
        Task? waiter = null;
        try
        {
            await Task.WhenAny(staged.Task, winner).WaitAsync(timeout);
            if (winner.IsCompleted) await winner;
            var firstConnection = await staged.Task.WaitAsync(timeout);
            var attempted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var trace = new PaymentTrace
            {
                OnCommand = (command, sql) =>
                {
                    if (sql.Contains("sdt_profile") && sql.Contains("updlock") ||
                        sql.Contains("orders_buyer_id") && sql.StartsWith("select "))
                        attempted.TrySetResult(command.Connection!.ClientConnectionId);
                }
            };
            waiter = second();
            await Task.WhenAny(attempted.Task, waiter).WaitAsync(timeout);
            if (waiter.IsCompleted) await waiter;
            Assert.NotEqual(firstConnection, await attempted.Task.WaitAsync(timeout));
            Assert.False(waiter.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await winner.WaitAsync(timeout);
            if (waiter != null) await waiter.WaitAsync(timeout);
        }
    }

    [Theory]
    [InlineData("pay")]
    [InlineData("cancel")]
    [InlineData("repeat")]
    public async Task Cancel_06_11_05_15_ShouldSerializePaymentAndRepeat(string first)
    {
        var payment = new PaymentHooks();
        await using var f = new TicketSqlFixture(payment.Register);
        var user = await f.AddStudent();
        var actor = await f.Operator();
        var order = await f.Buy(f.Cart(user, await f.AddPlan()));
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(actor);
        async Task CancelFirst()
        {
            using var r = await client.Cancel(order);
            Assert.Equal(204, (int)r.StatusCode);
        }
        async Task CancelSecond()
        {
            using var r = await client.Cancel(order);
            await r.Conflict(first == "pay" ? "ORDER_NOT_UNPAID" : "ORDER_ALREADY_CANCELLED");
        }
        if (first == "pay") await Race(payment, () => f.Pay(order, actor), CancelSecond);
        else if (first == "repeat") await Race(host.Hooks, CancelFirst, CancelSecond);
        else await Race(host.Hooks, CancelFirst,
            () => Assert.ThrowsAsync<InvalidOperationException>(() => f.Pay(order, actor)));
        var row = Assert.Single(await f.Issuance(user));
        Assert.Equal(first == "pay" ? "Paid" : "Cancel", row.OrderState);
        Assert.Equal(row.OrderState, row.ItemState);
        Assert.Equal(first == "pay" ? "Active" : "Cancelled", row.Status);
        Assert.Equal(first == "pay" ? 0 : 2, await f.AuditCount(order));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_06_21_ShouldSerializeRenewal(bool purchaseFirst)
    {
        var purchase = new PaymentHooks();
        await using var f = new TicketSqlFixture(purchase.Register);
        var user = await f.AddStudent();
        var plan = await f.AddPlan(rule: "RENEWAL");
        var source = await f.SeedPass(user, plan, "Active", f.Clock.Now().Date.AddDays(-20),
            f.Clock.Now().Date.AddDays(9), orderCreatedAt: f.Clock.Now().AddDays(-20), paymentState: PaymentState.UnPaid);
        var order = await f.OrderId(source);
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(await f.Operator());
        Task Purchase() => f.Transaction(sp => sp.GetRequiredService<TicketPurchaseService>().PurchaseAsync(new()
        {
            BuyerId = user, BeneficiaryStudentIds = [user], TicketPlanKindCode = plan,
            PaymentStatus = PaymentState.Paid, OperatorId = f.Marker
        }));
        async Task Cancel()
        {
            using var r = await client.Cancel(order);
            if (purchaseFirst) await r.Conflict("ORDER_RENEWAL_BOUND");
            else Assert.Equal(204, (int)r.StatusCode);
        }
        if (purchaseFirst) await Race(purchase, Purchase, Cancel);
        else await Race(host.Hooks, Cancel, () => Assert.ThrowsAsync<TicketPurchaseRejectedException>(Purchase));
        var rows = await f.Issuance(user);
        Assert.Equal(purchaseFirst ? 2 : 1, rows.Length);
        Assert.Equal(purchaseFirst ? "Active" : "Cancelled", (await f.Pass(source.Sn)).Status);
        Assert.Equal(purchaseFirst ? 0 : 2, await f.AuditCount(order));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancel_06_22_ShouldPromoteExactlyOnce(bool cancelFirst)
    {
        var lifecycle = new PaymentHooks();
        await using var f = new TicketSqlFixture(lifecycle.Register);
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var a = await f.SeedPass(user, plan, paymentState: PaymentState.UnPaid);
        var b = await f.SeedPass(user, plan);
        var order = await f.OrderId(a);
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(await f.Operator());
        async Task Cancel()
        {
            using var r = await client.Cancel(order);
            Assert.Equal(204, (int)r.StatusCode);
        }
        Task Activate() => f.Transaction(sp => sp.GetRequiredService<ICurrentTicketService>()
            .ReconcileAsync(user, f.Clock.Now(), f.Marker));
        if (cancelFirst) await Race(host.Hooks, Cancel, Activate);
        else await Race(lifecycle, Activate, Cancel);
        var current = Assert.Single(await f.Issuance(user), r => r.Status == "Active");
        Assert.Equal(b.Id, current.PassId);
        Assert.Equal(b.Id, current.CurrentId);
        Assert.Equal("Cancelled", (await f.Pass(a.Sn)).Status);
    }
}
