using Dapper;
using gym_system.Application.OrdersUseCase.Commands.PayOrder;
using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace gym_system.Api.Tests;

internal static class PaymentScenario
{
    public static async Task<string> Operator(this TicketSqlFixture f, string role = "Admin", bool active = true)
    {
        var id = await f.AddStudent();
        using var db = f.Open();
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE dbo.users SET usr_active=@active WHERE usr_id=@id AND usr_name=@Marker
            """, new { id, active, f.Marker }));
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE r SET bmc_role_id=b.bmc_role_id FROM dbo.user_role r
            JOIN dbo.bmc_role b ON b.bmc_role_code=@role WHERE r.usr_id=@id
            """, new { id, role }));
        return id;
    }

    public static async Task<string> OrderId(this TicketSqlFixture f, SqlPassState p)
    {
        using var db = f.Open();
        return await db.QuerySingleAsync<string>("SELECT orders_id FROM dbo.orders WHERE orders_sn=@OrderSn", p);
    }

    public static async Task Pay(this TicketSqlFixture f, string order, string actor)
    {
        using var scope = f.Provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PayOrderHandler>().Handle(new PayOrderCommand
        {
            OrderId = order, PaymentMethod = "Cash", OperatorId = actor
        });
    }

    // Read immediately after Handle, before the next admission or lifecycle operation.
    public static async Task CollectOriginal(this TicketSqlFixture f, string user, string order)
    {
        var actor = await f.Operator();
        var rows = await f.Issuance(user);
        Assert.Contains(rows, x => x.OrderId == order && x.OrderState == "UnPaid");
        var hit = rows.Any(x => x.OrderId == order && x.PassId != null && x.PassId == x.CurrentId);
        var before = await f.ReadPayment(user, order);
        await f.Pay(order, actor);
        var after = await f.ReadPayment(user, order);
        Assert.Equal(rows.Length, (await f.Issuance(user)).Length);
        Assert.Equal(before.Passes, after.Passes);
        Assert.Equal(before.Profile, after.Profile);
        Assert.Equal(hit ? "Paid" : before.Payment, after.Payment);
        Assert.Equal(before.Amounts, after.Amounts);
        Assert.Equal(before.Usage, after.Usage);
        Assert.Equal(rows.Select(x => x with
        {
            OrderState = x.OrderId == order ? "Paid" : x.OrderState,
            ItemState = x.OrderId == order ? "Paid" : x.ItemState,
            PaidAt = x.OrderId == order ? f.Clock.Now() : x.PaidAt,
            CurrentPayment = hit ? "Paid" : x.CurrentPayment
        }).ToArray(), await f.Issuance(user));
        await f.CheckAudit(order, actor, f.Clock.Now());
    }

    public static async Task CheckAudit(this TicketSqlFixture f, string order, string actor, DateTime at)
    {
        using var db = f.Open();
        var n = await db.QuerySingleAsync<int>("""
            SELECT COUNT(*) FROM dbo.orders o JOIN dbo.order_items i ON i.orders_sn=o.orders_sn
            WHERE o.orders_id=@order AND o.orders_overall_payment_state='Paid'
              AND o.orders_up_pn=@actor AND o.orders_up_dt=@at AND i.order_items_up_pn=@actor
              AND i.order_items_up_dt=@at AND i.order_items_paid_at=@at
              AND i.order_items_payment_method='Cash' AND i.order_items_payment_state='Paid'
            """, new { order, actor, at });
        Assert.True(n > 0, "No paid item matched the authenticated operator, receipt time and Cash audit fields");
        Assert.Equal(await db.QuerySingleAsync<int>("""
            SELECT COUNT(*) FROM dbo.order_items i JOIN dbo.orders o ON i.orders_sn=o.orders_sn
            WHERE o.orders_id=@order
            """, new { order }), n);
    }

    public static async Task<PaymentImage> ReadPayment(this TicketSqlFixture f, string user, string order)
    {
        using var db = f.Open();
        return await db.QuerySingleAsync<PaymentImage>("""
            SELECT
            (SELECT p.* FROM dbo.sdt_ticket_pass p WHERE p.owner_id=@user OR p.orders_sn=o.orders_sn
             ORDER BY p.pass_sn FOR JSON PATH, INCLUDE_NULL_VALUES) Passes,
            (SELECT u.* FROM dbo.sdt_ticket_usage_log u JOIN dbo.sdt_ticket_pass p ON p.pass_id=u.pass_id
             WHERE p.owner_id=@user ORDER BY u.usage_sn FOR JSON PATH, INCLUDE_NULL_VALUES) [Usage],
            (SELECT s.sdt_cur_ticket_id,s.sdt_cur_ticket_type,s.sdt_cur_ticket_valid_state,
                s.sdt_cur_ticket_remain_count,s.sdt_cur_ticket_expire_dt,s.sdt_cur_ticket_up_dt
             FOR JSON PATH, INCLUDE_NULL_VALUES) Profile,
            s.sdt_cur_ticket_payment_state Payment,
            (SELECT o.orders_create_dt,o.order_buy_date,o.orders_actual_amount,o.orders_total_amount,
                i.order_items_sn,i.order_items_quantity,i.order_items_unit_price,i.order_items_actual_amount,
                i.order_items_total_amount,i.discount_type,i.discount_rate FROM dbo.order_items i
             WHERE i.orders_sn=o.orders_sn ORDER BY i.order_items_sn FOR JSON PATH, INCLUDE_NULL_VALUES) Amounts,
            (SELECT h.* FROM dbo.orders h WHERE h.orders_sn=o.orders_sn FOR JSON PATH, INCLUDE_NULL_VALUES) Header,
            (SELECT i.* FROM dbo.order_items i WHERE i.orders_sn=o.orders_sn ORDER BY i.order_items_sn
             FOR JSON PATH, INCLUDE_NULL_VALUES) Items
            FROM dbo.orders o CROSS JOIN dbo.sdt_profile s WHERE o.orders_id=@order AND s.usr_id=@user
            """, new { user, order });
    }
}

internal sealed record PaymentImage(string Passes, string Usage, string Profile, string? Payment,
    string Amounts, string Header, string Items);

internal sealed class PaymentAbort : Exception;

internal sealed class PaymentHooks
{
    public Func<Task>? BeforeBegin { get; set; }
    public Func<IServiceProvider, Task>? BeforeCommit { get; set; }

    public void Register(IServiceCollection services)
    {
        var type = services.Last(x => x.ServiceType == typeof(IUnitOfWork)).ImplementationType!;
        services.AddScoped<IUnitOfWork>(sp => new Work(
            (IUnitOfWork)ActivatorUtilities.CreateInstance(sp, type), this, sp));
    }

    private sealed class Work(IUnitOfWork inner, PaymentHooks hooks, IServiceProvider sp) : IUnitOfWork
    {
        public async Task BeginAsync(CancellationToken ct)
        {
            if (hooks.BeforeBegin != null) await hooks.BeforeBegin();
            await inner.BeginAsync(ct);
        }

        public async Task CommitAsync(CancellationToken ct)
        {
            if (hooks.BeforeCommit != null) await hooks.BeforeCommit(sp);
            await inner.CommitAsync(ct);
        }

        public Task RollbackAsync(CancellationToken ct) => inner.RollbackAsync(ct);
    }
}
