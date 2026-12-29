using System.Globalization;
using gym_system.Application.MembersUseCase.Queries.GetStudentMemberList;
using gym_system.Application.TicketsUseCase.Services;
using gym_system.Domain.Enums;
using gym_system.Infrastructures.Queries.TicketPasses;

namespace gym_system.Infrastructures.Queries.Students;

internal sealed class InMemoryStudentMemberListQueryService(InMemoryStore store) : IStudentMemberListQueryService
{
    public Task<StudentMemberListResult> QueryAsync(GetStudentMemberListQuery query, DateOnly today, CancellationToken ct)
    {
        var data = new MemoryTicketRows(store);
        var date = today.ToDateTime(TimeOnly.MinValue);
        var visible = (from pass in data.Passes
                       let p = pass.Ticket
                       join order in data.Orders on p.OrderSn equals order.Header.OrderSn
                       join line in data.Lines on p.ItemSn equals line.OrderItemSn
                       where p.OwnerId == order.Header.BuyerId && StudentTicketAccountPolicy.Visible(order.Header.PaymentState, line, p)
                       select new { Pass = pass, line.PaymentState, order.CreatedAt,
                           Active = p.Status == "Active" && (pass.ValidEndDate == null || pass.ValidEndDate >= date) })
                      .ToLookup(x => x.Pass.Ticket.OwnerId);
        var keyword = query.Keyword?.Trim() ?? "";
        var debt = query.PaymentStates.Contains("UnPaid");
        var students = store.UserRoles.Where(r => r.RoleCode == UserRoleCode.Student).Select(r => r.UserId).ToHashSet();
        students.IntersectWith(store.Profiles.Select(p => p.UserId));
        var rows = new List<StudentMemberListItem>();
        foreach (var user in store.Users.Where(u => students.Contains(u.Id)))
        {
            ct.ThrowIfCancellationRequested();
            if (!user.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                && !user.Phone.Contains(keyword, StringComparison.OrdinalIgnoreCase)) continue;
            var tickets = visible[user.Id];
            if (debt && !tickets.Any(t => t.PaymentState == "UnPaid")) continue;
            var selected = tickets.Where(t => t.Active).MinBy(t => (t.CreatedAt, t.Pass.Ticket.Sn))
                ?? tickets.MaxBy(t => (t.CreatedAt, t.Pass.Ticket.Sn));
            var pass = selected?.Pass;
            var display = pass?.Ticket.Status;
            if (display == "Active" && pass?.ValidEndDate is DateTime end && end < date.AddDays(8))
                display = end < date ? "Expire" : "Expiring";
            if (!debt)
            {
                if (query.ValidStates.Length > 0 && !query.ValidStates.Contains(display)
                    && !(display == "Expiring" && query.ValidStates.Contains("Active"))) continue;
                if (query.PaymentStates.Length > 0 && !query.PaymentStates.Contains(selected?.PaymentState)) continue;
            }
            rows.Add(new()
            {
                Id = user.Id, Name = user.Name, Phone = user.Phone, CurrentPassId = pass?.Ticket.Id,
                CurrentPlanName = pass?.PlanName, ValidStatus = pass?.Ticket.Status, DisplayValidState = display,
                ValidEndDate = pass?.ValidEndDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                PaymentState = selected?.PaymentState
            });
        }
        var page = rows.OrderBy(r => r.DisplayValidState switch
        {
            "Expiring" => 0, "Active" => 1, "UnActive" => 2, "Expire" => 3, "Depleted" => 4, "Cancelled" => 5, _ => 6
        }).ThenByDescending(r => r.PaymentState == "UnPaid").ThenBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
          .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToArray();
        return Task.FromResult(new StudentMemberListResult(page, query.Page, query.PageSize, rows.Count));
    }
}
