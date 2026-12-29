using Dapper;
using gym_system.Domain.Enums;
using Xunit;

namespace gym_system.Api.Tests;

public sealed partial class CreditReservationSqlTests
{
    [Theory]
    [InlineData("entry")]
    [InlineData("attendance")]
    [InlineData("consume")]
    [InlineData("reverse")]
    [InlineData("unused")]
    public async Task Cancel_09_18_06_04_ShouldCheckEvidenceAfterExpiry(string evidence)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(paymentState: PaymentState.UnPaid, remaining: 10);
        using var db = f.Tickets.Open();
        var key = new { f.Student, f.Pass.Id, f.Pass.Sn, f.Now, f.Contexts[0].Attendance };
        if (evidence == "entry")
        {
            var request = await f.AddGateEvent(1, f.Now, "Requested");
            Assert.True((await f.Prepare(request)).Allowed);
            await f.CompleteGate(request, "Succeeded");
            await AssertEntryTicket(f, request, f.Pass.Id);
        }
        if (evidence == "attendance")
            Assert.Equal(1, await db.ExecuteAsync("""
                UPDATE dbo.sdt_att_record SET sdt_att_record_status='CheckIn',sdt_att_record_ticket_id=@Id,
                    sdt_att_record_ticket_eligibility_state='Eligible',sdt_att_record_chk_in_time=@Now
                WHERE sdt_att_record_sn=@Attendance AND user_id=@Student
                """, key));
        if (evidence is "consume" or "reverse")
        {
            var usage = await db.QuerySingleAsync<int>("""
                INSERT dbo.sdt_ticket_usage_log(pass_id,usage_dt,usage_type,deducted_credits,rem_credits_snapshot,
                    operator_id,attendance_sn,usage_action,credits_before_snapshot,recorded_at)
                OUTPUT inserted.usage_sn VALUES (@Id,@Now,'Manual',1,9,'TEST',@Attendance,'Consume',10,@Now)
                """, key);
            if (evidence == "reverse")
                Assert.Equal(1, await db.ExecuteAsync("""
                    INSERT dbo.sdt_ticket_usage_log(pass_id,usage_dt,usage_type,deducted_credits,rem_credits_snapshot,
                        operator_id,attendance_sn,usage_action,credits_before_snapshot,recorded_at,reversed_usage_sn)
                    VALUES (@Id,@Now,'Manual',-1,10,'TEST',@Attendance,'Reverse',9,@Now,@usage)
                    """, new { f.Pass.Id, f.Now, f.Contexts[0].Attendance, usage }));
        }
        // Keep the original balance so a reduced balance cannot mask missing historical evidence.
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE dbo.sdt_ticket_pass SET valid_status='Expire',end_reason='Expire',
                valid_edate=CONVERT(date,@Now),ended_at=DATEADD(day,1,CONVERT(datetime2,CONVERT(date,@Now)))
            WHERE pass_sn=@Sn AND owner_id=@Student AND credits_remaining=credits_total
            """, key));
        f.Tickets.Clock.Value = f.Now.AddDays(2);
        Assert.Equal("Expire", (await f.Tickets.Pass(f.Pass.Sn)).Status);
        var order = await f.Tickets.OrderId(f.Pass);
        await CheckCancellation(f, evidence == "unused" ? null : "ORDER_TICKET_USED");
        if (evidence == "unused")
        {
            Assert.Equal("Cancel", Assert.Single(await f.Tickets.Issuance(f.Student)).OrderState);
            Assert.Equal(2, await f.Tickets.AuditCount(order));
        }
    }
}

[Collection("Ticket SQL")]
public sealed class Phase09LegacyCancellationSqlTests
{
    [Theory]
    [InlineData("foreignItem")]
    [InlineData("missing")]
    [InlineData("bothPaid")]
    [InlineData("otherOwner")]
    [InlineData("valid")]
    public async Task Cancel_09_18_06_05_ShouldRejectBrokenRenewalLinks(string scenario)
    {
        await using var f = new TicketSqlFixture();
        var owner = await f.AddStudent();
        var plan = await f.AddPlan();
        var source = await f.SeedPass(owner, plan, "Active", f.Clock.Now().Date, f.Clock.Now().Date.AddDays(8));
        var renewal = await f.SeedPass(owner, plan, source: source.Sn);
        var other = scenario == "otherOwner" ? await f.AddStudent() : owner;
        var donor = await f.SeedPass(other, plan,
            paymentState: scenario == "foreignItem" ? PaymentState.UnPaid : PaymentState.Paid);
        var order = await f.OrderId(renewal);
        var sourceOrder = await f.OrderId(source);
        var donorOrder = await f.OrderId(donor);
        using var db = f.Open();
        Task<int> Link(int header, int item) => db.ExecuteAsync("""
            UPDATE dbo.sdt_ticket_pass SET orders_sn=@header, order_items_sn=@item
            WHERE pass_sn=@Sn AND owner_id=@owner
            """, new { header, item, renewal.Sn, owner });
        try
        {
            if (scenario != "valid")
                Assert.Equal(1, await Link(scenario == "otherOwner" ? donor.OrderSn : renewal.OrderSn,
                    scenario == "missing" ? -1 : donor.ItemSn));
            var before = await f.ReadPayment(owner, order);
            var original = await f.ReadPayment(owner, sourceOrder);
            var second = await f.ReadPayment(other, donorOrder);
            await using var host = new CancellationHost(f.Clock);
            using var client = host.Client(await f.Operator(), "Admin");
            using var response = await client.PostAsync($"/api/v1/ticket-passes/{renewal.Id}/cancel", null);
            if (scenario == "valid")
            {
                Assert.Equal(204, (int)response.StatusCode);
                Assert.Equal("Cancelled", (await f.Pass(renewal.Sn)).Status);
                Assert.Equal("Active", (await f.Pass(source.Sn)).Status);
                var after = await f.ReadPayment(owner, order);
                Assert.Equal(before.Header, after.Header);
                Assert.Equal(before.Items, after.Items);
            }
            else
            {
                await response.Code(409, "TICKET_PASS_CANNOT_CANCEL");
                Assert.Equal(before, await f.ReadPayment(owner, order));
                Assert.Equal(original, await f.ReadPayment(owner, sourceOrder));
                Assert.Equal(second, await f.ReadPayment(other, donorOrder));
            }
            foreach (var id in new[] { order, sourceOrder, donorOrder })
                Assert.Equal(0, await f.AuditCount(id));
        }
        finally
        {
            // Restore ownership before the fixture's exact-key cleanup, including assertion failures.
            if (scenario != "valid") Assert.Equal(1, await Link(renewal.OrderSn, renewal.ItemSn));
        }
    }
}
