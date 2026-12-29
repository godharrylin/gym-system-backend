using System.Diagnostics;
using System.Text.RegularExpressions;
using Dapper;
using gym_system.Domain.Enums;
using Microsoft.Data.SqlClient;
using Xunit;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class PaymentLockSqlTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Payment_05_14_ShouldLockOwnerThenHeaderThenAllItems(bool multiple)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var actor = await f.Operator();
        var order = multiple ? await PaymentSqlTests.Singles(f, user, true)
            : await f.Buy(f.Cart(user, await f.AddPlan()));
        var before = await f.ReadPayment(user, order);
        using var trace = new PaymentTrace();
        var error = await Record.ExceptionAsync(() => f.Pay(order, actor));
        var commands = trace.Commands.ToArray();
        var locks = commands.Where(c => c.Sql.Contains("updlock") || c.Sql.Contains("holdlock")).ToArray();
        Assert.NotEmpty(commands);
        var expected = new[] { "sdt_profile", "orders", "order_items" };
        Assert.True(locks.Select(c => c.Table).SequenceEqual(expected),
            $"Expected sdt_profile -> orders -> order_items, observed {string.Join(" -> ", locks.Select(c => c.Table))}");
        Assert.Contains(commands.TakeWhile(c => c != locks[0]),
            c => c.Transaction == null && c.Table == "orders" && c.Sql.Contains("orders_buyer_id"));
        Assert.NotNull(locks[0].Transaction);
        Assert.All(locks, c =>
        {
            Assert.Same(locks[0].Transaction, c.Transaction);
            Assert.Equal(locks[0].Connection, c.Connection);
            Assert.Contains("updlock", c.Sql);
            Assert.Contains("holdlock", c.Sql);
            Assert.DoesNotContain(" join ", c.Sql);
        });
        Assert.DoesNotContain(locks, c => c.Sql.Contains("sdt_ticket_pass"));
        Assert.DoesNotContain(commands, c => Regex.IsMatch(c.Sql, @"insert\s+(?:into\s+)?(?:dbo\.)?sdt_ticket_pass\b"));
        var writes = commands.Where(c => c.Sql.StartsWith("update ")).ToList();
        Assert.Contains(writes, c => c.Sql.Contains("sdt_cur_ticket_payment_state") && c.Sql.Contains("exists"));
        Assert.All(writes, c => Assert.Same(locks[0].Transaction, c.Transaction));
        Assert.Null(error);
        Assert.Equal(before.Passes, (await f.ReadPayment(user, order)).Passes);
    }

    [Fact]
    public async Task Payment_05_14_ShouldWaitAtOwnerWithoutHoldingOrderLock()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var actor = await f.Operator();
        var order = await f.Buy(f.Cart(user, await f.AddPlan()));
        var header = Assert.Single(await f.Issuance(user));
        using var blocker = f.Open();
        using var tx = blocker.BeginTransaction();
        Assert.Equal(user, await blocker.QuerySingleAsync<string>(
            "SELECT usr_id FROM dbo.sdt_profile WITH (UPDLOCK,HOLDLOCK) WHERE usr_id=@user", new { user }, tx));
        using var trace = new PaymentTrace();
        var pending = f.Pay(order, actor);
        bool headerAvailable;
        try
        {
            await Task.WhenAny(trace.OwnerAttempt.Task, pending).WaitAsync(TimeSpan.FromSeconds(10));
            if (pending.IsCompleted) await pending;
            Assert.True(trace.OwnerAttempt.Task.IsCompleted);
            Assert.False(pending.IsCompleted);
            // Probe the clustered header row, not just the covering orders_id index.
            try
            {
                Assert.Equal(user, await blocker.QuerySingleAsync<string>(
                    "SELECT orders_buyer_id FROM dbo.orders WITH (UPDLOCK,NOWAIT) WHERE orders_sn=@OrderSn",
                    new { header.OrderSn }, tx));
                headerAvailable = true;
            }
            catch (SqlException ex) when (ex.Number == 1222) { headerAvailable = false; }
        }
        finally
        {
            tx.Rollback();
            await pending.WaitAsync(TimeSpan.FromSeconds(15));
        }
        Assert.True(headerAvailable, "Payment already held the order while waiting for the owner root");
    }

    [Fact]
    public async Task Payment_05_14_ShouldRejectChangedBuyerWithoutTakingAnotherRoot()
    {
        var hooks = new PaymentHooks();
        await using var f = new TicketSqlFixture(hooks.Register);
        var first = await f.AddStudent();
        var second = await f.AddStudent();
        var actor = await f.Operator();
        var order = await f.Buy(f.Cart(first, await f.AddPlan()));
        using var db = f.Open();
        var before = await f.ReadPayment(first, order);
        hooks.BeforeBegin = async () =>
        {
            Assert.Equal(1, await db.ExecuteAsync("""
                UPDATE dbo.orders SET orders_buyer_id=@second WHERE orders_id=@order AND orders_buyer_id=@first
                """, new { first, second, order }));
        };
        try
        {
            using var trace = new PaymentTrace();
            var error = await Record.ExceptionAsync(() => f.Pay(order, actor));
            var root = Assert.Single(trace.Commands, c => c.Table == "sdt_profile" && c.Sql.Contains("updlock"));
            Assert.Contains(first, root.Values);
            Assert.DoesNotContain(second, root.Values);
            Assert.IsType<InvalidOperationException>(error);
        }
        finally
        {
            await db.ExecuteAsync("UPDATE dbo.orders SET orders_buyer_id=@first WHERE orders_id=@order AND orders_buyer_id=@second",
                new { first, second, order });
        }
        Assert.Equal(before, await f.ReadPayment(first, order));
    }

    [Theory]
    [InlineData("Admin", "Staff")]
    [InlineData("Staff", "Admin")]
    public async Task Payment_05_04_ShouldPreserveFirstReceiptWhenTwoOperatorsCompete(string firstRole, string nextRole)
    {
        var hooks = new PaymentHooks();
        await using var f = new TicketSqlFixture(hooks.Register);
        var user = await f.AddStudent();
        var order = await f.Buy(f.Cart(user, await f.AddPlan()));
        var first = await f.Operator(firstRole);
        var next = await f.Operator(nextRole);
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hooks.BeforeCommit = async _ =>
        {
            staged.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
        };
        var time = f.Clock.Now();
        var winner = f.Pay(order, first);
        Task<Exception?>? loser = null;
        try
        {
            await Task.WhenAny(staged.Task, winner).WaitAsync(TimeSpan.FromSeconds(10));
            if (winner.IsCompleted) await winner;
            Assert.True(staged.Task.IsCompleted);
            f.Clock.Value = time.AddMinutes(1);
            loser = Attempt();
            async Task<Exception?> Attempt() => await Record.ExceptionAsync(() => f.Pay(order, next));
            await Task.Delay(150);
            Assert.False(loser.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await winner;
        }
        Assert.IsType<InvalidOperationException>(await loser!.WaitAsync(TimeSpan.FromSeconds(15)));
        await f.CheckAudit(order, first, time);
        Assert.Single(await f.Issuance(user));
    }

    internal sealed record Command(string Sql, string Table, SqlTransaction? Transaction, Guid Connection, string[] Values);

    // Capture only the payment async flow, without recording connection strings or parameter values in logs.
    internal sealed class PaymentTrace : IObserver<DiagnosticListener>,
        IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly AsyncLocal<bool> _active = new();
        private readonly List<IDisposable> _subscriptions = [];
        public TaskCompletionSource OwnerAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<Command> Commands { get; } = [];

        public Action<SqlCommand, string>? OnCommand { get; init; }

        public PaymentTrace()
        {
            _active.Value = true;
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "SqlClientDiagnosticListener")
                _subscriptions.Add(listener.Subscribe(this, name => name.EndsWith(".WriteCommandBefore", StringComparison.Ordinal)));
        }

        public void OnNext(KeyValuePair<string, object?> evt)
        {
            if (!_active.Value || evt.Value?.GetType().GetProperty("Command")?.GetValue(evt.Value) is not SqlCommand cmd)
                return;
            var sql = Regex.Replace(cmd.CommandText.ToLowerInvariant().Replace("[", "").Replace("]", ""), @"\s+", " ").Trim();
            var table = Regex.Match(sql, @"\bfrom (?:dbo\.)?(\w+)").Groups[1].Value;
            OnCommand?.Invoke(cmd, sql);
            if (table == "sdt_profile" && sql.Contains("updlock")) OwnerAttempt.TrySetResult();
            Commands.Add(new Command(sql, table, cmd.Transaction, cmd.Connection!.ClientConnectionId,
                cmd.Parameters.Cast<SqlParameter>().Select(x => x.Value).OfType<string>().ToArray()));
        }

        public void OnCompleted() { }
        public void OnError(Exception error) => throw error;
        public void Dispose()
        {
            _active.Value = false;
            foreach (var sub in _subscriptions) sub.Dispose();
        }
    }
}
