using gym_system.Application.TicketsUseCase.Queries;
using gym_system.Application.TicketsUseCase.Services;
using gym_system.Domain.Entities.Tickets;
using gym_system.Domain.Repositories;

namespace gym_system.Infrastructures.Queries.TicketPasses;

internal sealed class InMemoryStudentTicketAccountQueryService(InMemoryStore store, MemoryCancellationRecords records)
    : IStudentTicketAccountQueryService
{
    public Task<StudentTicketAccountResult> GetByStudentIdAsync(string studentId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var data = new MemoryTicketRows(store);
        var owners = data.Passes.ToDictionary(p => p.Ticket.Id, p => p.Ticket.OwnerId);
        var evidence = records.Evidence.Select(e => e.PassId != null && owners.GetValueOrDefault(e.PassId) != e.OwnerId
            ? e with { ConflictingOwner = true } : e).ToArray();
        return Task.FromResult(StudentTicketAccountPolicy.Evaluate(studentId, data.Orders, data.Lines, data.Passes, evidence));
    }
}

// Map committed external IDs to global serials so cross-order references remain detectable.
internal sealed class MemoryTicketRows
{
    public List<AccountPurchase> Orders { get; } = [];
    public List<OrderLine> Lines { get; } = [];
    public List<AccountPass> Passes { get; } = [];

    // Match SQL decimal(10,2) JSON scale without rounding higher-precision input.
    private static decimal Money(decimal value) => value + 0.00m;

    public MemoryTicketRows(InMemoryStore store)
    {
        var orders = new Dictionary<string, int>();
        var items = new Dictionary<string, int>();
        foreach (var o in store.Orders)
        {
            var sn = Orders.Count + 1;
            orders.Add(o.Id, sn);
            Orders.Add(new(new(sn, o.Id, o.BuyerId, o.PaymentState.ToString(), Money(o.ActualAmount)), o.BuyAt));
            foreach (var i in o.Items)
            {
                var item = Lines.Count + 1;
                items.Add(i.Id, item);
                Lines.Add(new(i.OrderId == o.Id ? sn : 0, item, i.Type.ToString(), i.PaymentState.ToString(),
                    i.PaidAt, i.Quantity, Money(i.UnitPrice), Money(i.TotalAmount), Money(i.ActualAmount)));
            }
        }
        foreach (var p in store.Passes)
        {
            var pack = p.Plan.Type == TicketPlanType.Pack;
            Passes.Add(new(new(Passes.Count + 1, p.Id, orders.GetValueOrDefault(p.OrderId),
                items.GetValueOrDefault(p.OrderItemId), p.OwnerId, p.ValidStatus.ToString(), p.RenewedFromPassSn,
                pack ? p.CreditsTotal : null, pack ? p.CreditsRemaining : null, pack),
                p.Plan.Id, p.Plan.Name, pack ? "PACK" : "M_PASS", p.ValidStartDate?.ToDateTime(TimeOnly.MinValue),
                p.ValidEndDate?.ToDateTime(TimeOnly.MinValue)));
        }
    }
}
