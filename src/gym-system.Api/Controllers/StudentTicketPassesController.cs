using System.Globalization;
using gym_system.Api.Contracts.TicketPasses;
using gym_system.Application.TicketsUseCase.Queries;
using Microsoft.AspNetCore.Mvc;

namespace gym_system.Api.Controllers
{
    [Microsoft.AspNetCore.Authorization.Authorize]
    [ApiController]
    [Route("api/v1/students/{studentId}/ticket-passes")]
    public sealed class StudentTicketPassesController : ControllerBase
    {
        private readonly GetStudentTicketPassesHandler _handler;

        public StudentTicketPassesController(GetStudentTicketPassesHandler handler)
        {
            _handler = handler;
        }

        [HttpGet]
        public async Task<ActionResult<GetStudentTicketPassesResponse>> GetAsync(
            [FromRoute] string studentId,
            CancellationToken ct)
        {
            try
            {
                var result = await _handler.Handle(studentId, User.FindFirst("sub")?.Value, ct);
                return Ok(new GetStudentTicketPassesResponse
                {
                    TotalOutstandingAmount = result.TotalOutstandingAmount,
                    Orders = result.Orders.Select(o => new StudentOrderDto(o.OrderId, o.PaymentStatus,
                        o.PurchasedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        FormatTaipeiTimestamp(o.PurchasedAt), o.ActualAmount, o.OutstandingAmount, o.TicketCount,
                        o.CanPay, o.CanCancelOrder, o.CancellationReasonCode, o.RelatedPassIds)).ToArray(),
                    TicketPasses = result.TicketPasses.Select(x => new StudentTicketPassDto
                    {
                        OrderId = x.OrderId,
                        PurchasedAt = x.PurchasedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        PurchasedAtTimestamp = FormatTaipeiTimestamp(x.PurchasedAt),
                        PassId = x.Pass.Ticket.Id,
                        PlanCode = x.Pass.PlanCode,
                        PlanName = x.Pass.PlanName,
                        PlanType = x.Pass.PlanType,
                        ValidStatus = x.Pass.Ticket.Status,
                        PaymentStatus = x.PaymentStatus,
                        UnitPrice = x.UnitPrice,
                        PaidAt = x.PaidAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        PaidAtTimestamp = x.PaidAt is DateTime paid ? FormatTaipeiTimestamp(paid) : null,
                        ValidStartDate = x.Pass.ValidStartDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        ValidEndDate = x.Pass.ValidEndDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        CreditsTotal = x.Pass.Ticket.Total,
                        CreditsRemaining = x.Pass.Ticket.Remaining,
                        CanCancel = x.CanCancel
                    }).ToList()
                });
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new { code = "STUDENT_NOT_FOUND", message = ex.Message });
            }
            catch (gym_system.Application.Common.ForbiddenException)
            {
                return Forbid();
            }
        }

        private static string FormatTaipeiTimestamp(DateTime value)
        {
            var localTime = DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
            return new DateTimeOffset(localTime, TimeSpan.FromHours(8))
                .ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
        }
    }
}
