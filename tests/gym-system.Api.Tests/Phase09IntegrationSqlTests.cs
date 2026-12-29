using System.Reflection;
using Dapper;
using gym_system.Application.ClassAttendanceProcessing;
using gym_system.Application.DevicesUseCase;
using gym_system.Application.MembersUseCase.Commands.RegisterMember;
using gym_system.Domain.Entities.Devices;
using gym_system.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace gym_system.Api.Tests;

public sealed partial class CreditReservationSqlTests
{
    // Fixture.Initialize always seeds a synthetic order. Bind the real purchase to its cleanup lists instead.
    private static async Task BindPurchase09(Fixture f, string user, int pass)
    {
        using var db = f.Tickets.Open();
        Assert.Equal(f.Tickets.Marker, await db.QuerySingleAsync<string>(
            "SELECT usr_name FROM dbo.users WHERE usr_id=@user", new { user }));
        var owners = (HashSet<string>)typeof(Fixture).GetField("ownedStudents", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(f)!;
        owners.Add(user);
        typeof(Fixture).GetProperty(nameof(Fixture.Student))!.SetValue(f, user);
        typeof(Fixture).GetProperty(nameof(Fixture.Pass))!.SetValue(f, await f.Tickets.Pass(pass));
        var settings = f.Tickets.Provider.GetRequiredService<ClassProcessingSettings>();
        settings.Enabled = true;
        settings.StartDate = f.Tickets.Clock.Today();
        await f.AddContext(f.Now.AddMinutes(-5));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Integration_09_01_02_13_ShouldEnterAndCollectOnce(bool registration)
    {
        await using var f = new Fixture();
        var t = f.Tickets;
        t.Clock.Value = new DateTime(2099, 9, 6, 10, 0, 0);
        var plan = await t.AddPlan();
        string user;
        if (registration)
        {
            using var scope = t.Provider.CreateScope();
            var result = await scope.ServiceProvider.GetRequiredService<RegisterMemberHandler>().Handle(new()
            {
                Members = [new() { Name = t.Marker, Phone = t.NewPhone() }],
                OperatorId = await t.Operator("Admin"),
                TicketPurchase = new() { TicketPlanKindId = plan, PaymentStatus = PaymentState.UnPaid }
            });
            user = Assert.Single(result.MemberIds);
            t.TrackUser(user);
        }
        else
        {
            user = await t.AddStudent();
            await t.Buy(t.Cart(user, plan));
        }
        var row = Assert.Single(await t.Issuance(user));
        row.Verify(user, row.OrderId, plan, PaymentState.UnPaid, f.Now);
        await BindPurchase09(f, user, row.PassSn!.Value);
        var entry = await Enter(f);
        Assert.Equal(row.PassId, await AttendancePass(f));
        t.Clock.Value = f.Now.AddMinutes(1);
        await t.CollectOriginal(user, row.OrderId);
        var after = Assert.Single(await t.Issuance(user));
        Assert.Equal((row.PassId, row.Start, row.End, row.Status), (after.PassId, after.Start, after.End, after.Status));
        await AssertEntryTicket(f, entry, f.Pass.Id);
    }

    [Fact]
    public async Task Integration_09_02_03_01_ShouldKeepQueueAcrossPaymentAndEntry()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS", orderCreatedAt: new DateTime(2099, 8, 7));
        var t = f.Tickets;
        var plan = await t.AddPlan();
        // Reverse identity order so sorting by payment time or pass_sn alone cannot pass.
        var c = await t.SeedPass(f.Student, plan, orderCreatedAt: f.Now.AddHours(-1));
        var b = await t.SeedPass(f.Student, plan, orderCreatedAt: f.Now.AddHours(-2), paymentState: PaymentState.UnPaid);
        Assert.Equal(f.Pass.Id, await Reconcile(f));
        await using var host = new StudentQueryScenario(t.Clock);
        using var client = host.Client(await t.Operator());
        (await client.StudentsPage(t.Marker)).OnlyStudent(f.Student);
        await t.CollectOriginal(f.Student, await t.OrderId(b));
        Assert.Empty((await client.StudentsPage(t.Marker)).Rows());
        Assert.Equal(f.Pass.Id, await Reconcile(f));
        using var db = t.Open();
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE dbo.sdt_ticket_pass SET valid_sdate=DATEADD(day,-30,@today),valid_edate=DATEADD(day,-1,@today)
            WHERE owner_id=@Student AND pass_sn=@Sn
            """, new { f.Student, f.Pass.Sn, today = f.Now.Date }));
        Assert.Equal(b.Id, await Reconcile(f));
        await Enter(f);
        Assert.Equal(b.Id, await AttendancePass(f));
        Assert.Equal("UnActive", (await t.Pass(c.Sn)).Status);
        Assert.Equal(b.Id, (await client.StudentsPage(t.Marker, "PaymentStates=Paid")).OnlyStudent(f.Student)
            .Field("currentPassId").GetString());
    }

    [Fact]
    public async Task Integration_09_03_05_03_ShouldSettleThreeSinglesAndCollectAfterFirst()
    {
        await using var f = new Fixture();
        var t = f.Tickets;
        t.Clock.Value = new DateTime(2099, 9, 6, 10, 0, 0);
        var user = await t.AddStudent();
        var order = await PaymentSqlTests.Singles(t, user, false);
        var rows = (await t.Issuance(user)).OrderBy(x => x.PassSn).ToArray();
        Assert.Equal(3, rows.Length);
        Assert.All(rows, x => Assert.Equal(900m, x.Amount));
        await BindPurchase09(f, user, rows[0].PassSn!.Value);
        var end = f.Now.AddMinutes(55);
        await f.AddContext(end.AddMinutes(5));
        await f.AddContext(end.AddMinutes(70));
        await f.FixAttendance();
        using var db = t.Open();
        foreach (var minutes in new[] { 0, 16, 65, 81, 141 })
        {
            t.Clock.Value = end.AddMinutes(minutes);
            await f.RunCoordinator();
            if (minutes != 0) continue;
            Assert.Equal("Depleted", (await t.Pass(f.Pass.Sn)).Status);
            await t.CollectOriginal(user, order);
            Assert.Equal("Depleted", (await t.Pass(f.Pass.Sn)).Status);
        }
        await f.RunCoordinator();
        var used = await db.QueryAsync<string>("""
            SELECT pass_id FROM dbo.sdt_ticket_usage_log WHERE attendance_sn IN @ids ORDER BY usage_sn
            """, new { ids = f.Contexts.Select(x => x.Attendance).ToArray() });
        Assert.Equal(rows.Select(x => x.PassId), used);
        Assert.All(await t.Issuance(user), x => Assert.Equal(("Paid", "Depleted"), (x.ItemState, x.Status)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Integration_09_04_03_05_ShouldPreferUnpaidDirectRenewal(bool depleted)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(depleted ? "PACK" : "M_PASS");
        var t = f.Tickets;
        var older = await t.SeedPass(f.Student, await t.AddPlan(), orderCreatedAt: f.Now.AddMinutes(-3));
        var direct = await t.SeedPass(f.Student, await t.AddPlan(), source: f.Pass.Sn,
            orderCreatedAt: f.Now.AddMinutes(-2), paymentState: PaymentState.UnPaid);
        if (depleted)
        {
            await f.FixAttendance();
            await f.AdvanceToSettlement(1);
            await f.RunCoordinator();
        }
        else t.Clock.Value = f.Pass.End!.Value.Date.AddDays(1);
        Assert.Equal(direct.Id, await Reconcile(f));
        Assert.Equal(f.Now.Date, (await t.Pass(direct.Sn)).Start);
        Assert.Equal("UnActive", (await t.Pass(older.Sn)).Status);
        await AssertUnpaid(f, direct);
    }

    [Fact]
    public async Task Integration_09_05_04_09_ShouldReplaySettlementAndRevalidate()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var end = f.Now.AddMinutes(55);
        await f.AddContext(end.AddMinutes(5));
        await f.FixAttendance();
        await f.AddGateEvent(2, end.AddSeconds(-1));
        f.Tickets.Clock.Value = end;
        var next = await f.Tickets.SeedPass(f.Student, await f.Tickets.AddPlan(), source: f.Pass.Sn,
            orderCreatedAt: end, paymentState: PaymentState.UnPaid);
        var gate = new ManualCommand(() => TurnstileCommandResult.Accepted(false));
        var request = Guid.NewGuid();
        Assert.True((await f.ExecuteManualGate(gate, GateDirection.Entry, request)).Succeeded);
        Assert.True((await f.ExecuteManualGate(gate, GateDirection.Entry, request)).Replayed);
        await f.RunCoordinator();
        Assert.Equal(1, gate.Calls);
        Assert.Equal(1, await f.UsageCount());
        Assert.Equal("Depleted", (await f.Tickets.Pass(f.Pass.Sn)).Status);
        Assert.Equal(next.Id, await AttendancePass(f, 1));
        Assert.Equal(next.Id, Assert.Single(await f.Tickets.Issuance(f.Student), r => r.Status == "Active").CurrentId);
        await AssertUnpaid(f, next);
    }

    [Fact]
    public async Task Integration_09_06_06_02_ShouldPromoteAndRemoveDebtWithAudit()
    {
        await using var t = new TicketSqlFixture();
        var user = await t.AddStudent();
        var plan = await t.AddPlan();
        var order = await t.Buy(t.Cart(user, plan));
        var original = Assert.Single(await t.Issuance(user));
        var queued = await t.SeedPass(user, plan);
        var actor = await t.Operator();
        await using var list = new StudentQueryScenario(t.Clock);
        using var query = list.Client(actor);
        (await query.StudentsPage(t.Marker)).OnlyStudent(user);
        await using var host = new CancellationHost(t.Clock);
        using var client = host.Client(actor);
        using var response = await client.Cancel(order);
        Assert.Equal(204, (int)response.StatusCode);
        var rows = await t.Issuance(user);
        var cancelled = Assert.Single(rows, x => x.PassId == original.PassId);
        Assert.Equal(("Cancel", "Cancel", "Cancelled"), (cancelled.OrderState, cancelled.ItemState, cancelled.Status));
        Assert.Equal(queued.Id, Assert.Single(rows, x => x.Status == "Active").CurrentId);
        Assert.Empty((await query.StudentsPage(t.Marker)).Rows());
        using var db = t.Open();
        Assert.Equal((2, 1), await db.QuerySingleAsync<(int, int)>("""
            SELECT COUNT(*),COUNT(DISTINCT batch_id) FROM dbo.order_audit_logs
            WHERE orders_sn=CONVERT(nvarchar(50),@OrderSn) AND operator_id=@actor
              AND old_value='UnPaid' AND new_value='Cancel' AND remark=N'櫃台誤購'
            """, new { original.OrderSn, actor }));
    }

    [Theory]
    [InlineData("used")]
    [InlineData("renewal")]
    [InlineData("unknown")]
    public async Task Integration_09_07_06_04_ShouldKeepWholeDebtOnRejection(string evidence)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS", paymentState: PaymentState.UnPaid);
        var t = f.Tickets;
        var order = await t.OrderId(f.Pass);
        var code = "ORDER_USAGE_REVIEW_REQUIRED";
        if (evidence == "used")
        {
            await Enter(f);
            f.Tickets.Clock.Value = f.Now.AddSeconds(1);
            Assert.True((await f.ExecuteManualGate(new ManualCommand(() => TurnstileCommandResult.Accepted(false)),
                GateDirection.Exit)).Succeeded);
            code = "ORDER_TICKET_USED";
        }
        else if (evidence == "renewal")
        {
            await t.SeedPass(f.Student, await t.AddPlan(), source: f.Pass.Sn);
            code = "ORDER_RENEWAL_BOUND";
        }
        else await f.AddGateEvent(1, f.Now);
        await using var host = new CancellationHost(t.Clock);
        using var client = host.Client(await t.Operator());
        await t.Reject(client, f.Student, order, code);
        await AssertUnpaid(f, f.Pass);
    }

    [Fact]
    public async Task Integration_09_08_05_08_ShouldCollectDelistedWithoutRestoringAccess()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS", paymentState: PaymentState.UnPaid);
        var t = f.Tickets;
        var row = Assert.Single(await t.Issuance(f.Student));
        using var db = t.Open();
        Assert.Equal(2, await db.ExecuteAsync("""
            UPDATE dbo.users SET usr_active=0 WHERE usr_id=@Student AND usr_name=@Marker;
            UPDATE dbo.ticket_plan_kind SET ticket_plan_kind_default_is_active='N' WHERE ticket_plan_kind_code=@PlanCode
            """, new { f.Student, t.Marker, row.PlanCode }));
        var actor = await t.Operator("Staff");
        await using var list = new StudentQueryScenario(t.Clock);
        using var client = list.Client(await t.Operator());
        (await client.StudentsPage(t.Marker)).OnlyStudent(f.Student);
        await t.Pay(row.OrderId, actor);
        var paid = Assert.Single(await t.Issuance(f.Student));
        Assert.Equal(("Paid", "Paid", row.Amount, row.ItemAmount), (paid.OrderState, paid.ItemState, paid.Amount, paid.ItemAmount));
        Assert.Empty((await client.StudentsPage(t.Marker)).Rows());
        Assert.False(await db.QuerySingleAsync<bool>("SELECT usr_active FROM dbo.users WHERE usr_id=@Student", new { f.Student }));
        await AssertGateDenial(f, "GYM_ACCOUNT_INACTIVE");
    }

    [Theory]
    [InlineData("pay")]
    [InlineData("cancel")]
    [InlineData("audit")]
    public Task Integration_09_09_06_11_ShouldSerializeOrRollBack(string first)
    {
        var race = new CancellationConcurrencySqlTests();
        return first == "audit" ? race.Cancel_06_10_06_23_ShouldUndoFailedWriteAndUnlock(first)
            : race.Cancel_06_11_05_15_ShouldSerializePaymentAndRepeat(first);
    }

    [Fact]
    public async Task Integration_09_10_02_09_ShouldPreservePaidAdmissionDebitRetryAndExit()
    {
        var purchases = new TicketPurchaseIssuanceSqlTests();
        await purchases.Purchase_02_04_ShouldActivatePaidMonthly_WhenPurchased(false);
        await purchases.Purchase_02_09_ShouldRejectWithoutWrites_WhenIneligible("NEW_ONLY", PaymentState.Paid);
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.FixAttendance();
        await f.AdvanceToSettlement(1);
        await f.RunCoordinator();
        await f.RunCoordinator();
        Assert.Equal(1, await f.UsageCount());
        Assert.Equal("Depleted", (await f.Tickets.Pass(f.Pass.Sn)).Status);
        var exit = await f.ExecuteManualGate(new ManualCommand(() => TurnstileCommandResult.Accepted(false)), GateDirection.Exit);
        Assert.True(exit.Succeeded, exit.Code);
        Assert.Equal(1, await f.UsageCount());
    }

    [Fact]
    public Task Deployment_09_12_09_11_ShouldStopAndRecoverWithoutLosingReceiptOrUsage() =>
        WithCredit09(PaymentState.UnPaid, true, async (f, lab) =>
        {
            var sql = Sql09("05-payment-indexes");
            Assert.Contains("DECLARE @PreviewOnly bit = 1;", sql);
            var order = await f.Tickets.OrderId(f.Pass);
            var receipt = await f.Tickets.ReadPayment(f.Student, order);
            Assert.Equal("Paid", receipt.Payment);
            var baseline = await lab.Snapshot();
            // Hide one mandatory key from the preflight at a time. No shared DDL.
            foreach (var (table, number) in new[] { ("sdt_profile", 51002), ("orders", 51003) })
            {
                var missing = sql.Replace($"OBJECT_ID(N'dbo.{table}', N'U')", "OBJECT_ID(N'dbo.missing_phase09_key', N'U')");
                Assert.NotEqual(sql, missing);
                Assert.Equal(number, (await Assert.ThrowsAsync<SqlException>(() => lab.Db.ExecuteAsync(missing))).Number);
            }
            Assert.Equal(51909, (await Assert.ThrowsAsync<SqlException>(
                () => lab.Deploy(false, "APPLIED", interrupt: true))).Number);
            await lab.Deploy(true, "SKIP");
            await lab.Deploy(false, "APPLIED");
            await lab.Deploy(true, "APPLIED");
            await lab.Deploy(false, "APPLIED");
            await lab.Deploy(false, "SKIP");
            await lab.Diagnose("Eligible");
            var indexes = (await lab.Db.QueryAsync(sql)).ToArray();
            Assert.Equal(5, indexes.Length);
            Assert.All(indexes, row => Assert.Equal("SKIP", (string)row.PlannedAction));
            Assert.Equal(baseline, await lab.Snapshot());
            Assert.Equal(receipt, await f.Tickets.ReadPayment(f.Student, order));
            Assert.Equal(1, await f.UsageCount());
            Assert.Equal(0, await f.Tickets.AuditCount(order));
        });
}
