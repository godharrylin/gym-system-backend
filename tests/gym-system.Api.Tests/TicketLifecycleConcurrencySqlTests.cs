using Dapper;
using gym_system.Application.TicketsUseCase.Services;
using gym_system.Domain.Entities.Members;
using gym_system.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class TicketLifecycleConcurrencySqlTests
{
    [Theory]
    [InlineData(PaymentState.Paid)]
    [InlineData(PaymentState.UnPaid)]
    public async Task Lifecycle_03_06_ShouldAgreeOnOneCurrentPass_WhenReconciliationsRace(PaymentState state)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var code = await f.AddPlan();
        var today = f.Clock.Now().Date;
        var old = await f.SeedPass(user, code, "Active", today.AddDays(-30), today.AddDays(-1),
            orderCreatedAt: today.AddDays(-30));
        var first = await f.SeedPass(user, code, orderCreatedAt: today.AddDays(-2), paymentState: state);
        var second = await f.SeedPass(user, code, orderCreatedAt: today.AddDays(-1));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;
        async Task<(int Spid, CurrentTicketSnapshot? Snapshot)> Run(IServiceProvider sp)
        {
            var tx = TicketSqlFixture.ActiveTransaction(sp);
            var spid = await tx.Connection!.QuerySingleAsync<int>("SELECT CAST(@@SPID AS int) WHERE @@TRANCOUNT=1",
                transaction: tx);
            if (Interlocked.Increment(ref arrivals) == 2) gate.SetResult();
            await gate.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var snapshot = await sp.GetRequiredService<ICurrentTicketService>()
                .ReconcileAsync(user, f.Clock.Now(), f.Marker);
            return (spid, snapshot);
        }

        // Each Transaction creates its own scope and commits independently before returning.
        var results = await Task.WhenAll(f.Transaction(Run), f.Transaction(Run));
        Assert.NotEqual(results[0].Spid, results[1].Spid);
        Assert.All(results, r =>
        {
            Assert.Equal(first.Id, r.Snapshot?.TicketId);
            Assert.Equal(state.ToString(), r.Snapshot?.TicketPaymentState);
        });
        var rows = await f.Issuance(user);
        var active = Assert.Single(rows, row => row.Status == "Active");
        Assert.Equal(first.Id, active.PassId);
        Assert.Equal(first.Id, active.CurrentId);
        Assert.Equal("Active", active.CurrentStatus);
        Assert.Equal(state.ToString(), active.CurrentPayment);
        Assert.Equal(active.End, active.CurrentExpiry);
        Assert.Equal("Expire", (await f.Pass(old.Sn)).Status);
        Assert.Equal("UnActive", (await f.Pass(second.Sn)).Status);
    }
}
