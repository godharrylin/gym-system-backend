using System.Data;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Dapper;
using gym_system.Application.OrdersUseCase.Services;
using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace gym_system.Api.Tests;

// Share the real admission fixture and its ownership-checked cleanup.
public sealed partial class CreditReservationSqlTests
{
    [Fact]
    public async Task Payment_09_15_05_14_ShouldBindExactAnsiOrderKeysWithoutTruncation()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var id = await f.Buy(f.Cart(user, await f.AddPlan()));
        var sizes = new List<int>();
        using var trace = new PaymentLockSqlTests.PaymentTrace
        {
            OnCommand = (cmd, _) =>
            {
                foreach (SqlParameter p in cmd.Parameters)
                {
                    if (!p.ParameterName.TrimStart('@').Equals("orderId", StringComparison.OrdinalIgnoreCase)) continue;
                    Assert.Equal(SqlDbType.VarChar, p.SqlDbType);
                    sizes.Add(p.Size);
                }
            }
        };
        var invalid = id.PadRight(23) + "INVALID";
        await f.Transaction(async sp =>
        {
            var orders = sp.GetRequiredService<IOrderRepository>();
            Assert.Equal(user, (await orders.FindBuyerAsync(id, default))?.BuyerId);
            Assert.Null(await orders.FindBuyerAsync(invalid, default));
            Assert.Equal(user, (await orders.LockOrderAsync(id, default))?.BuyerId);
            Assert.Null(await orders.LockOrderAsync(invalid, default));
            return true;
        });
        Assert.Equal(new[] { 23, invalid.Length, 23, invalid.Length }, sizes);
    }

    [Theory]
    [InlineData("purchase", true, true)]
    [InlineData("purchase", false, true)]
    [InlineData("purchase", true, false)]
    [InlineData("purchase", false, false)]
    [InlineData("entry", true, true)]
    [InlineData("entry", false, true)]
    [InlineData("entry", true, false)]
    [InlineData("entry", false, false)]
    [InlineData("cancel", true, true)]
    [InlineData("cancel", false, true)]
    [InlineData("cancel", true, false)]
    [InlineData("cancel", false, false)]
    public async Task Payment_09_15_05_15_ShouldSerializeAtOwner(string operation, bool payFirst, bool same)
    {
        await using var admission = new Fixture();
        var f = admission.Tickets;
        if (operation == "entry")
            await admission.InitializeAdmission("M_PASS", paymentState: PaymentState.UnPaid);
        var other = operation == "entry" ? admission.Student : await f.AddStudent();
        var buyer = same ? other : await f.AddStudent();
        var order = same && operation == "entry" ? await f.OrderId(admission.Pass)
            : await f.Buy(f.Cart(buyer, await f.AddPlan()));
        var cancelOrder = !same && operation == "cancel"
            ? await f.Buy(f.Cart(other, await f.AddPlan())) : order;
        var actor = await f.Operator();
        var cart = operation == "purchase" ? f.Cart(other, "SINGLE", PaymentState.Paid) : null;
        var before = Assert.Single(await f.Issuance(buyer));
        var cancelled = operation == "cancel" && same && !payFirst;
        Guid entry = default;

        async Task Pay()
        {
            if (!cancelled) await f.Pay(order, actor);
            else
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Pay(order, actor));
                Assert.Equal("訂單已取消", error.Message);
            }
        }

        async Task Compete()
        {
            if (cart != null) await f.Buy(cart);
            else if (operation == "entry") entry = await Enter(admission);
            else
            {
                using var scope = f.Provider.CreateScope();
                var service = ActivatorUtilities.CreateInstance<UnpaidTicketOrderCancellationService>(scope.ServiceProvider);
                Task Cancel() => service.CancelAsync(cancelOrder, "Wave 2", actor);
                if (!same || !payFirst) await Cancel();
                else Assert.Equal("ORDER_NOT_UNPAID",
                    (await Assert.ThrowsAsync<OrderCancellationRejectedException>(Cancel)).ReasonCode);
            }
        }

        using var observer = f.Open();
        var label = $"{operation}-{(payFirst ? "payFirst" : "payLast")}-{(same ? "same" : "different")}";
        await PaymentRace.Run(observer, label, Pay, Compete, payFirst, same, cancelled);

        var rows = await f.Issuance(buyer);
        Assert.Equal(same && cart != null ? 2 : 1, rows.Length);
        var paid = Assert.Single(rows, x => x.OrderId == order);
        Assert.Equal(before.PassId, paid.PassId);
        Assert.Equal(before.Amount, paid.Amount);
        Assert.Equal(cancelled ? "Cancel" : "Paid", paid.OrderState);
        Assert.Equal(paid.OrderState, paid.ItemState);
        Assert.Equal(cancelled ? "Cancelled" : "Active", paid.Status);
        Assert.Equal(cancelled ? 2 : 0, await f.AuditCount(order));
        if (!cancelled) await f.CheckAudit(order, actor, f.Clock.Now());
        else Assert.Null(paid.PaidAt);

        if (cart != null)
        {
            var issued = Assert.Single(await f.Issuance(other), x => x.OrderId != order);
            Assert.NotEqual(before.PassId, issued.PassId);
            Assert.Equal("Paid", issued.OrderState);
            Assert.Equal("SINGLE", issued.PlanCode);
        }
        else if (operation == "entry")
        {
            await AssertEntryTicket(admission, entry, admission.Pass.Id);
            var row = Assert.Single(await f.Issuance(other));
            Assert.Equal(admission.Pass.Id, row.CurrentId);
            Assert.Equal(same ? "Paid" : "UnPaid", row.CurrentPayment);
        }
        else if (!same)
        {
            var row = Assert.Single(await f.Issuance(other));
            Assert.Equal("Cancel", row.OrderState);
            Assert.Equal("Cancel", row.ItemState);
            Assert.Equal("Cancelled", row.Status);
            Assert.Equal(2, await f.AuditCount(cancelOrder));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Payment_09_15_05_14_ShouldRemoveXeOnAbort(bool timeout)
    {
        await using var f = new TicketSqlFixture();
        using var observer = f.Open();
        using var a = f.Open();
        using var b = f.Open();
        var xe = new PaymentLockEvents(observer, timeout ? "timeout" : "exception");
        var error = await Record.ExceptionAsync(async () =>
        {
            try
            {
                await xe.Start(a.ServerProcessId, b.ServerProcessId);
                if (!timeout) throw new InvalidOperationException("simulated abort");
                await Task.Delay(Timeout.InfiniteTimeSpan).WaitAsync(TimeSpan.FromMilliseconds(100));
            }
            finally { await xe.Remove(); }
        });
        if (timeout) Assert.IsType<TimeoutException>(error);
        else Assert.Equal("simulated abort", Assert.IsType<InvalidOperationException>(error).Message);
    }
}

