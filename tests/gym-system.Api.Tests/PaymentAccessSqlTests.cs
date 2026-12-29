using Dapper;
using gym_system.Application.DevicesUseCase;
using gym_system.Domain.Entities.Devices;
using gym_system.Domain.Enums;
using Xunit;

namespace gym_system.Api.Tests;

public sealed partial class CreditReservationSqlTests
{
    [Fact]
    public async Task Payment_04_04_ShouldKeepEntryEvidenceAcrossRealCollection()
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
        await f.Tickets.CollectOriginal(f.Student, await f.Tickets.OrderId(b));
        var current = Assert.Single(await f.Tickets.Issuance(f.Student), x => x.PassId == b.Id);
        Assert.Equal(b.Id, current.CurrentId);
        Assert.Equal("Paid", current.CurrentPayment);
        Assert.Equal("UnActive", (await f.Tickets.Pass(c.Sn)).Status);
        await AssertEntryTicket(f, first, b.Id);
        f.Tickets.Clock.Value = f.Now.AddMinutes(1);
        var second = await Enter(f);
        var after = await f.Tickets.Pass(b.Sn);
        Assert.Equal(b.Id, await AttendancePass(f));
        Assert.Equal((before.Start, before.End, before.Remaining), (after.Start, after.End, after.Remaining));
        Assert.Equal("UnActive", (await f.Tickets.Pass(c.Sn)).Status);
        await AssertEntryTicket(f, first, b.Id);
        await AssertEntryTicket(f, second, b.Id);
    }

    [Fact]
    public async Task Payment_05_08_ShouldStillDenyAdmissionAfterDisabledMemberPays()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS", paymentState: PaymentState.UnPaid);
        using var db = f.Tickets.Open();
        Assert.Equal(1, await db.ExecuteAsync(
            "UPDATE dbo.users SET usr_active=0 WHERE usr_id=@Student AND usr_name=@Marker",
            new { f.Student, f.Tickets.Marker }));
        await f.Tickets.CollectOriginal(f.Student, await f.Tickets.OrderId(f.Pass));
        await AssertGateDenial(f, "GYM_ACCOUNT_INACTIVE");
    }

    [Fact]
    public async Task Payment_05_15_ShouldSerializeAdmissionWithCollection()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS", paymentState: PaymentState.UnPaid);
        var order = await f.Tickets.OrderId(f.Pass);
        var actor = await f.Tickets.Operator();
        var entry = Enter(f);
        await Task.WhenAll(entry, f.Tickets.Pay(order, actor)).WaitAsync(TimeSpan.FromSeconds(25));
        await AssertEntryTicket(f, await entry, f.Pass.Id);
        var row = Assert.Single(await f.Tickets.Issuance(f.Student));
        Assert.Equal("Paid", row.CurrentPayment);
        Assert.Equal(f.Pass.Id, row.CurrentId);
    }

    [Fact]
    public async Task List_05_08_ShouldCollectFromDisabledMemberAccount()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS", paymentState: PaymentState.UnPaid);
        using var db = f.Tickets.Open();
        Assert.Equal(1, await db.ExecuteAsync("UPDATE dbo.users SET usr_active=0 WHERE usr_id=@Student AND usr_name=@Marker",
            new { f.Student, f.Tickets.Marker }));
        await using var host = new StudentQueryScenario(f.Tickets.Clock);
        using var client = host.Client(await f.Tickets.Operator());
        (await client.StudentsPage(f.Tickets.Marker)).OnlyStudent(f.Student);
        var order = Assert.Single((await client.Account(f.Student)).Rows("orders"));
        Assert.True(order.Field("canPay").GetBoolean());
        Assert.Equal(100m, order.Field("outstandingAmount").GetDecimal());
        Assert.Equal(100m, order.Field("actualAmount").GetDecimal());
        var id = Assert.IsType<string>(order.Field("orderId").GetString());
        Assert.Equal(await f.Tickets.OrderId(f.Pass), id);
        await f.Tickets.CollectOriginal(f.Student, id);
        Assert.Empty((await client.StudentsPage(f.Tickets.Marker)).Rows());
        Assert.Equal(0m, (await client.Account(f.Student)).Field("totalOutstandingAmount").GetDecimal());
        Assert.False(await db.ExecuteScalarAsync<bool>("SELECT usr_active FROM dbo.users WHERE usr_id=@Student", new { f.Student }));
        await AssertGateDenial(f, "GYM_ACCOUNT_INACTIVE");
    }
}
