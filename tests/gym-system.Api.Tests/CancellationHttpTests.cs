using Dapper;
using gym_system.Application.Common;
using gym_system.Application.TicketsUseCase.Commands.CancelQueuedRenewal;
using gym_system.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class CancellationHttpTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \t ")]
    public async Task Cancel_06_07_ShouldRequireReason(string? reason)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var order = await f.Buy(f.Cart(user, await f.AddPlan()));
        var before = await f.ReadPayment(user, order);
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(await f.Operator());
        using var response = await client.Cancel(order, reason == null ? new { } : new { reason });
        await response.Code(400, "CANCELLATION_REASON_REQUIRED");
        Assert.Equal(before, await f.ReadPayment(user, order));
        Assert.Equal(0, await f.AuditCount(order));
    }

    [Fact]
    public async Task Cancel_06_05_ShouldIdentifyMissingOrder()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(await f.Operator());
        using var response = await client.Cancel(Guid.NewGuid().ToString("N"));
        await response.Code(404, "ORDER_NOT_FOUND");
    }

    [Theory]
    [InlineData(false, "anonymous", 401)]
    [InlineData(false, "Student", 403)]
    [InlineData(false, "inactive", 403)]
    [InlineData(false, "revoked", 403)]
    [InlineData(false, "Admin", 204)]
    [InlineData(false, "Staff", 204)]
    [InlineData(true, "anonymous", 401)]
    [InlineData(true, "Student", 403)]
    [InlineData(true, "inactive", 403)]
    [InlineData(true, "revoked", 403)]
    [InlineData(true, "Admin", 409)]
    public async Task Cancel_06_05_ShouldProtectBothRoutes(bool legacy, string role, int expected)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var source = await f.SeedPass(user, plan, "Active", f.Clock.Now().Date, f.Clock.Now().Date.AddDays(8));
        var pass = await f.SeedPass(user, plan, source: source.Sn, paymentState: PaymentState.UnPaid);
        var order = await f.OrderId(pass);
        using var db = f.Open();
        var actor = role == "anonymous" ? null : await f.Operator(
            role is "inactive" or "revoked" ? "Staff" : role, role != "inactive");
        if (role == "revoked")
            Assert.Equal(1, await db.ExecuteAsync("UPDATE dbo.user_role SET user_role_is_active=0 WHERE usr_id=@actor", new { actor }));
        if (expected == 204)
            Assert.Equal(1, await db.ExecuteAsync("UPDATE dbo.users SET usr_active=0 WHERE usr_id=@user", new { user }));
        var before = await f.ReadPayment(user, order);
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(actor);
        using var response = legacy ? await client.PostAsync($"/api/v1/ticket-passes/{pass.Id}/cancel", null)
            : await client.Cancel(order, new { reason = "櫃台誤購", operatorId = user });
        Assert.Equal(expected, (int)response.StatusCode);
        if (expected == 204)
        {
            Assert.False(await db.ExecuteScalarAsync<bool>("SELECT usr_active FROM dbo.users WHERE usr_id=@user", new { user }));
            Assert.Equal("Cancelled", (await f.Pass(pass.Sn)).Status);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.order_audit_logs WHERE orders_sn=CONVERT(nvarchar(50),@OrderSn) AND operator_id=@actor",
                new { pass.OrderSn, actor }));
        }
        else
        {
            Assert.Equal(before, await f.ReadPayment(user, order));
            Assert.Equal(0, await f.AuditCount(order));
        }
    }

    [Theory]
    [InlineData("Student")]
    [InlineData("inactive")]
    [InlineData("unpaid")]
    [InlineData("mixed")]
    public async Task Cancel_06_05_ShouldCloseLegacyHandlerBypass(string scenario)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var actor = await f.Operator(scenario == "Student" ? "Student" : "Staff", scenario != "inactive");
        var plan = await f.AddPlan();
        var source = await f.SeedPass(user, plan, "Active", f.Clock.Now().Date, f.Clock.Now().Date.AddDays(8));
        var pass = await f.SeedPass(user, plan, source: source.Sn,
            paymentState: scenario == "unpaid" ? PaymentState.UnPaid : PaymentState.Paid);
        using var db = f.Open();
        if (scenario == "mixed")
            Assert.Equal(1, await db.ExecuteAsync(
                "UPDATE dbo.orders SET orders_overall_payment_state='UnPaid' WHERE orders_sn=@OrderSn", pass));
        var order = await f.OrderId(pass);
        var before = await f.ReadPayment(user, order);
        using var scope = f.Provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<CancelQueuedRenewalHandler>();
        if (scenario is "Student" or "inactive")
            await Assert.ThrowsAsync<ForbiddenException>(() => handler.Handle(pass.Id, actor));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => handler.Handle(pass.Id, actor));
        Assert.Equal(before, await f.ReadPayment(user, order));
    }
}