// Stop each connection immediately before the owner SELECT. Stop the winner again
// at the following command, while it holds the root but no later business locks.
internal sealed class PaymentRace : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private readonly ManualResetEventSlim start = new();
    private readonly ManualResetEventSlim release = new();
    private readonly TaskCompletionSource<int> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SqlTransaction? root;
    private readonly List<string> statements = [];

    private void Observe(SqlCommand cmd, string sql)
    {
        if (root == null)
        {
            if (!sql.Contains("sdt_profile") || !sql.Contains("updlock")) return;
            root = cmd.Transaction ?? throw new InvalidOperationException("Missing root transaction");
            ready.SetResult(cmd.Connection!.ServerProcessId);
            if (!start.Wait(Limit)) throw new TimeoutException("Start owner");
        }
        else if (root == cmd.Transaction && held.TrySetResult() && !release.Wait(Limit))
            throw new TimeoutException("Release owner");
        if (root == cmd.Transaction) statements.Add(sql);
    }

    private async Task Invoke(Func<Task> body)
    {
        using var trace = new PaymentLockSqlTests.PaymentTrace { OnCommand = Observe };
        await body();
    }

    private static async Task Until(Task signal, Task worker)
    {
        if (await Task.WhenAny(signal, worker).WaitAsync(Limit) == worker) await worker;
        await signal.WaitAsync(Limit);
    }

    public static async Task Run(SqlConnection db, string label, Func<Task> pay, Func<Task> compete,
        bool payFirst, bool same, bool cancelled)
    {
        using var first = new PaymentRace();
        using var second = new PaymentRace();
        var xe = new PaymentLockEvents(db, label);
        var winner = Task.Run(() => first.Invoke(payFirst ? pay : compete));
        var waiter = Task.Run(() => second.Invoke(payFirst ? compete : pay));
        int a = 0, b = 0;
        try
        {
            try
            {
                await Until(first.ready.Task, winner);
                await Until(second.ready.Task, waiter);
                a = await first.ready.Task;
                b = await second.ready.Task;
                Assert.NotEqual(a, b);
                await xe.Start(a, b);
                first.start.Set();
                await Until(first.held.Task, winner);
                second.release.Set();
                second.start.Set();
                if (same)
                {
                    await xe.WaitForRoot(a, b);
                    Assert.False(waiter.IsCompleted);
                }
                else
                {
                    await waiter.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.False(winner.IsCompleted);
                    xe.Record("Different owner finished before release");
                }
            }
            finally
            {
                first.start.Set();
                second.start.Set();
                first.release.Set();
                second.release.Set();
                await Task.WhenAll(winner, waiter).WaitAsync(TimeSpan.FromSeconds(40));
            }
            await xe.Verify(a, b, payFirst, same);
            var sql = (payFirst ? first : second).statements;
            Assert.DoesNotContain(sql, s => s.Contains("sp_getapplock") || s.Contains("attendance-calendar"));
            Assert.Equal(new[] { "sdt_profile", "orders", "order_items" }, sql.Where(s => s.Contains("updlock"))
                .Select(s => s.Split("from dbo.")[1].Split(' ')[0]).ToArray());
            Assert.DoesNotContain(sql, s => s.Contains("sdt_ticket_pass") && s.Contains("updlock"));
            Assert.Equal(cancelled ? 0 : 1, sql.Count(s => s.StartsWith("update dbo.orders ")));
            Assert.Equal(cancelled ? 0 : 1, sql.Count(s => s.StartsWith("update dbo.order_items ")));
        }
        finally { await xe.Remove(); }
    }

    public void Dispose()
    {
        start.Dispose();
        release.Dispose();
    }
}

