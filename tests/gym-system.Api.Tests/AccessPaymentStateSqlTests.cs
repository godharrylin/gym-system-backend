using Dapper;
using gym_system.Application.ClassAttendanceProcessing;
using gym_system.Application.DevicesUseCase;
using gym_system.Application.TicketsUseCase.Services;
using gym_system.Domain.ClassAttendanceProcessing;
using gym_system.Domain.Entities.Devices;
using gym_system.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace gym_system.Api.Tests;

// Share the isolated schedule, clock, gate and cleanup of CreditReservationSqlTests.
public sealed partial class CreditReservationSqlTests
{
    private static readonly DateTime Start = new(2099, 9, 6, 18, 40, 0);

    [Theory]
    [InlineData("future", "CLASS_NO_USABLE_TICKET")]
    [InlineData("Expire", "CLASS_NO_USABLE_TICKET")]
    [InlineData("Depleted", "CLASS_NO_USABLE_TICKET")]
    [InlineData("Cancelled", "CLASS_NO_USABLE_TICKET")]
    public async Task Access_04_03_ShouldNotDispatch_WhenPassUnavailable(string state, string code)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(paymentState: PaymentState.UnPaid);
        using var db = f.Tickets.Open();
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE dbo.sdt_ticket_pass SET valid_status=@status,
              valid_sdate=CASE WHEN @state='future' THEN DATEADD(day,1,@today)
                               WHEN @state='Expire' THEN DATEADD(day,-30,@today) ELSE valid_sdate END,
              valid_edate=CASE WHEN @state='Expire' THEN DATEADD(day,-1,@today) ELSE valid_edate END,
              credits_remaining=CASE WHEN @state='Depleted' THEN 0 ELSE credits_remaining END
            WHERE pass_sn=@Sn AND owner_id=@Student
            """, new { status = state == "future" ? "Active" : state, state, today = f.Now.Date, f.Pass.Sn, f.Student }));
        await AssertGateDenial(f, code);
    }

    [Theory]
    [InlineData("device", "DEVICE_AUTHORIZATION_CHANGED")]
    [InlineData("schedule", "CLASS_WINDOW_CLOSED")]
    [InlineData("capacity", "CLASS_PREPARATION_REJECTED")]
    public async Task Access_04_05_ShouldNotDispatch_WhenUnpaidEntryBlocked(string obstacle, string code)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(paymentState: PaymentState.UnPaid, startOffsetMinutes: obstacle == "schedule" ? 11 : -5);
        if (obstacle == "capacity")
            Assert.True((await f.Reserve(await f.AddContext(f.Now.AddHours(2)))).Created);
        await AssertGateDenial(f, code);
        await AssertUnpaid(f, f.Pass);
    }

    private static async Task AssertGateDenial(Fixture f, string expectedCode)
    {
        // ExecuteGate supplies an unregistered session and a command client that fails on dispatch.
        var result = await f.ExecuteGate();
        Assert.False(result.Succeeded);
        Assert.Equal(expectedCode, result.Code);
        using var db = f.Tickets.Open();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM dbo.device_record WHERE usr_id=@Student AND direction=1
              AND (is_success=1 OR affects_presence=1 OR outcome='Succeeded')
            """, new { f.Student }));
    }

    private static async Task AssertUnpaid(Fixture f, SqlPassState pass)
    {
        using var db = f.Tickets.Open();
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM dbo.orders o JOIN dbo.order_items i ON i.orders_sn=o.orders_sn
            WHERE o.orders_sn=@OrderSn AND i.order_items_sn=@ItemSn AND o.orders_buyer_id=@Student
              AND o.orders_overall_payment_state='UnPaid' AND i.order_items_payment_state='UnPaid'
              AND i.order_items_paid_at IS NULL AND o.orders_actual_amount=100
            """, new { pass.OrderSn, pass.ItemSn, f.Student }));
    }

    private static async Task SetPair(Fixture f, SqlPassState pass, string? header, string item)
    {
        using var db = f.Tickets.Open();
        using var tx = db.BeginTransaction();
        var keys = new { header, item, pass.OrderSn, pass.ItemSn, f.Tickets.Marker };
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE dbo.orders SET orders_overall_payment_state=@header
            WHERE orders_sn=@OrderSn AND orders_buyer_name=@Marker
            """, keys, tx));
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE dbo.order_items SET order_items_payment_state=@item,
                order_items_paid_at=CASE WHEN @item='Paid' THEN order_items_paid_at END
            WHERE orders_sn=@OrderSn AND order_items_sn=@ItemSn AND order_items_name=@Marker
            """, keys, tx));
        tx.Commit();
    }

    private static async Task<Guid> Enter(Fixture f)
    {
        var request = await f.AddGateEvent(1, f.Now, "Requested");
        var preparation = await f.Prepare(request);
        Assert.True(preparation.Allowed, preparation.Code);
        Assert.Null((await f.CompleteGate(request, "Succeeded")).Code);
        return request;
    }

    private static async Task<string?> AttendancePass(Fixture f, int index = 0)
    {
        using var db = f.Tickets.Open();
        return await db.QuerySingleAsync<string?>("""
            SELECT sdt_att_record_ticket_id FROM dbo.sdt_att_record
            WHERE user_id=@Student AND sdt_att_record_sn=@Attendance
            """, new { f.Student, f.Contexts[index].Attendance });
    }

    private static async Task<string?> Reconcile(Fixture f) =>
        (await f.Tickets.Transaction(sp => sp.GetRequiredService<ICurrentTicketService>()
            .ReconcileAsync(f.Student, f.Now, f.Tickets.Marker)))?.TicketId;

    [Theory]
    [InlineData("Paid", "UnPaid")]
    [InlineData("UnPaid", "Paid")]
    [InlineData("Cancel", "Cancel")]
    [InlineData("PartialPaid", "Paid")]
    [InlineData(null, "Paid")]
    public async Task Access_04_03_ShouldDenyEntryAndConfirmation_WhenPaymentPairInvalid(string? header, string item)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await SetPair(f, f.Pass, header, item);
        var request = await f.AddGateEvent(1, f.Now, "Requested");
        var result = await f.Prepare(request);
        Assert.False(result.Allowed);
        Assert.Equal("CLASS_NO_USABLE_TICKET", result.Code);
        await f.CompleteGate(request, "Failed");
        await f.AddGateEvent(1, f.Now.AddSeconds(1));
        f.Tickets.Clock.Value = f.Now.AddMinutes(6);
        Assert.Equal("ATTENDANCE_INELIGIBLE", (await f.Confirm()).Code);
        Assert.Empty(await f.Holds());
        Assert.Equal(0, await f.UsageCount());
    }

    [Fact]
    public async Task Access_04_03_ShouldRejectNullItem_WhenHeaderIsPaid()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        using var db = f.Tickets.Open();
        // The current schema rejects NULL before the service can read it.
        var error = await Assert.ThrowsAsync<SqlException>(() => db.ExecuteAsync("""
            UPDATE dbo.order_items SET order_items_payment_state=NULL
            WHERE order_items_sn=@ItemSn AND orders_sn=@OrderSn AND order_items_name=@Marker
            """, new { f.Pass.ItemSn, f.Pass.OrderSn, f.Tickets.Marker }));
        Assert.Equal(515, error.Number);
        Assert.Contains("order_items_payment_state", error.Message);
    }

    [Theory]
    [InlineData("Paid", "UnPaid")]
    [InlineData("UnPaid", "Paid")]
    [InlineData("Cancel", "Cancel")]
    [InlineData("PartialPaid", "Paid")]
    [InlineData(null, "Paid")]
    public async Task Settlement_04_03_ShouldKeepCredit_WhenFixedPaymentPairInvalid(string? header, string item)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.FixAttendance();
        await SetPair(f, f.Pass, header, item);
        await f.AdvanceToSettlement(1);
        var result = await f.Tickets.Transaction(sp => f.SettleIn(sp));
        Assert.Equal("NeedsReview", result.State);
        Assert.Equal(0, await f.UsageCount());
        Assert.Equal(1, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
    }

    [Theory]
    [InlineData(-10, false)]
    [InlineData(10, false)]
    [InlineData(9, true)]
    [InlineData(11, true)]
    [InlineData(11, false)]
    public async Task Attendance_04_08_ShouldUseInclusiveCreationCutoff_WhenConfirmationDelayed(int offset, bool collected)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(paymentState: PaymentState.UnPaid,
            orderCreatedAt: Start.AddMinutes(offset), at: Start, startOffsetMinutes: 0);
        await f.AddGateEvent(1, Start);
        if (collected) await f.Tickets.Collect(f.Pass, Start.AddMinutes(50));
        f.Tickets.Clock.Value = Start.AddMinutes(51);
        var result = await f.Confirm();
        if (offset > 10)
        {
            Assert.Equal("NeedsReview", result.State);
            Assert.Equal("TICKET_CREATED_AFTER_CUTOFF", result.Code);
            Assert.Empty(await f.Holds());
            Assert.Null(await AttendancePass(f));
            return;
        }
        Assert.Equal("ATTENDANCE_CONFIRMED", result.Code);
        Assert.Equal(f.Pass.Id, await AttendancePass(f));
        Assert.Equal(CreditReservationState.Fixed, Assert.Single(await f.Holds()).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Settlement_04_08_ShouldHonorOriginalCutoff_WhenCollectedAfterClassStarted(bool createdLate)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(at: Start, startOffsetMinutes: 0);
        await f.AddGateEvent(1, Start);
        f.Tickets.Clock.Value = Start.AddMinutes(11);
        Assert.Equal(1, await f.RunCoordinator());
        Assert.Equal(CreditReservationState.Fixed, Assert.Single(await f.Holds()).State);
        // Isolate B from A. Model a late payment or an inconsistent order discovered after fixation.
        using var db = f.Tickets.Open();
        var keys = new { f.Pass.OrderSn, f.Pass.ItemSn, created = Start.AddMinutes(createdLate ? 11 : 10),
            paid = Start.AddMinutes(50) };
        Assert.Equal(1, await db.ExecuteAsync("UPDATE dbo.orders SET orders_create_dt=@created WHERE orders_sn=@OrderSn", keys));
        Assert.Equal(1, await db.ExecuteAsync("UPDATE dbo.order_items SET order_items_paid_at=@paid WHERE order_items_sn=@ItemSn", keys));
        await f.AdvanceToSettlement(1);
        var result = await f.Tickets.Transaction(sp => f.SettleIn(sp));
        Assert.Equal(createdLate ? "NeedsReview" : "Completed", result.State);
        Assert.Equal(createdLate ? 0 : 1, await f.UsageCount());
    }

    [Theory]
    [InlineData(PaymentState.Paid)]
    [InlineData(PaymentState.UnPaid)]
    public async Task Pack_04_08_ShouldConsumeExactlyOnce_WhenManualAndWorkerRace(PaymentState state)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(paymentState: state, remaining: 2);
        await Enter(f);
        f.Tickets.Clock.Value = f.Now.AddMinutes(6);
        Assert.Equal(1, await f.RunCoordinator());
        Assert.Equal(f.Pass.Id, await AttendancePass(f));
        Assert.Equal(CreditReservationState.Fixed, Assert.Single(await f.Holds()).State);
        await f.AdvanceToSettlement(1);
        var results = await Task.WhenAll(f.Tickets.Transaction(sp => f.SettleIn(sp, "Manual")),
            f.Tickets.Transaction(sp => f.SettleIn(sp)));
        Assert.Single(results, x => x.Code == "CLASS_SETTLED");
        Assert.Single(results, x => x.Code == "SETTLEMENT_ALREADY_CONSUMED");
        Assert.Equal("SETTLEMENT_ALREADY_CONSUMED", (await f.Tickets.Transaction(sp => f.SettleIn(sp))).Code);
        Assert.Equal(1, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
        Assert.Equal(CreditReservationState.Consumed, Assert.Single(await f.Holds()).State);
        Assert.Equal(1, await f.UsageCount());
        using var db = f.Tickets.Open();
        Assert.Equal(f.Pass.Id, await db.QuerySingleAsync<string>(
            "SELECT pass_id FROM dbo.sdt_ticket_usage_log WHERE attendance_sn=@Attendance", new { f.Contexts[0].Attendance }));
        if (state == PaymentState.UnPaid) await AssertUnpaid(f, f.Pass);
    }

    [Fact]
    public async Task Reservation_04_08_ShouldLimitConcurrentHolds_WhenUnpaidPackHasOneCredit()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(paymentState: PaymentState.UnPaid);
        var other = await f.AddContext(f.Now.AddHours(2));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Attempt(Context context)
        {
            await start.Task;
            try { return (await f.Reserve(context)).Created; }
            catch (InvalidOperationException ex) when (ex.Message == "票券可占用堂數不足。") { return false; }
        }
        var attempts = Task.WhenAll(Attempt(f.Contexts[0]), Attempt(other));
        start.SetResult();
        Assert.Single(await attempts, created => created);
        Assert.Equal(1, await f.HoldCount());
        await AssertUnpaid(f, f.Pass);
    }

    [Fact]
    public async Task Evidence_04_01_ShouldProvideNullableTicketId_WhenReadingGateSchema()
    {
        await using var tickets = new TicketSqlFixture();
        using var db = tickets.Open();
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM sys.columns
            WHERE object_id=OBJECT_ID('dbo.device_record') AND name='ticket_pass_id'
              AND TYPE_NAME(user_type_id)='nvarchar' AND max_length=100 AND is_nullable=1
            """));
    }

    private static async Task AssertEntryTicket(Fixture f, Guid request, string expected)
    {
        using var db = f.Tickets.Open();
        Assert.True(await db.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.device_record')
              AND name='ticket_pass_id'
            """) == 1, "Missing dbo.device_record.ticket_pass_id");
        Assert.Equal(expected, await db.QuerySingleAsync<string?>("""
            SELECT ticket_pass_id FROM dbo.device_record
            WHERE request_id=@request AND usr_id=@Student AND attendance_sn=@Attendance
              AND direction=1 AND is_success=1 AND outcome='Succeeded' AND affects_presence=1 AND is_simulated=0
            """, new { request, f.Student, f.Contexts[0].Attendance }));
    }

    [Theory]
    [InlineData("M_PASS", PaymentState.Paid)]
    [InlineData("M_PASS", PaymentState.UnPaid)]
    [InlineData("PACK", PaymentState.UnPaid)]
    public async Task Evidence_04_01_ShouldBindOriginalPass_WhenGateSucceeds(string type, PaymentState state)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(type, paymentState: state);
        var request = await Enter(f);
        Assert.Equal(f.Pass.Id, await AttendancePass(f));
        if (state == PaymentState.UnPaid) await AssertUnpaid(f, f.Pass);
        await AssertEntryTicket(f, request, f.Pass.Id);
    }

    [Fact]
    public async Task Access_04_02_ShouldUsePaidCurrent_WhenUnpaidCandidateExists()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS");
        var b = await f.Tickets.SeedPass(f.Student, await f.Tickets.AddPlan(), paymentState: PaymentState.UnPaid);
        await Enter(f);
        Assert.Equal(f.Pass.Id, await AttendancePass(f));
        Assert.Equal("UnActive", (await f.Tickets.Pass(b.Sn)).Status);
        using var db = f.Tickets.Open();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("""
            SELECT (SELECT COUNT(*) FROM dbo.sdt_ticket_usage_log WHERE pass_id=@Id)
                 + (SELECT COUNT(*) FROM dbo.sdt_att_record WHERE sdt_att_record_ticket_id=@Id)
                 + (SELECT COUNT(*) FROM dbo.sdt_ticket_credit_reservation WHERE pass_sn=@Sn)
            """, new { b.Id, b.Sn }));
        await AssertUnpaid(f, b);
    }

    [Fact]
    public async Task Access_04_04_ShouldKeepEarlierOrder_WhenCollectedBetweenEntries()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS");
        var b = await f.SeedExpiredTicketWithQueuedSuccessor(false);
        await SetPair(f, b, "UnPaid", "UnPaid");
        var c = await f.Tickets.SeedPass(f.Student, await f.Tickets.AddPlan(), orderCreatedAt: f.Now.AddHours(-1));
        var first = await Enter(f);
        Assert.Equal(b.Id, await AttendancePass(f));
        var before = await f.Tickets.Pass(b.Sn);
        await AssertUnpaid(f, b);
        f.Tickets.Clock.Value = f.Now.AddMinutes(1);
        var command = new ManualCommand(() => TurnstileCommandResult.Accepted(false));
        Assert.True((await f.ExecuteManualGate(command, GateDirection.Exit)).Succeeded);
        await f.Tickets.Collect(b, f.Now);
        f.Tickets.Clock.Value = f.Now.AddMinutes(1);
        var second = await Enter(f);
        var after = await f.Tickets.Pass(b.Sn);
        Assert.Equal(b.Id, await AttendancePass(f));
        Assert.Equal((before.Start, before.End, before.Remaining), (after.Start, after.End, after.Remaining));
        Assert.Equal("UnActive", (await f.Tickets.Pass(c.Sn)).Status);
        await AssertEntryTicket(f, first, b.Id);
        await AssertEntryTicket(f, second, b.Id);
    }

    [Theory]
    [InlineData("Failed", false)]
    [InlineData("Succeeded", true)]
    [InlineData("Succeeded", false)]
    public async Task Evidence_04_06_ShouldCountOnlyRealSuccess_WhenLeavingBeforeConfirmation(string outcome, bool simulated)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS", paymentState: PaymentState.UnPaid);
        var request = await f.AddGateEvent(1, f.Now, "Requested");
        var result = await f.Prepare(request);
        Assert.True(result.Allowed, result.Code);
        await f.CompleteGate(request, outcome, simulated);
        var real = outcome == "Succeeded" && !simulated;
        if (real)
        {
            f.Tickets.Clock.Value = f.Now.AddSeconds(1);
            Assert.True((await f.ExecuteManualGate(new ManualCommand(() => TurnstileCommandResult.Accepted(false)),
                GateDirection.Exit)).Succeeded);
            await AssertEntryTicket(f, request, f.Pass.Id);
        }
        using var db = f.Tickets.Open();
        Assert.Equal((outcome, simulated, real), await db.QuerySingleAsync<(string, bool, bool)>("""
            SELECT outcome,is_simulated,affects_presence FROM dbo.device_record
            WHERE request_id=@request AND direction=1 AND usr_id=@Student
            """, new { request, f.Student }));
        Assert.Equal(0, await f.UsageCount());
        await AssertUnpaid(f, f.Pass);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Evidence_04_07_ShouldKeepEntryTicket_WhenConfirmationChangesAttendance(bool replace)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS", paymentState: PaymentState.UnPaid);
        var request = await Enter(f);
        await AssertEntryTicket(f, request, f.Pass.Id);
        using var db = f.Tickets.Open();
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE dbo.sdt_ticket_pass SET valid_sdate=@start,valid_edate=@expired
            WHERE pass_sn=@Sn AND owner_id=@Student
            """, new { start = f.Now.Date.AddDays(-30), expired = f.Now.Date.AddDays(-1), f.Pass.Sn, f.Student }));
        var next = replace ? await f.Tickets.SeedPass(f.Student, await f.Tickets.AddPlan()) : null;
        f.Tickets.Clock.Value = f.Now.AddMinutes(6);
        Assert.Equal(replace ? "ATTENDANCE_CONFIRMED" : "ATTENDANCE_INELIGIBLE", (await f.Confirm()).Code);
        Assert.Equal(next?.Id, await AttendancePass(f));
        await AssertEntryTicket(f, request, f.Pass.Id);
    }

    [Theory]
    [InlineData("Paid", "UnPaid")]
    [InlineData("UnPaid", "Paid")]
    [InlineData("Cancel", "Cancel")]
    [InlineData("PartialPaid", "Paid")]
    [InlineData(null, "Paid")]
    [InlineData("Paid", "Paid")]
    public async Task Adjacent_04_10_ShouldRejectCandidate_WhenInvalidOrCreatedInFuture(string? header, string item)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var end = f.Now.AddMinutes(55);
        await f.AddContext(end.AddMinutes(5));
        await f.FixAttendance();
        await f.AddGateEvent(2, end.AddSeconds(-1));
        f.Tickets.Clock.Value = end;
        var candidate = await f.Tickets.SeedPass(f.Student, await f.Tickets.AddPlan(),
            source: f.Pass.Sn, orderCreatedAt: header == "Paid" && item == "Paid" ? end.AddMinutes(1) : end,
            paidAt: end);
        await SetPair(f, candidate, header, item);
        var request = await f.AddGateEvent(1, end, "Requested");
        var result = await f.Prepare(request);
        Assert.Null(result.SettlementItemSn);
        Assert.Equal("CLASS_NO_USABLE_TICKET", result.Code);
        Assert.False(result.Allowed);
        Assert.Equal(0, await f.UsageCount());
    }

    [Fact]
    public async Task Adjacent_04_09_ShouldRevalidateUnpaidSuccessor_WhenLastCreditSettles()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var end = f.Now.AddMinutes(55);
        await f.AddContext(end.AddMinutes(5));
        await f.FixAttendance();
        await f.AddGateEvent(2, end.AddSeconds(-1));
        f.Tickets.Clock.Value = end;
        var b = await f.Tickets.SeedPass(f.Student, await f.Tickets.AddPlan(),
            source: f.Pass.Sn, orderCreatedAt: end, paymentState: PaymentState.UnPaid);
        var command = new ManualCommand(() => TurnstileCommandResult.Accepted(false));
        var request = Guid.NewGuid();
        var entry = await f.ExecuteManualGate(command, GateDirection.Entry, request);
        Assert.True(entry.Succeeded, entry.Code);
        Assert.True((await f.ExecuteManualGate(command, GateDirection.Entry, request)).Replayed);
        Assert.Equal(1, command.Calls);
        Assert.Equal(1, await f.UsageCount());
        Assert.Equal("Depleted", (await f.Tickets.Pass(f.Pass.Sn)).Status);
        Assert.Equal(b.Id, await AttendancePass(f, 1));
        Assert.Equal("Active", (await f.Tickets.Pass(b.Sn)).Status);
        await AssertUnpaid(f, b);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Lifecycle_04_09_ShouldPreferDirectRenewal_WhenSettlementAlreadyDepletedSource(int daysLater)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var end = f.Now.AddMinutes(55);
        await f.AddContext(end.AddMinutes(5));
        await f.FixAttendance();
        var older = await f.Tickets.SeedPass(f.Student, await f.Tickets.AddPlan(), "Expire",
            f.Now.Date.AddDays(-30), f.Now.Date.AddDays(-1), orderCreatedAt: f.Now.AddDays(-30),
            endedAt: f.Now.Date.AddDays(-1), reason: "Expire");
        var c = await f.Tickets.SeedPass(f.Student, await f.Tickets.AddPlan(),
            source: older.Sn, orderCreatedAt: f.Now.AddMinutes(1));
        var b = await f.Tickets.SeedPass(f.Student, await f.Tickets.AddPlan(),
            source: f.Pass.Sn, orderCreatedAt: f.Now.AddMinutes(2), paymentState: PaymentState.UnPaid);
        f.Tickets.Clock.Value = end;
        Assert.Equal("CLASS_SETTLED", (await f.SettlePending(await f.PendingItem(end)))?.Code);
        Assert.Equal("Depleted", (await f.Tickets.Pass(f.Pass.Sn)).Status);
        using var db = f.Tickets.Open();
        Assert.Equal((f.Pass.Id, "Depleted", 0), await db.QuerySingleAsync<(string, string, int)>("""
            SELECT sdt_cur_ticket_id,sdt_cur_ticket_valid_state,sdt_cur_ticket_remain_count
            FROM dbo.sdt_profile WHERE usr_id=@Student
            """, new { f.Student }));
        f.Tickets.Clock.Value = end.AddDays(daysLater);
        var chosen = await Reconcile(f);
        Assert.True(chosen == b.Id, chosen == c.Id ? "Earlier unrelated renewal C displaced direct renewal B." : "B was not selected.");
        Assert.Equal("Active", (await f.Tickets.Pass(b.Sn)).Status);
        Assert.Equal("UnActive", (await f.Tickets.Pass(c.Sn)).Status);
        await AssertUnpaid(f, b);
    }

    [Fact]
    public async Task Access_04_10_ShouldDenyNextClass_WhenUnpaidPassIsExhausted()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(paymentState: PaymentState.UnPaid);
        var end = f.Now.AddMinutes(55);
        await f.AddContext(end.AddMinutes(5));
        await f.FixAttendance();
        Assert.Equal(CreditReservationState.Fixed, Assert.Single(await f.Holds()).State);
        await f.AddGateEvent(2, end.AddSeconds(-1));
        f.Tickets.Clock.Value = end;
        Assert.Equal("CLASS_SETTLED", (await f.SettlePending(await f.PendingItem(end)))?.Code);
        var result = await f.Prepare(await f.AddGateEvent(1, end, "Requested"));
        Assert.False(result.Allowed);
        Assert.Equal("CLASS_NO_USABLE_TICKET", result.Code);
        Assert.Equal(0, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
        Assert.Equal(1, await f.UsageCount());
        await AssertUnpaid(f, f.Pass);
    }

    [Theory]
    [InlineData(11, PaymentState.UnPaid)]
    [InlineData(10, PaymentState.UnPaid)]
    [InlineData(11, PaymentState.Paid)]
    [InlineData(10, PaymentState.Paid)]
    public async Task Entry_04_11_ShouldOpenExactlyTenMinutesEarly_WhenFirstClass(int minutes, PaymentState state)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(startOffsetMinutes: minutes, paymentState: state, at: Start.AddMinutes(-minutes));
        var request = await f.AddGateEvent(1, f.Now, "Requested");
        var result = await f.Prepare(request);
        Assert.Equal(minutes == 10 ? "CLASS_PREENTRY_ALLOWED" : "CLASS_WINDOW_CLOSED", result.Code);
        Assert.Equal(minutes == 10, result.Allowed);
        Assert.Equal(minutes == 10 ? 1 : 0, await f.HoldCount());
    }

    [Theory]
    [InlineData(5, -1)]
    [InlineData(5, 0)]
    [InlineData(10, -1)]
    [InlineData(10, 0)]
    public Task Entry_04_12_ShouldSwitchAtEnd_WhenAdjacent(int gap, int offset) =>
        CheckReturn(gap, offset, offset < 0);

    [Fact]
    public Task Entry_04_13_ShouldReturnToOriginal_WhenGapIsElevenMinutes() => CheckReturn(11, 10, true);

    private static async Task CheckReturn(int gap, int offset, bool original)
    {
        await using var f = new Fixture();
        var end = Start.AddMinutes(-5);
        await f.InitializeAdmission("M_PASS", at: end.AddMinutes(-55), paymentState: PaymentState.UnPaid);
        await f.AddContext(end.AddMinutes(gap));
        await f.FixAttendance();
        Assert.Equal(f.Pass.Id, await AttendancePass(f));
        await f.AddGateEvent(2, end.AddMinutes(-2));
        f.Tickets.Clock.Value = end.AddMinutes(offset);
        var request = await Enter(f);
        var context = await f.Tickets.Transaction(sp => sp.GetRequiredService<IClassAttendanceRepository>()
            .GetRequestContextAsync(request, f.Student, default));
        Assert.Equal(original ? "Return" : "PreEntry", context?.Kind);
        Assert.Equal(f.Contexts[original ? 0 : 1].Attendance, context?.AttendanceSn);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("timeout")]
    public Task Adjacent_04_14_ShouldRecheckWithoutDuplicateDebit_WhenWaitingForUnpaidSuccessor(string mode) =>
        RunWaitingEntry(mode, PaymentState.UnPaid);

    [Theory]
    [InlineData("disabled")]
    [InlineData("expired")]
    [InlineData("depleted")]
    public async Task Exit_04_15_ShouldLeaveQueueUntouched_WhenEligibilityLost(string reason)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(paymentState: PaymentState.UnPaid);
        await f.AddGateEvent(1, f.Now);
        var queued = await f.Tickets.SeedPass(f.Student, await f.Tickets.AddPlan(), paymentState: PaymentState.UnPaid);
        using var db = f.Tickets.Open();
        var sql = reason switch
        {
            "disabled" => "UPDATE dbo.users SET usr_active=0 WHERE usr_id=@Student AND usr_name=@Marker",
            "expired" => """
                UPDATE dbo.sdt_ticket_pass SET valid_status='Expire', valid_sdate=DATEADD(day,-30,@today),
                  valid_edate=DATEADD(day,-1,@today),ended_at=@today,end_reason='Expire'
                WHERE pass_sn=@Sn AND owner_id=@Student
                """,
            _ => """
                UPDATE dbo.sdt_ticket_pass SET valid_status='Depleted',credits_remaining=0,ended_at=@today,end_reason='Depleted'
                WHERE pass_sn=@Sn AND owner_id=@Student
                """
        };
        Assert.Equal(1, await db.ExecuteAsync(sql, new { f.Student, f.Tickets.Marker, f.Pass.Sn, today = f.Now.Date }));
        f.Tickets.Clock.Value = f.Now.AddMinutes(1);
        var result = await f.ExecuteManualGate(new ManualCommand(() => TurnstileCommandResult.Accepted(false)), GateDirection.Exit);
        Assert.True(result.Succeeded, result.Code);
        Assert.Equal("UnActive", (await f.Tickets.Pass(queued.Sn)).Status);
        await AssertUnpaid(f, f.Pass);
    }

    [Fact]
    public async Task Exit_04_16_ShouldReleaseOnlyNextHold_WhenLeavingAtInclusiveCutoff()
    {
        await using var f = new Fixture();
        var end = Start.AddMinutes(-5);
        await f.InitializeAdmission(paymentState: PaymentState.UnPaid, remaining: 2, at: end.AddMinutes(-55));
        var next = await f.AddContext(Start);
        await f.FixAttendance();
        Assert.Equal(CreditReservationState.Fixed, Assert.Single(await f.Holds()).State);
        var command = new ManualCommand(() => TurnstileCommandResult.Accepted(false));
        async Task Gate(DateTime at, GateDirection direction)
        {
            f.Tickets.Clock.Value = at;
            var result = await f.ExecuteManualGate(command, direction);
            Assert.True(result.Succeeded, result.Code);
        }
        await Gate(end.AddMinutes(1), GateDirection.Exit);
        await Gate(end.AddMinutes(2), GateDirection.Entry);
        Task<IReadOnlyList<CreditReservation>> NextHolds() => f.Tickets.Transaction(sp =>
            sp.GetRequiredService<ICreditReservationRepository>().GetByAttendanceAsync(next.Attendance, default));
        Assert.Equal(CreditReservationState.Reserved, Assert.Single(await NextHolds()).State);
        await Gate(Start.AddMinutes(10), GateDirection.Exit);
        Assert.Equal(CreditReservationState.Released, Assert.Single(await NextHolds()).State);
        var row = await f.Tickets.Transaction(sp => sp.GetRequiredService<IClassAttendanceRepository>()
            .FindAttendanceAsync(next.Attendance, default));
        Assert.Equal("Cancelled", row?.Status);
        f.Tickets.Clock.Value = Start.AddMinutes(10).AddSeconds(1);
        await f.RunCoordinator();
        f.Tickets.Clock.Value = Start.AddMinutes(70).AddSeconds(1);
        await f.RunCoordinator();
        Assert.Equal(1, await f.UsageCount());
        Assert.Equal(1, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
        using var db = f.Tickets.Open();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.sdt_ticket_usage_log WHERE attendance_sn=@Attendance", new { next.Attendance }));
    }

    [Fact]
    public async Task List_04_02_ShouldFindDebtorBeforeAdmission()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS");
        var b = await f.Tickets.SeedPass(f.Student, await f.Tickets.AddPlan(), paymentState: PaymentState.UnPaid);
        await using var host = new StudentQueryScenario(f.Tickets.Clock);
        using var client = host.Client(await f.Tickets.Operator());
        var row = (await client.StudentsPage(f.Tickets.Marker)).OnlyStudent(f.Student);
        Assert.Equal(f.Pass.Id, row.Field("currentPassId").GetString());
        Assert.Equal("Paid", row.Field("paymentState").GetString());
        var request = await Enter(f);
        await AssertEntryTicket(f, request, f.Pass.Id);
        Assert.Equal(f.Pass.Id, await AttendancePass(f));
        Assert.Equal("UnActive", (await f.Tickets.Pass(b.Sn)).Status);
        await AssertUnpaid(f, b);
        using var db = f.Tickets.Open();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("""
            SELECT (SELECT COUNT(*) FROM dbo.sdt_ticket_usage_log WHERE pass_id=@Id)
                 + (SELECT COUNT(*) FROM dbo.sdt_att_record WHERE sdt_att_record_ticket_id=@Id)
                 + (SELECT COUNT(*) FROM dbo.sdt_ticket_credit_reservation WHERE pass_sn=@Sn)
            """, new { b.Id, b.Sn }));
    }
}
