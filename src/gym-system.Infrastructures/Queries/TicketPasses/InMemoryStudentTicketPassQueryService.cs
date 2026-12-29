using gym_system.Application.TicketsUseCase.Queries;

namespace gym_system.Infrastructures.Queries.TicketPasses;

internal sealed class InMemoryStudentTicketPassQueryService(InMemoryStore store) : IStudentTicketPassQueryService
{
    public Task<IReadOnlyList<StudentTicketPassResult>> GetByStudentIdAsync(string studentId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var data = new MemoryTicketRows(store);
        var history = from pass in data.Passes
                      let p = pass.Ticket
                      join line in data.Lines on p.ItemSn equals line.OrderItemSn
                      where p.OwnerId == studentId && line.PaymentState == "Paid" && line.PaidAt.HasValue
                      orderby line.PaidAt descending, p.Sn descending
                      select new StudentTicketPassResult
                      {
                          PassId = p.Id, PlanCode = pass.PlanCode, PlanName = pass.PlanName, PlanType = pass.PlanType,
                          ValidStatus = p.Status, PaymentStatus = line.PaymentState, UnitPrice = line.UnitPrice,
                          PaidAt = line.PaidAt.GetValueOrDefault(), ValidStartDate = pass.ValidStartDate,
                          ValidEndDate = pass.ValidEndDate, CreditsTotal = p.Total, CreditsRemaining = p.Remaining,
                          CanCancel = p.SourceSn.HasValue && p.Status == "UnActive" && (!p.IsPack || p.Remaining == p.Total)
                      };
        return Task.FromResult<IReadOnlyList<StudentTicketPassResult>>(history.ToArray());
    }
}