internal sealed class PaymentLockEvents(SqlConnection observer, string label)
{
    private readonly Guid runId = Guid.NewGuid();
    private string Name => $"GymWave2_{runId:N}";
    private string Folder => Path.Combine(Path.GetTempPath(), "GymWave2", label, runId.ToString("D"));
    private static string Script(string suffix, [CallerFilePath] string source = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "doc", "spec",
            "ticket_purchasable", "SQL", $"09-test-lock-events{suffix}.sql"));

    public void Record(string message) =>
        File.AppendAllText(Path.Combine(Folder, "summary.txt"), $"{DateTime.UtcNow:O} {message}\n");

    public async Task Start(int a, int b)
    {
        Directory.CreateDirectory(Folder);
        Record($"Starting {Name} first={a} second={b}");
        await observer.ExecuteAsync(Script(""), new { RunId = runId, FirstSpid = a, SecondSpid = b });
        Assert.Equal(1, await observer.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.dm_xe_sessions WHERE name=@Name", new { Name }));
    }

    public async Task Remove()
    {
        // A separate connection can also clean up after a broken observer.
        using var cleanup = new SqlConnection(Environment.GetEnvironmentVariable("TEST_DB_CONNECTION"));
        var count = await cleanup.QuerySingleAsync<int>(Script("-cleanup"), new { RunId = runId });
        if (Directory.Exists(Folder)) Record($"Residual={count}");
        Assert.Equal(0, count);
    }

    public async Task WaitForRoot(int first, int second)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(8))
        {
            var wait = await observer.QueryFirstOrDefaultAsync<string>("""
                SELECT CONCAT(r.wait_type,' ',r.wait_resource,' blocker=',r.blocking_session_id)
                FROM sys.dm_exec_requests r JOIN sys.dm_tran_locks l ON l.request_session_id=r.session_id
                JOIN sys.partitions p ON p.hobt_id=l.resource_associated_entity_id
                WHERE r.session_id=@second AND r.blocking_session_id=@first AND r.wait_type LIKE 'LCK[_]M[_]%'
                  AND l.resource_database_id=DB_ID() AND l.request_status IN ('WAIT','CONVERT')
                  AND p.object_id=OBJECT_ID('dbo.sdt_profile')
                """, new { first, second });
            if (wait != null)
            {
                Record("Root wait " + wait);
                return;
            }
            await Task.Delay(25);
        }
        throw new TimeoutException("No sdt_profile lock wait on the first connection");
    }

    private sealed record Lock(long Sequence, int Spid, long Tx, string Table, string Mode, bool Acquired);

    public async Task Verify(int first, int second, bool payFirst, bool same)
    {
        // Wait for the one-second XE dispatch interval after both workers have returned.
        await Task.Delay(1500);
        var data = await observer.QuerySingleAsync<(string Xml, long Dropped)>("""
            SELECT t.target_data, CONVERT(bigint,s.dropped_event_count)
            FROM sys.dm_xe_sessions s JOIN sys.dm_xe_session_targets t ON s.address=t.event_session_address
            WHERE s.name=@Name AND t.target_name='ring_buffer'
            """, new { Name });
        var path = Path.Combine(Folder, "events.xml");
        await File.WriteAllTextAsync(path, data.Xml);
        var ring = XElement.Load(path);
        Assert.Equal(0L, data.Dropped);
        Assert.Equal("0", (string?)ring.Attribute("truncated"));
        Assert.Equal("0", (string?)ring.Attribute("droppedCount"));
        Assert.Equal((int)ring.Attribute("totalEventsProcessed")!, ring.Elements("event").Count());
        var tables = (await observer.QueryAsync<(long Id, string Table)>("""
            SELECT hobt_id,OBJECT_NAME(object_id) FROM sys.partitions WHERE hobt_id<>0
            """)).ToDictionary(x => x.Id, x => x.Table);
        var locks = new List<Lock>();
        var database = await observer.ExecuteScalarAsync<int>("SELECT DB_ID()");
        foreach (var e in ring.Elements("event"))
        {
            if ((string?)e.Attribute("name") == "xml_deadlock_report")
            {
                Assert.DoesNotContain(e.Descendants("process"), p =>
                    ((int?)p.Attribute("spid") == first || (int?)p.Attribute("spid") == second)
                    && ((int?)p.Attribute("currentdb") ?? database) == database);
                continue;
            }
            string Field(string key, string part = "value") =>
                e.Elements().Single(x => (string?)x.Attribute("name") == key).Element(part)!.Value;
            var table = Field("resource_type", "text") == "APPLICATION" ? "APPLICATION"
                : tables.GetValueOrDefault(long.Parse(Field("associated_object_id")), "");
            if (table.Length == 0) continue;
            locks.Add(new(long.Parse(Field("event_sequence")), int.Parse(Field("session_id")),
                long.Parse(Field("transaction_id")), table, Field("mode", "text"),
                (string?)e.Attribute("name") == "lock_acquired"));
        }
        var ordered = locks.OrderBy(x => x.Sequence).ToArray();
        foreach (var item in ordered) Record(item.ToString());
        Lock Owner(int spid) => ordered.First(x => x.Spid == spid && x.Acquired &&
            x.Table == "sdt_profile" && x.Mode is "U" or "RS_U" or "X");
        var a = Owner(first);
        var b = Owner(second);
        Assert.True(a.Sequence < b.Sequence);
        foreach (var owner in new[] { a, b })
            Assert.Contains(ordered, x => x.Tx == owner.Tx && !x.Acquired &&
                x.Table == owner.Table && x.Sequence > owner.Sequence);
        var pay = payFirst ? a : b;
        var acquired = ordered.Where(x => x.Tx == pay.Tx && x.Acquired).ToArray();
        Assert.DoesNotContain(acquired, x => x.Table == "APPLICATION");
        var writes = acquired.Where(x => x.Mode is "U" or "RS_U" or "X" or "RX_X")
            .Select(x => x.Table).Distinct().ToArray();
        Assert.Equal(new[] { "sdt_profile", "orders", "order_items" }, writes);
        Record($"Payment tx={pay.Tx} same={same} order={string.Join(" -> ", writes)} deadlocks=0");
    }
}
