using gym_system.Application.Common.Authorization;
using gym_system.Application.OrdersUseCase.Services;
using gym_system.Domain.Entities.Orders;
using gym_system.Domain.Entities.Tickets;
using gym_system.Domain.Repositories;
using gym_system.Infrastructures;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace gym_system.Api.Tests;

public sealed class CancellationTransactionTests
{
    private static ServiceProvider Provider(PaymentHooks hooks, string? fault = null)
    {
        var services = new ServiceCollection().AddInfrastructureInMemory();
        services.AddSingleton<IClock>(new FixedTaipeiClock());
        services.AddScoped<IUserPermissionService, UserPermissionService>();
        services.AddScoped<UnpaidTicketOrderCancellationService>();
        hooks.Register(services);
        if (fault != null)
        {
            var type = services.Last(d => d.ServiceType == typeof(IOrderCancellationRepository)).ImplementationType!;
            services.AddScoped<IOrderCancellationRepository>(sp => new Fault(
                (IOrderCancellationRepository)ActivatorUtilities.CreateInstance(sp, type), fault));
        }
        return services.BuildServiceProvider();
    }

    private static async Task Cancel(IServiceProvider provider, string actor)
    {
        using var scope = provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<UnpaidTicketOrderCancellationService>()
            .CancelAsync("ORD", " 誤購 ", actor);
    }

    [Theory]
    [InlineData("Requested", "ORDER_USAGE_PENDING")]
    [InlineData("NeedsReview", "ORDER_USAGE_REVIEW_REQUIRED")]
    [InlineData("Consume", "ORDER_TICKET_USED")]
    public async Task Memory_06_04_06_11_06_17_RejectsThenRechecks(string kind, string code)
    {
        using var provider = Provider(new());
        using var scope = provider.CreateScope();
        var (order, actor) = await PaymentMemoryTests.Seed(scope.ServiceProvider);
        var records = provider.GetRequiredService<MemoryCancellationRecords>();
        records.Evidence.Add(new("P0", order.BuyerId, kind, order.BuyAt));
        var error = await Assert.ThrowsAsync<OrderCancellationRejectedException>(() => Cancel(provider, actor));
        Assert.Equal(code, error.ReasonCode);
        Assert.Empty(records.Audit);
        if (kind == "Consume") return;
        records.Evidence.Clear();
        records.Evidence.Add(new("P0", order.BuyerId, "Released", order.BuyAt));
        await Cancel(provider, actor);
        Assert.Equal(2, records.Audit.Count);
    }

    [Fact]
    public async Task Memory_06_08_06_11_HoldsOwnerUntilPublishingOneBatch()
    {
        var hooks = new PaymentHooks();
        using var provider = Provider(hooks);
        using var scope = provider.CreateScope();
        var (order, actor) = await PaymentMemoryTests.Seed(scope.ServiceProvider, 2);
        var records = provider.GetRequiredService<MemoryCancellationRecords>();
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hooks.BeforeCommit = async sp =>
        {
            var header = await sp.GetRequiredService<IOrderRepository>().LockOrderAsync(order.Id, default);
            Assert.Equal("Cancel", header!.PaymentState);
            staged.SetResult();
            await release.Task;
        };
        var first = Cancel(provider, actor);
        await staged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = Cancel(provider, actor);
        try
        {
            Assert.False(second.IsCompleted);
            Assert.Empty(records.Audit);
            var header = await scope.ServiceProvider.GetRequiredService<IOrderRepository>().LockOrderAsync(order.Id, default);
            Assert.Equal("UnPaid", header!.PaymentState);
        }
        finally { release.SetResult(); }
        await first;
        var error = await Assert.ThrowsAsync<OrderCancellationRejectedException>(() => second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("ORDER_ALREADY_CANCELLED", error.ReasonCode);
        Assert.Single(records.Audit.Select(row => row.BatchId).Distinct());
        Assert.Equal(new int?[] { null, 1, 2 }, records.Audit.Select(row => row.ItemSn));
        Assert.All(records.Audit, row =>
        {
            Assert.Equal(actor, row.OperatorId);
            Assert.Equal("誤購", row.Reason);
            Assert.Equal(("UnPaid", "Cancel"), (row.OldValue, row.NewValue));
        });
    }

    [Theory]
    [InlineData("audit")]
    [InlineData("items")]
    [InlineData("snapshot")]
    public async Task Memory_06_10_06_23_DiscardsAllWrites(string stage)
    {
        using var provider = Provider(new(), stage);
        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;
        var passes = new List<TicketPass>();
        var (order, actor) = await PaymentMemoryTests.Seed(sp, 2, passes);
        var profile = sp.GetRequiredService<IStudentProfileRepository>();
        var before = (await profile.FindByUserIdAsync(order.BuyerId, default))!.CurrentTicket;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Cancel(provider, actor));
        Assert.Empty(provider.GetRequiredService<MemoryCancellationRecords>().Audit);
        Assert.Same(before, (await profile.FindByUserIdAsync(order.BuyerId, default))!.CurrentTicket);
        Assert.Equal(OrderOverallPaymentState.UnPaid, order.PaymentState);
        Assert.All(order.Items, i => Assert.Equal(OrderItemPaymentState.UnPaid, i.PaymentState));
        Assert.Equal(TicketValidStatus.Active, passes[1].ValidStatus);
        var repo = sp.GetRequiredService<IOrderRepository>();
        Assert.Equal("UnPaid", (await repo.LockOrderAsync(order.Id, default))!.PaymentState);
        await sp.GetRequiredService<IUnitOfWork>().BeginAsync(default);
        await sp.GetRequiredService<ITicketPassRepository>().LockOwnerAsync(order.BuyerId, default).WaitAsync(TimeSpan.FromSeconds(5));
        await sp.GetRequiredService<IUnitOfWork>().RollbackAsync(default);
    }

    private sealed class Fault(IOrderCancellationRepository inner, string stage) : IOrderCancellationRepository
    {
        public Task<CancellationSet> LockPassesAsync(LockedOrder order, CancellationToken ct) => inner.LockPassesAsync(order, ct);
        public Task<IReadOnlyList<UsageEvidence>> ReadEvidenceAsync(string owner, IReadOnlyList<CancellationPass> targets,
            CancellationToken ct) => inner.ReadEvidenceAsync(owner, targets, ct);
        public Task CancelAsync(CancellationWrite change, CancellationToken ct) =>
            inner.CancelAsync(stage == "items" ? change with { Order = change.Order with { Items = [] } } : change, ct);
        public async Task AuditAsync(CancellationWrite change, CancellationToken ct)
        {
            if (stage == "snapshot") throw new InvalidOperationException("after snapshot");
            await inner.AuditAsync(change, ct);
            throw new InvalidOperationException("after audit");
        }
    }
}
