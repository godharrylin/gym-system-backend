using Microsoft.AspNetCore.Authorization;
using gym_system.Application.Common;
using gym_system.Application.TicketsUseCase.Commands.CancelQueuedRenewal;
using Microsoft.AspNetCore.Mvc;

namespace gym_system.Api.Controllers
{
    [ApiController]
    [Route("api/v1/ticket-passes")]
    public sealed class TicketPassesController : ControllerBase
    {
        private readonly CancelQueuedRenewalHandler _cancelHandler;

        public TicketPassesController(CancelQueuedRenewalHandler cancelHandler)
        {
            _cancelHandler = cancelHandler;
        }

        [Authorize]
        [HttpPost("{passId}/cancel")]
        public async Task<IActionResult> CancelAsync(
            [FromRoute] string passId,
            CancellationToken ct)
        {
            try
            {
                await _cancelHandler.Handle(passId, User.FindFirst("sub")?.Value ?? string.Empty, ct);
                return NoContent();
            }
            catch (ForbiddenException) { return Forbid(); }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new { code = "TICKET_PASS_NOT_FOUND", message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(new { code = "TICKET_PASS_CANNOT_CANCEL", message = ex.Message });
            }
        }
    }
}
