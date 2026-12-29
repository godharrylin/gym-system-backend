using Dapper;
using gym_system.Application.DevicesUseCase;
using gym_system.Domain.ClassAttendanceProcessing;
using gym_system.Domain.Entities.Devices;
using gym_system.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace gym_system.Api.Tests;

// Reuse the isolated class calendar and its ownership-checked cleanup.
public sealed partial class CreditReservationSqlTests
{
    private static async Task CheckCancellation(Fixture f, string? reason)
    {
        var order = await f.Tickets.OrderId(f.Pass);
        await using var host = new CancellationHost(f.Tickets.Clock);
        using var client = host.Client(await f.Tickets.Operator());
        if (reason != null)
        {
            await f.Tickets.Reject(client, f.Student, order, reason);
            return;
        }
        using var response = await client.Cancel(order);
        Assert.Equal(204, (int)response.StatusCode);
        Assert.Equal("Cancelled", (await f.Tickets.Pass(f.Pass.Sn)).Status);
    }

    [Theory]
    [InlineData("Succeeded", false, "ORDER_TICKET_USED")]
    [InlineData("Failed", false, null)]
    [InlineData("Denied", false, null)]
    [InlineData("Succeeded", true, null)]
    [InlineData("Unknown", false, "ORDER_USAGE_REVIEW_REQUIRED")]
    [InlineData("Requested", false, "ORDER_USAGE_PENDING")]
    public async Task Cancel_06_02_06_04_06_11_04_06_ShouldUseOriginalEntry(string outcome, bool simulated, string? reason)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS", paymentState: PaymentState.UnPaid);
        var request = await f.AddGateEvent(1, f.Now, "Requested");
        Assert.True((await f.Prepare(request)).Allowed);
        if (outcome != "Requested") await f.CompleteGate(request, outcome, simulated);
        if (outcome == "Succeeded" && !simulated)
        {
            f.Tickets.Clock.Value = f.Now.AddSeconds(1);
            Assert.True((await f.ExecuteManualGate(new ManualCommand(() => TurnstileCommandResult.Accepted(false)),
                GateDirection.Exit)).Succeeded);
            await AssertEntryTicket(f, request, f.Pass.Id);
        }
        else
        {
            // Preparation binds the pass even when the door never opens or the result is pending.
            using var db = f.Tickets.Open();
            var entry = await db.QuerySingleAsync<(string PassId, string Outcome, bool Simulated, bool Present)>("""
                SELECT ticket_pass_id,outcome,is_simulated,affects_presence FROM dbo.device_record
                WHERE request_id=@request AND usr_id=@Student AND attendance_sn=@Attendance AND direction=1
                """, new { request, f.Student, f.Contexts[0].Attendance });
            Assert.Equal((f.Pass.Id, outcome, simulated, false), entry);
        }
        Assert.Equal(0, await f.UsageCount());
        var next = await f.Tickets.SeedPass(f.Student, await f.Tickets.AddPlan());
        await CheckCancellation(f, reason);
        if (reason == null) Assert.Equal("Active", (await f.Tickets.Pass(next.Sn)).Status);
        if (outcome == "Requested")
        {
            await f.CompleteGate(request, "Succeeded");
            await CheckCancellation(f, "ORDER_TICKET_USED");
        }
    }

    [Theory]
    [InlineData("CheckIn")]
    [InlineData("CheckOut")]
    [InlineData("Consume")]
    [InlineData("Reverse")]
    [InlineData("reduced")]
    public async Task Cancel_06_04_04_07_ShouldRejectIsolatedUseWithoutEntry(string evidence)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(paymentState: PaymentState.UnPaid, remaining: evidence == "reduced" ? 9 : 10);
        using var db = f.Tickets.Open();
        var keys = new { f.Student, f.Pass.Id, f.Now, f.Contexts[0].Attendance, evidence };
        if (evidence is "CheckIn" or "CheckOut")
            Assert.Equal(1, await db.ExecuteAsync("""
                UPDATE dbo.sdt_att_record SET sdt_att_record_status=@evidence,
                  sdt_att_record_ticket_id=@Id,sdt_att_record_ticket_eligibility_state='Eligible',
                  sdt_att_record_chk_in_time=@Now,
                  sdt_att_record_chk_out_time=CASE WHEN @evidence='CheckOut' THEN DATEADD(minute,1,@Now) END
                WHERE sdt_att_record_sn=@Attendance AND user_id=@Student
                """, keys));
        if (evidence is "Consume" or "Reverse")
        {
            var usage = await db.ExecuteScalarAsync<int>("""
                INSERT dbo.sdt_ticket_usage_log(pass_id,usage_dt,usage_type,deducted_credits,rem_credits_snapshot,
                    operator_id,attendance_sn,usage_action,credits_before_snapshot,recorded_at)
                OUTPUT inserted.usage_sn VALUES (@Id,@Now,'Manual',1,9,'TEST',@Attendance,'Consume',10,@Now)
                """, keys);
            if (evidence == "Reverse")
                await db.ExecuteAsync("""
                    INSERT dbo.sdt_ticket_usage_log(pass_id,usage_dt,usage_type,deducted_credits,rem_credits_snapshot,
                        operator_id,attendance_sn,usage_action,credits_before_snapshot,recorded_at,reversed_usage_sn)
                    VALUES (@Id,@Now,'Manual',-1,10,'TEST',@Attendance,'Reverse',9,@Now,@usage)
                    """, new { f.Pass.Id, f.Now, f.Contexts[0].Attendance, usage });
        }
        await CheckCancellation(f, "ORDER_TICKET_USED");
    }

    [Theory]
    [InlineData("Reserved", "ORDER_USAGE_PENDING")]
    [InlineData("Released", null)]
    [InlineData("Fixed", "ORDER_USAGE_REVIEW_REQUIRED")]
    [InlineData("NeedsReview", "ORDER_USAGE_REVIEW_REQUIRED")]
    [InlineData("Consumed", "ORDER_TICKET_USED")]
    public async Task Cancel_06_04_06_11_06_17_ShouldClassifyReservation(string state, string? reason)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(paymentState: PaymentState.UnPaid, remaining: 10);
        if (state == "Consumed")
        {
            await Enter(f);
            f.Tickets.Clock.Value = f.Now.AddMinutes(6);
            Assert.Equal(1, await f.RunCoordinator());
            await f.AdvanceToSettlement(1);
            Assert.Equal("CLASS_SETTLED", (await f.Tickets.Transaction(sp => f.SettleIn(sp))).Code);
        }
        else
        {
            await f.Reserve(f.Contexts[0]);
            var hold = Assert.Single(await f.Holds());
            var at = f.Now.AddSeconds(1);
            var updated = state switch
            {
                "Released" => hold.Release(at, "TEST", "released"),
                "Fixed" => hold.Fix(at),
                "NeedsReview" => hold.RequireReview(at, "TEST", "review"),
                _ => hold
            };
            if (state != "Reserved")
                await f.Tickets.Transaction(sp => sp.GetRequiredService<ICreditReservationRepository>()
                    .UpdateAsync(hold, updated, default));
        }
        Assert.Equal(state, Assert.Single(await f.Holds()).State.ToString());
        await CheckCancellation(f, reason);
    }

    [Theory]
    [InlineData(false, -1)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, -1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task Cancel_06_06_06_17_ShouldScopeUnknownEvidence(bool attendance, int seconds)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS", paymentState: PaymentState.UnPaid);
        var at = Assert.Single(await f.Tickets.Issuance(f.Student)).Created.AddSeconds(seconds);
        using var db = f.Tickets.Open();
        if (attendance)
            Assert.Equal(1, await db.ExecuteAsync("""
                UPDATE dbo.sdt_att_record SET sdt_att_record_status='CheckIn',
                sdt_att_record_chk_in_time=@at,sdt_att_record_ticket_id=NULL,
                sdt_att_record_create_dt=@at,sdt_att_record_upd_date=@at
                WHERE sdt_att_record_sn=@Attendance AND user_id=@Student
                """, new { f.Student, f.Contexts[0].Attendance, at }));
        else await f.AddGateEvent(1, at);
        var order = await f.Tickets.OrderId(f.Pass);
        await using var host = new CancellationHost(f.Tickets.Clock);
        using var client = host.Client(await f.Tickets.Operator());
        if (seconds >= 0)
            await f.Tickets.Reject(client, f.Student, order, "ORDER_USAGE_REVIEW_REQUIRED",
                body: new { reason = "待查", forceCancel = true });
        else
        {
            using var response = await client.Cancel(order);
            Assert.Equal(204, (int)response.StatusCode);
        }
    }

    [Fact]
    public async Task Cancel_06_06_ShouldDisregardOtherTicketEntry()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS", paymentState: PaymentState.UnPaid);
        var other = await f.Tickets.SeedPass(f.Student, await f.Tickets.AddPlan(), paymentState: PaymentState.UnPaid);
        var request = await Enter(f);
        await AssertEntryTicket(f, request, f.Pass.Id);
        await using var host = new CancellationHost(f.Tickets.Clock);
        using var client = host.Client(await f.Tickets.Operator());
        using var response = await client.Cancel(await f.Tickets.OrderId(other));
        Assert.Equal(204, (int)response.StatusCode);
        Assert.Equal("Active", (await f.Tickets.Pass(f.Pass.Sn)).Status);
        Assert.Equal("Cancelled", (await f.Tickets.Pass(other.Sn)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_06_18_ShouldRevalidateAfterReview(bool used)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(paymentState: PaymentState.UnPaid, remaining: 10);
        await f.Reserve(f.Contexts[0]);
        var hold = Assert.Single(await f.Holds());
        var review = await f.Tickets.Transaction(sp => sp.GetRequiredService<ICreditReservationRepository>()
            .UpdateAsync(hold, hold.RequireReview(f.Now.AddSeconds(1), "TEST", "review"), default));
        await CheckCancellation(f, "ORDER_USAGE_REVIEW_REQUIRED");
        await f.Tickets.Transaction(sp => sp.GetRequiredService<ICreditReservationRepository>()
            .UpdateAsync(review, review.Release(f.Now.AddSeconds(2), "TEST", "resolved"), default));
        if (used)
        {
            using var db = f.Tickets.Open();
            Assert.Equal(1, await db.ExecuteAsync(
                "UPDATE dbo.sdt_ticket_pass SET credits_remaining=9 WHERE pass_sn=@Sn AND owner_id=@Student",
                new { f.Pass.Sn, f.Student }));
        }
        using var trace = new PaymentLockSqlTests.PaymentTrace();
        await CheckCancellation(f, used ? "ORDER_TICKET_USED" : null);
        Assert.Equal(new[] { "sdt_profile", "orders", "order_items", "sdt_ticket_pass" },
            trace.Commands.Where(c => c.Sql.Contains("updlock")).Select(c => c.Table));
    }

    [Fact]
    public async Task Cancel_06_21_ShouldWaitForDebitAndKeepConsumedTicket()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(paymentState: PaymentState.UnPaid, remaining: 10);
        await Enter(f);
        f.Tickets.Clock.Value = f.Now.AddMinutes(6);
        Assert.Equal(1, await f.RunCoordinator());
        await f.AdvanceToSettlement(1);
        var order = await f.Tickets.OrderId(f.Pass);
        await using var host = new CancellationHost(f.Tickets.Clock);
        using var client = host.Client(await f.Tickets.Operator());
        var gate = new PaymentHooks();
        Task Debit() => f.Tickets.Transaction(async sp =>
        {
            var result = await f.SettleIn(sp);
            Assert.Equal("CLASS_SETTLED", result.Code);
            await gate.BeforeCommit!(sp);
            return result;
        });
        async Task Cancel()
        {
            using var response = await client.Cancel(order);
            await response.Conflict("ORDER_TICKET_USED");
        }
        await CancellationConcurrencySqlTests.Race(gate, Debit, Cancel);
        Assert.Equal(1, await f.UsageCount());
        Assert.Equal(9, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
        await AssertUnpaid(f, f.Pass);
        Assert.Equal(0, await f.Tickets.AuditCount(order));
    }

    [Fact]
    public async Task Cancel_06_09_ShouldRetainHistoryButBlockEntryAndPayment()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS", paymentState: PaymentState.UnPaid);
        await CheckCancellation(f, null);
        var row = Assert.Single(await f.Tickets.Issuance(f.Student));
        Assert.Equal("Cancel", row.OrderState);
        Assert.Equal("Cancel", row.ItemState);
        Assert.Equal(f.Pass.Id, row.PassId);
        await AssertGateDenial(f, "CLASS_NO_USABLE_TICKET");
        var actor = await f.Tickets.Operator();
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Tickets.Pay(row.OrderId, actor));
        await using var host = new CancellationHost(f.Tickets.Clock);
        using var client = host.Client(actor);
        using var retry = await client.Cancel(row.OrderId);
        await retry.Conflict("ORDER_ALREADY_CANCELLED");
        Assert.Equal(2, await f.Tickets.AuditCount(row.OrderId));
    }

    [Fact]
    public async Task Account_06_09_ShouldKeepCancelledHistoryWithoutDebt()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS", paymentState: PaymentState.UnPaid);
        await using var host = new StudentQueryScenario(f.Tickets.Clock);
        using var client = host.Client(await f.Tickets.Operator());
        (await client.StudentsPage(f.Tickets.Marker)).OnlyStudent(f.Student);
        await CheckCancellation(f, null);
        Assert.Empty((await client.StudentsPage(f.Tickets.Marker)).Rows());
        var result = await client.Account(f.Student);
        var ticket = result.PassRow(f.Pass.Id);
        Assert.Equal("Cancelled", ticket.Field("validStatus").GetString());
        Assert.Equal("Cancel", ticket.Field("paymentStatus").GetString());
        Assert.False(ticket.Field("canCancel").GetBoolean());
        var order = result.OrderRow(await f.Tickets.OrderId(f.Pass));
        Assert.Equal("Cancel", order.Field("paymentStatus").GetString());
        Assert.Equal(100m, order.Field("actualAmount").GetDecimal());
        Assert.Equal(0m, order.Field("outstandingAmount").GetDecimal());
        Assert.Equal(0m, result.Field("totalOutstandingAmount").GetDecimal());
        Assert.False(order.Field("canPay").GetBoolean());
        Assert.False(order.Field("canCancelOrder").GetBoolean());
    }
}
