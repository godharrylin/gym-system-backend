using gym_system.Application.Common.Authorization;
using gym_system.Application.OrdersUseCase.Commands.PayOrder;
using gym_system.Application.OrdersUseCase.Services;
using gym_system.Application.TicketPlansUseCase.Queries;
using gym_system.Domain.Entities.Members;
using gym_system.Domain.Entities.Orders;
using gym_system.Domain.Entities.Tickets;
using gym_system.Domain.Entities.Users;
using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;
using gym_system.Infrastructures;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace gym_system.Api.Tests;

public sealed class PaymentMemoryTests
{
    private sealed class Catalog : ITicketPlanCatalogQueryService
    {
        public Task<IReadOnlyList<TicketPlanResult>> GetActiveTicketPlansAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TicketPlanResult>>(
                [new TicketPlanResult { Id = "T_003", Name = "Monthly", Type = "MONTHLY", Price = 1960m }]);
    }

    private static ServiceProvider Provider(PaymentHooks hooks)
    {
        var services = new ServiceCollection().AddInfrastructureInMemory();
        services.AddSingleton<IClock>(new FixedTaipeiClock());
        services.AddSingleton<ITicketPlanCatalogQueryService>(new Catalog());
        services.AddScoped<ITicketPlanEligibilityService, TicketPlanEligibilityService>();
        services.AddScoped<RenewalTicketPassEligibilityService>();
        services.AddScoped<IUserPermissionService, UserPermissionService>();
        services.AddScoped<UnpaidTicketOrderPaymentService>();
        services.AddScoped<PayOrderHandler>();
        hooks.Register(services);
        return services.BuildServiceProvider();
    }

    internal static async Task<(Order Order, string Actor)> Seed(IServiceProvider sp, int count = 1, ICollection<TicketPass>? issued = null)
    {
        var now = sp.GetRequiredService<IClock>().Now().AddDays(-2);
        var users = sp.GetRequiredService<IUserRepository>();
        var roles = sp.GetRequiredService<IUserRoleRepository>();
        var user = await users.AddAsync(User.Rehydrate("S", "S", "0900000000", "test", true), default);
        var actor = await users.AddAsync(User.Rehydrate("A", "A", "0900000001", "test", true), default);
        await roles.AddRoleAsync(UserRole.Assign(user, UserRoleCode.Student, now, true), default);
        await roles.AddRoleAsync(UserRole.Assign(actor, UserRoleCode.Admin, now, true), default);
        var plan = (await sp.GetRequiredService<ITicketPlanRepository>().GetActiveByIdAsync("T_003", default))!;
        var order = Order.Create("ORD", user, "S", count * plan.Price, count * plan.Price,
            OrderOverallPaymentState.UnPaid, actor, now);
        var passes = new List<TicketPass>();
        for (int n = 0; n < count; n++)
        {
            var item = OrderItem.CreateTicketItem($"I{n}", order.Id, plan.Id, plan.Name, plan.Price, plan.Price,
                plan.Price, UnitType.Pieces, 1, 0, null, null, null, OrderItemPaymentMethod.Cash,
                OrderItemPaymentState.UnPaid, now);
            order.AddItem(item);
            passes.Add(TicketPass.IssueQueued($"P{n}", user, order.Id, item.Id, plan, PaymentState.UnPaid, now));
        }
        if (issued != null)
            foreach (var pass in passes) issued.Add(pass);
        passes[^1].Activate(DateOnly.FromDateTime(now));
        var saved = await sp.GetRequiredService<IOrderRepository>().AddAsync(order, default);
        await sp.GetRequiredService<ITicketPassRepository>().AddRangeAsync(passes, saved, default);
        await sp.GetRequiredService<IStudentProfileRepository>().AddAsync(
            StudentProfile.Rehydrate(user, null, passes[^1].ToSnapshot(now)), default);
        return (order, actor);
    }

    private static async Task Pay(IServiceProvider sp, string actor)
    {
        using var scope = sp.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PayOrderHandler>().Handle(new() { OrderId = "ORD", OperatorId = actor });
    }

    private static async Task<CurrentTicketSnapshot> Snapshot(IServiceProvider sp, Order order) =>
        (await sp.GetRequiredService<IStudentProfileRepository>().FindByUserIdAsync(order.BuyerId, default))!.CurrentTicket!;

    [Fact]
    public async Task Payment_05_11_ShouldSettleEveryMemoryItemWithoutChangingSnapshotTime()
    {
        using var sp = Provider(new PaymentHooks());
        var (order, actor) = await Seed(sp, 2);
        var before = await Snapshot(sp, order);
        await Pay(sp, actor);
        Assert.Equal(OrderOverallPaymentState.Paid, order.PaymentState);
        Assert.All(order.Items, i =>
        {
            Assert.Equal(OrderItemPaymentState.Paid, i.PaymentState);
            Assert.Equal(sp.GetRequiredService<IClock>().Now(), i.PaidAt);
        });
        var after = await Snapshot(sp, order);
        Assert.Equal("Paid", after.TicketPaymentState);
        Assert.Equal(before.TicketId, after.TicketId);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
    }

    [Fact]
    public async Task Payment_05_13_ShouldRestoreMemoryAfterCommitFailure()
    {
        var hooks = new PaymentHooks();
        using var sp = Provider(hooks);
        var (order, actor) = await Seed(sp);
        var before = await Snapshot(sp, order);
        hooks.BeforeCommit = async scope =>
        {
            Assert.Equal("Paid", (await Snapshot(scope, order)).TicketPaymentState);
            throw new PaymentAbort();
        };
        await Assert.ThrowsAsync<PaymentAbort>(() => Pay(sp, actor));
        Assert.Equal(OrderOverallPaymentState.UnPaid, order.PaymentState);
        Assert.Equal(OrderItemPaymentState.UnPaid, order.Items[0].PaymentState);
        Assert.Null(order.Items[0].PaidAt);
        var after = await Snapshot(sp, order);
        Assert.Equal("UnPaid", after.TicketPaymentState);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        hooks.BeforeCommit = null;
        await Pay(sp, actor);
        Assert.Equal("Paid", (await Snapshot(sp, order)).TicketPaymentState);
    }

    [Fact]
    public async Task Payment_05_04_ShouldWaitForFailedMemoryTransactionAndThenCollect()
    {
        var hooks = new PaymentHooks();
        using var sp = Provider(hooks);
        var (order, actor) = await Seed(sp);
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hooks.BeforeCommit = async _ =>
        {
            hooks.BeforeCommit = null;
            staged.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            throw new PaymentAbort();
        };
        var first = Pay(sp, actor);
        await Task.WhenAny(staged.Task, first).WaitAsync(TimeSpan.FromSeconds(5));
        if (first.IsCompleted) await first;
        var second = Pay(sp, actor);
        var finishedEarly = second.IsCompleted;
        release.SetResult();
        await Assert.ThrowsAsync<PaymentAbort>(() => first);
        var error = await Record.ExceptionAsync(() => second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(finishedEarly, "Second payment returned before the owner transaction released its lock");
        Assert.Null(error);
        Assert.Equal("Paid", (await Snapshot(sp, order)).TicketPaymentState);
    }
}
