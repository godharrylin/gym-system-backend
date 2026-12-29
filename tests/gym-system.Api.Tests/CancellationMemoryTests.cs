using System.Text.Json;
using gym_system.Domain.Entities.Orders;
using gym_system.Domain.Entities.Tickets;
using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace gym_system.Api.Tests;

public sealed class CancellationMemoryTests
{
    private static async Task<string> Image(IServiceProvider provider, Order order, List<TicketPass> passes)
    {
        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;
        var orders = sp.GetRequiredService<IOrderRepository>();
        var header = await orders.LockOrderAsync(order.Id, default);
        var items = await orders.LockItemsAsync(header!.OrderSn, default);
        var profile = await sp.GetRequiredService<IStudentProfileRepository>().FindByUserIdAsync(order.BuyerId, default);
        return JsonSerializer.Serialize(new { order, passes, header, items, profile!.CurrentTicket });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_06_02_06_15_ShouldPublishWholeOrder(bool queued)
    {
        var clock = new FixedTaipeiClock();
        await using var host = new CancellationHost(clock, memory: true);
        using var scope = host.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var (order, actor) = await PaymentMemoryTests.Seed(sp, 2);
        if (queued) await SeedNext(sp, order.BuyerId, clock);
        using var client = host.Client(actor);
        using var response = await client.Cancel(order.Id);
        Assert.Equal(204, (int)response.StatusCode);
        using var read = host.Services.CreateScope();
        var repo = read.ServiceProvider.GetRequiredService<IOrderRepository>();
        var header = await repo.LockOrderAsync(order.Id, default);
        Assert.Equal("Cancel", header!.PaymentState);
        var lines = await repo.LockItemsAsync(header.OrderSn, default);
        Assert.Equal(2, lines.Count);
        Assert.All(lines, item => Assert.Equal("Cancel", item.PaymentState));
        var profile = await read.ServiceProvider.GetRequiredService<IStudentProfileRepository>()
            .FindByUserIdAsync(order.BuyerId, default);
        Assert.Equal(queued ? "NEXT" : null, profile!.CurrentTicket?.TicketId);
        using var repeat = await client.Cancel(order.Id);
        await repeat.Conflict("ORDER_ALREADY_CANCELLED");
    }

    [Fact]
    public async Task Cancel_06_10_06_23_ShouldDiscardStagedChangesAndReleaseOwner()
    {
        var clock = new FixedTaipeiClock();
        await using var host = new CancellationHost(clock, memory: true);
        using var scope = host.Services.CreateScope();
        var passes = new List<TicketPass>();
        var (order, actor) = await PaymentMemoryTests.Seed(scope.ServiceProvider, 2, passes);
        passes.Add(await SeedNext(scope.ServiceProvider, order.BuyerId, clock));
        var before = await Image(host.Services, order, passes);
        string? staged = null;
        string? projected = null;
        host.Hooks.BeforeCommit = async sp =>
        {
            projected = (await sp.GetRequiredService<IStudentProfileRepository>()
                .FindByUserIdAsync(order.BuyerId, default))?.CurrentTicket?.TicketId;
            staged = await Image(host.Services, order, passes);
            throw new PaymentAbort();
        };
        using var client = host.Client(actor);
        using var response = await client.Cancel(order.Id);
        Assert.Equal(500, (int)response.StatusCode);
        Assert.DoesNotContain(nameof(PaymentAbort), await response.Content.ReadAsStringAsync());
        Assert.Equal("NEXT", projected);
        Assert.Equal(before, staged);
        Assert.Equal(before, await Image(host.Services, order, passes));
        host.Hooks.BeforeCommit = null;
        using var retry = await client.Cancel(order.Id).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(204, (int)retry.StatusCode);
    }

    private static async Task<TicketPass> SeedNext(IServiceProvider sp, string user, IClock clock)
    {
        var plan = (await sp.GetRequiredService<ITicketPlanRepository>().GetActiveByIdAsync("T_003", default))!;
        var at = clock.Now().AddDays(-1);
        var order = Order.Create("QUEUE", user, "S", plan.Price, plan.Price, OrderOverallPaymentState.UnPaid, user, at);
        order.AddItem(OrderItem.CreateTicketItem("Q", order.Id, plan.Id, plan.Name, plan.Price, plan.Price,
            plan.Price, UnitType.Pieces, 1, 0, null, null, null, OrderItemPaymentMethod.Cash, OrderItemPaymentState.UnPaid, at));
        var next = TicketPass.IssueQueued("NEXT", user, order.Id, "Q", plan, PaymentState.UnPaid, at);
        var saved = await sp.GetRequiredService<IOrderRepository>().AddAsync(order, default);
        await sp.GetRequiredService<ITicketPassRepository>().AddRangeAsync([next], saved, default);
        return next;
    }
}
