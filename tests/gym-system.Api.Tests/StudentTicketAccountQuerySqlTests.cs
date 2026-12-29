using System.Text.Json;
using gym_system.Application.DevicesUseCase;
using Dapper;
using gym_system.Domain.Enums;
using Xunit;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class StudentTicketAccountQuerySqlTests
{
    [Fact]
    public async Task Account_07_16_ShouldCountOneReceivableForThreeTickets()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var id = await PaymentSqlTests.Singles(f, user, false);
        var result = await client.Account(user);
        var tickets = result.Rows("ticketPasses");
        Assert.Equal(3, tickets.Length);
        Assert.All(tickets, ticket =>
        {
            Assert.Equal(id, ticket.Field("orderId").GetString());
            Assert.Equal(300m, ticket.Field("unitPrice").GetDecimal());
            Assert.False(ticket.Field("canCancel").GetBoolean());
        });
        var order = Assert.Single(result.Rows("orders"));
        Assert.Equal(3, order.Field("ticketCount").GetInt32());
        Assert.Equal(900m, order.Field("actualAmount").GetDecimal());
        Assert.Equal(900m, order.Field("outstandingAmount").GetDecimal());
        Assert.Equal(900m, result.Field("totalOutstandingAmount").GetDecimal());
    }

    [Theory]
    [InlineData("amount")]
    [InlineData("quantity")]
    [InlineData("valid")]
    public async Task Account_07_17_ShouldKeepSplitOrderAndGuardOperations(string scenario)
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var id = await PaymentSqlTests.Singles(f, user, true);
        var line = (await f.Issuance(user))[^1];
        using var db = f.Open();
        if (scenario != "valid")
        {
            var sql = scenario == "amount"
                ? "UPDATE dbo.order_items SET order_items_actual_amount=1 WHERE order_items_sn=@ItemSn"
                : "UPDATE dbo.order_items SET order_items_quantity=7 WHERE order_items_sn=@ItemSn";
            Assert.Equal(1, await db.ExecuteAsync(sql, new { line.ItemSn }));
        }
        var other = await f.SeedPass(user, await f.AddPlan(), paymentState: PaymentState.UnPaid);
        (await client.StudentsPage(f.Marker)).OnlyStudent(user);
        var result = await client.Account(user);
        var row = result.OrderRow(id);
        Assert.Equal(900m, row.Field("outstandingAmount").GetDecimal());
        Assert.Equal(1000m, result.Field("totalOutstandingAmount").GetDecimal());
        Assert.Equal(3, row.Field("ticketCount").GetInt32());
        Assert.Equal(scenario == "valid", row.Field("canPay").GetBoolean());
        Assert.Equal(scenario == "valid", row.Field("canCancelOrder").GetBoolean());
        if (scenario != "valid")
            Assert.Equal("ORDER_INCONSISTENT", row.Field("cancellationReasonCode").GetString());
        await f.CollectOriginal(user, await f.OrderId(other));
        Assert.Equal(900m, (await client.Account(user)).Field("totalOutstandingAmount").GetDecimal());
    }

    [Fact]
    public async Task Account_07_18_ShouldOrderByCreationAcrossMidnight()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        f.Clock.Value = new DateTime(2026, 12, 29, 23, 59, 57);
        var a = await f.SeedPass(user, plan, "Expire", paymentState: PaymentState.UnPaid);
        var id = await f.OrderId(a);
        f.Clock.Value = f.Clock.Now().AddSeconds(10);
        var b = await f.SeedPass(user, plan, "Expire");
        var c = await f.SeedPass(user, plan, "Expire");
        var ids = new[] { await f.OrderId(c), await f.OrderId(b), id };
        var before = await client.Account(user);
        var ticket = before.PassRow(a.Id);
        Assert.Equal(JsonValueKind.Null, ticket.Field("paidAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, ticket.Field("paidAtTimestamp").ValueKind);
        f.Clock.Value = f.Clock.Now().AddSeconds(1);
        await f.CollectOriginal(user, id);
        var after = await client.Account(user);
        foreach (var result in new[] { before, after })
        {
            Assert.Equal(ids, result.Rows("orders").Select(x => x.Field("orderId").GetString()!).ToArray());
            Assert.Equal(new[] { c.Id, b.Id, a.Id }, result.Rows("ticketPasses").Select(x => x.Field("passId").GetString()!).ToArray());
            foreach (var row in new[] { result.PassRow(a.Id), result.OrderRow(id) })
            {
                Assert.Equal("2026-12-29", row.Field("purchasedAt").GetString());
                Assert.Equal("2026-12-29T23:59:57+08:00", row.Field("purchasedAtTimestamp").GetString());
            }
        }
        Assert.Equal("2026-12-30", after.PassRow(a.Id).Field("paidAt").GetString());
        Assert.Equal("2026-12-30T00:00:08+08:00", after.PassRow(a.Id).Field("paidAtTimestamp").GetString());
    }

    [Fact]
    public async Task Account_07_18_ShouldKeepPaidRenewalWithoutCollectionTime()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var a = await f.SeedPass(user, plan, "Active", end: f.Clock.Now().AddDays(10));
        var b = await f.SeedPass(user, plan, source: a.Sn);
        using var db = f.Open();
        await db.ExecuteAsync("UPDATE dbo.order_items SET order_items_paid_at=NULL WHERE order_items_sn=@ItemSn", new { b.ItemSn });
        var ticket = (await client.Account(user)).PassRow(b.Id);
        Assert.Equal("Paid", ticket.Field("paymentStatus").GetString());
        Assert.Equal(JsonValueKind.Null, ticket.Field("paidAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, ticket.Field("paidAtTimestamp").ValueKind);
        Assert.False(ticket.Field("canCancel").GetBoolean());
    }

    [Theory]
    [InlineData(PaymentState.Paid)]
    [InlineData(PaymentState.UnPaid)]
    public async Task Account_07_19_ShouldSeparateCancellationRoutes(PaymentState payment)
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var a = await f.SeedPass(user, plan, "Active", f.Clock.Now().Date.AddDays(-10), f.Clock.Now().Date.AddDays(19));
        var b = await f.SeedPass(user, plan, source: a.Sn, paymentState: payment);
        var id = await f.OrderId(b);
        var before = await client.Account(user);
        Assert.Equal(payment == PaymentState.Paid, before.PassRow(b.Id).Field("canCancel").GetBoolean());
        using var response = payment == PaymentState.Paid
            ? await client.PostAsync($"/api/v1/ticket-passes/{b.Id}/cancel", null)
            : await client.Cancel(id);
        Assert.True(response.IsSuccessStatusCode);
        var after = await client.Account(user);
        var ticket = after.PassRow(b.Id);
        Assert.Equal("Cancelled", ticket.Field("validStatus").GetString());
        Assert.False(ticket.Field("canCancel").GetBoolean());
        var order = after.OrderRow(id);
        Assert.Equal(payment == PaymentState.Paid ? "Paid" : "Cancel", order.Field("paymentStatus").GetString());
        Assert.False(order.Field("canPay").GetBoolean());
        Assert.False(order.Field("canCancelOrder").GetBoolean());
        Assert.Equal(0m, order.Field("outstandingAmount").GetDecimal());
    }

    [Theory]
    [InlineData(PaymentState.Paid)]
    [InlineData(PaymentState.UnPaid)]
    public async Task Account_07_20_ShouldBlockWholeOrderForRenewal(PaymentState payment)
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var a = await f.SeedPass(user, plan, "Active", end: f.Clock.Now().AddDays(10), paymentState: PaymentState.UnPaid);
        var b = await f.SeedPass(user, plan, source: a.Sn, paymentState: payment);
        var row = (await client.Account(user)).OrderRow(await f.OrderId(a));
        Assert.True(row.Field("canPay").GetBoolean());
        Assert.False(row.Field("canCancelOrder").GetBoolean());
        Assert.Equal("ORDER_RENEWAL_BOUND", row.Field("cancellationReasonCode").GetString());
        Assert.Equal(b.Id, Assert.Single(row.Rows("relatedPassIds")).GetString());
    }

    [Fact]
    public async Task Account_07_20_ShouldBlockAllWhenOneTicketDepleted()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var id = await PaymentSqlTests.Singles(f, user, true);
        var last = (await f.Issuance(user))[^1];
        using var db = f.Open();
        await db.ExecuteAsync("UPDATE dbo.sdt_ticket_pass SET credits_remaining=0,valid_status='Depleted' WHERE pass_sn=@PassSn", new { last.PassSn });
        var row = (await client.Account(user)).OrderRow(id);
        Assert.True(row.Field("canPay").GetBoolean());
        Assert.False(row.Field("canCancelOrder").GetBoolean());
        Assert.Equal("ORDER_TICKET_USED", row.Field("cancellationReasonCode").GetString());
    }

    [Fact]
    public async Task Account_07_21_ShouldKeepDisabledStudentCollectible()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var p = await f.SeedPass(user, await f.AddPlan(), "Expire", paymentState: PaymentState.UnPaid);
        using var db = f.Open();
        await db.ExecuteAsync("UPDATE dbo.users SET usr_active=0 WHERE usr_id=@user; UPDATE dbo.user_role SET user_role_is_active=0 WHERE usr_id=@user", new { user });
        (await client.StudentsPage(f.Marker)).OnlyStudent(user);
        var row = (await client.Account(user)).OrderRow(await f.OrderId(p));
        Assert.True(row.Field("canPay").GetBoolean());
        Assert.True(row.Field("canCancelOrder").GetBoolean());
        Assert.False(await db.ExecuteScalarAsync<bool>("SELECT usr_active FROM dbo.users WHERE usr_id=@user", new { user }));
    }

    [Fact]
    public async Task Account_07_23_ShouldNeverPromoteOrRewriteSnapshot()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var b = await f.SeedPass(user, await f.AddPlan(), paymentState: PaymentState.UnPaid);
        var id = await f.OrderId(b);
        var before = await f.ReadPayment(user, id);
        await client.StudentsPage(f.Marker);
        await client.Account(user);
        await client.Account(user);
        Assert.Equal("UnActive", (await f.Pass(b.Sn)).Status);
        Assert.Equal(before, await f.ReadPayment(user, id));
    }

    [Fact]
    public async Task Account_07_23_ShouldBatchWithoutUpdateLocks()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        async Task<int> CountCommands()
        {
            using var trace = new PaymentLockSqlTests.PaymentTrace();
            await client.StudentsPage(f.Marker);
            await client.Account(user);
            Assert.NotEmpty(trace.Commands);
            Assert.DoesNotContain(trace.Commands, c => c.Sql.Contains("updlock") || c.Sql.Contains("holdlock")
                || c.Sql.Contains("gym:attendance-calendar") || c.Values.Contains("gym:attendance-calendar"));
            return trace.Commands.Count;
        }
        await f.SeedPass(user, plan, "Expire", paymentState: PaymentState.UnPaid);
        var single = await CountCommands();
        for (var n = 0; n < 5; n++)
            await f.SeedPass(user, plan, "Expire", paymentState: PaymentState.UnPaid);
        Assert.Equal(single, await CountCommands());
    }
}

