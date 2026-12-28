using System.Data;
using Dapper;
using gym_system.Application.OrdersUseCase.Commands.CreateOrder;
using gym_system.Domain.Enums;
using gym_system.Domain.Exceptions;
using gym_system.Domain.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class TicketPurchaseIssuanceConcurrencySqlTests
{
    [Theory]
    [InlineData(PaymentState.Paid, PaymentState.Paid)]
    [InlineData(PaymentState.Paid, PaymentState.UnPaid)]
    [InlineData(PaymentState.UnPaid, PaymentState.UnPaid)]
    public async Task Purchase_02_11_ShouldKeepOrdersSeparate_WhenBuyingConcurrently(
        PaymentState first, PaymentState second)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var a = await f.AddPlan(price: 100);
        var b = await f.AddPlan(price: 200);
        var commands = new[] { f.Cart(user, a, first), f.Cart(user, b, second) };
        var results = await Race(f, commands[0], commands[1]);
        Assert.All(results, r => Assert.Null(r.Rejection));
        Assert.NotEqual(results[0].Order, results[1].Order);
        var rows = await f.Issuance(user);
        Assert.Equal(2, rows.Length);
        for (var index = 0; index < commands.Length; index++)
        {
            var row = Assert.Single(rows, x => x.OrderId == results[index].Order);
            var command = commands[index];
            row.Verify(user, results[index].Order, command.TicketPurchase.TicketPlanKindCode,
                command.PaymentStatus, f.Clock.Now());
            Assert.Equal(index == 0 ? 100m : 200m, row.Amount);
            Assert.Equal(1, row.Quantity);
            Assert.Null(row.Source);
        }
        Assert.NotEqual(rows[0].ItemSn, rows[1].ItemSn);
        Assert.NotEqual(rows[0].PassSn, rows[1].PassSn);
        var active = rows.SingleOrDefault(x => x.Status == "Active");
        if (first == PaymentState.Paid || second == PaymentState.Paid) Assert.NotNull(active);
        Assert.Equal(active?.PassId, rows[0].CurrentId);
        Assert.All(rows, r => Assert.Equal(r == active ? "Active" : "UnActive", r.Status));
    }

    [Theory]
    [InlineData(PaymentState.Paid)]
    [InlineData(PaymentState.UnPaid)]
    public async Task Purchase_02_12_ShouldAllowOneRenewal_WhenSourceIsContested(PaymentState state)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        await f.Buy(f.Cart(user, await f.AddPlan(), PaymentState.Paid));
        var source = Assert.Single(await f.Issuance(user));
        Assert.Equal("Active", source.Status);
        f.Clock.Value = f.Clock.Value.AddDays(25);
        var plan = await f.AddPlan(rule: "RENEWAL");
        var results = await Race(f, f.Cart(user, plan, state), f.Cart(user, plan, state));
        var winner = Assert.Single(results, x => x.Order != null);
        var loser = Assert.Single(results, x => x.Rejection != null);
        Assert.Equal("RENEWAL_SOURCE_ALREADY_USED", loser.Rejection);
        var rows = await f.Issuance(user);
        Assert.Equal(2, rows.Length);
        Assert.Equal(source, rows[0]);
        rows[1].Verify(user, winner.Order, plan, state, f.Clock.Now());
        Assert.Equal(source.PassSn, rows[1].Source);
        Assert.Equal("UnActive", rows[1].Status);
        Assert.Equal(source.PassId, rows[1].CurrentId);
    }

    [Fact]
    public async Task Purchase_02_11_ShouldKeepOneUnpaidCurrent_WhenBothOrdersRace()
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var a = f.Cart(user, await f.AddPlan());
        var b = f.Cart(user, await f.AddPlan());
        var results = await Race(f, a, b);
        Assert.All(results, x => Assert.NotNull(x.Order));
        var rows = await f.Issuance(user);
        Assert.Equal(2, rows.Length);
        Assert.Equal(results.Select(x => x.Order).Order(), rows.Select(x => x.OrderId).Order());
        Assert.Equal(rows[0].Created, rows[1].Created);
        Assert.True(rows[0].PassSn < rows[1].PassSn);
        Assert.Equal("Active", rows[0].Status);
        Assert.Equal("UnActive", rows[1].Status);
        Assert.Equal(rows[0].PassId, rows[0].CurrentId);
        Assert.Equal("UnPaid", rows[0].CurrentPayment);
        Assert.Equal("Active", rows[0].CurrentStatus);
        Assert.All(rows, row => Assert.Null(row.PaidAt));
        for (var i = 0; i < 3; i++)
        {
            await f.Transaction(sp => sp.GetRequiredService<gym_system.Application.TicketsUseCase.Services.ICurrentTicketService>()
                .ReconcileAsync(user, f.Clock.Now(), f.Marker));
            Assert.Equal(rows, await f.Issuance(user));
        }
    }

    private sealed record Outcome(string? Order, string? Rejection);

    private static async Task<Outcome[]> Race(TicketSqlFixture f, CreateOrderCommand a, CreateOrderCommand b)
    {
        using var left = f.Provider.CreateScope();
        using var right = f.Provider.CreateScope();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        // SqlUnitOfWork.BeginAsync reuses the active scoped transaction when the handler enters.
        async Task<int> Begin(IServiceScope scope)
        {
            var sp = scope.ServiceProvider;
            await sp.GetRequiredService<IUnitOfWork>().BeginAsync(ct);
            var tx = TicketSqlFixture.ActiveTransaction(sp);
            return await tx.Connection!.QuerySingleAsync<int>("SELECT CAST(@@SPID AS int) WHERE @@TRANCOUNT=1",
                transaction: tx);
        }

        var connections = await Task.WhenAll(Begin(left), Begin(right));
        Assert.NotEqual(connections[0], connections[1]);
        Assert.NotSame(TicketSqlFixture.ActiveTransaction(left.ServiceProvider),
            TicketSqlFixture.ActiveTransaction(right.ServiceProvider));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<Outcome> Send(IServiceScope scope, CreateOrderCommand command)
        {
            var handler = scope.ServiceProvider.GetRequiredService<CreateOrderHandler>();
            await start.Task.WaitAsync(ct);
            try
            {
                var result = await handler.Handle(command, ct);
                Assert.True(result.Success);
                return new Outcome(Assert.IsType<string>(result.OrderId), null);
            }
            catch (TicketPurchaseRejectedException error)
            {
                return new Outcome(null, error.Code);
            }
        }

        var both = Task.WhenAll(Send(left, a), Send(right, b));
        start.SetResult();
        return await both;
    }
}