public sealed partial class CreditReservationSqlTests
{
    [Theory]
    [InlineData("Succeeded", "ORDER_TICKET_USED")]
    [InlineData("Requested", "ORDER_USAGE_PENDING")]
    [InlineData("Unknown", "ORDER_USAGE_REVIEW_REQUIRED")]
    [InlineData("CheckIn", "ORDER_TICKET_USED")]
    [InlineData("Consume", "ORDER_TICKET_USED")]
    [InlineData("Reserved", "ORDER_USAGE_PENDING")]
    public async Task Account_07_20_ShouldClassifyUsage(string evidence, string reason)
    {
        await using var f = new Fixture();
        var type = evidence is "Succeeded" or "Requested" or "Unknown" ? "M_PASS" : "PACK";
        await f.InitializeAdmission(type, paymentState: PaymentState.UnPaid, remaining: 10);
        using var db = f.Tickets.Open();
        var keys = new { f.Student, f.Pass.Id, f.Now, f.Contexts[0].Attendance };
        if (evidence == "Reserved") await f.Reserve(f.Contexts[0]);
        else if (evidence == "CheckIn")
            Assert.Equal(1, await db.ExecuteAsync("""
                UPDATE dbo.sdt_att_record SET sdt_att_record_status='CheckIn',
                  sdt_att_record_ticket_id=@Id,sdt_att_record_ticket_eligibility_state='Eligible',
                  sdt_att_record_chk_in_time=@Now WHERE sdt_att_record_sn=@Attendance AND user_id=@Student
                """, keys));
        else if (evidence == "Consume")
            await db.ExecuteAsync("""
                INSERT dbo.sdt_ticket_usage_log(pass_id,usage_dt,usage_type,deducted_credits,rem_credits_snapshot,
                    operator_id,attendance_sn,usage_action,credits_before_snapshot,recorded_at)
                VALUES (@Id,@Now,'Manual',1,9,'TEST',@Attendance,'Consume',10,@Now)
                """, keys);
        else
        {
            var request = await f.AddGateEvent(1, f.Now, "Requested");
            Assert.True((await f.Prepare(request)).Allowed);
            if (evidence != "Requested") await f.CompleteGate(request, evidence);
        }
        await using var host = new StudentQueryScenario(f.Tickets.Clock);
        using var client = host.Client(await f.Tickets.Operator());
        var order = (await client.Account(f.Student)).OrderRow(await f.Tickets.OrderId(f.Pass));
        Assert.True(order.Field("canPay").GetBoolean());
        Assert.False(order.Field("canCancelOrder").GetBoolean());
        Assert.Equal(reason, order.Field("cancellationReasonCode").GetString());
    }
}
