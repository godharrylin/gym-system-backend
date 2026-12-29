using gym_system.Application.OrdersUseCase.Commands.CancelOrder;
using gym_system.Application.OrdersUseCase.Services;
using gym_system.Application.Common;
using Microsoft.AspNetCore.Authorization;
using gym_system.Api.Contracts.Orders;
using gym_system.Application.OrdersUseCase.Commands.CreateOrder;
using gym_system.Application.OrdersUseCase.Commands.PayOrder;
using gym_system.Domain.Enums;
using gym_system.Domain.Exceptions;
using Microsoft.AspNetCore.Mvc;

namespace gym_system.Api.Controllers
{
    [ApiController]
    [Route("api/v1/orders")]
    public sealed class OrdersController : ControllerBase
    {
        private readonly CreateOrderHandler _handler;
        private readonly PayOrderHandler _payHandler;

        public OrdersController(CreateOrderHandler handler, PayOrderHandler payHandler)
        {
            _handler = handler;
            _payHandler = payHandler;
        }

        [Authorize]
        [HttpPost("{orderId}/cancel")]
        public async Task<IActionResult> CancelAsync(string orderId,
            [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] CancelOrderRequest? request,
            [FromServices] CancelOrderHandler handler, CancellationToken ct)
        {
            if (request?.PassIds is { Length: > 0 })
                return BadRequest(new { code = "PARTIAL_CANCELLATION_NOT_ALLOWED", message = "僅能整單取消" });
            try
            {
                await handler.Handle(orderId, request?.Reason, User.FindFirst("sub")?.Value ?? string.Empty, ct);
                return NoContent();
            }
            catch (ForbiddenException) { return Forbid(); }
            catch (OrderCancellationRejectedException ex)
            {
                return ex.ReasonCode switch
                {
                    "ORDER_NOT_FOUND" => NotFound(new { code = ex.ReasonCode, ex.Message }),
                    "CANCELLATION_REASON_REQUIRED" => BadRequest(new { code = ex.ReasonCode, ex.Message }),
                    _ => Conflict(new { code = "ORDER_CANCELLATION_REJECTED", ex.ReasonCode, ex.Message, ex.RelatedPassIds })
                };
            }
            catch
            {
                return StatusCode(500, new { message = "取消失敗，請稍後再試" });
            }
        }

        [Authorize]
        [HttpPost("{orderId}/pay")]
        public async Task<IActionResult> PayAsync(
            [FromRoute] string orderId,
            [FromBody] PayOrderRequest request,
            CancellationToken ct)
        {
            try
            {
                await _payHandler.Handle(
                    new PayOrderCommand
                    {
                        OrderId = orderId,
                        PaymentMethod = request.PaymentMethod,
                        OperatorId = User.FindFirst("sub")?.Value ?? string.Empty
                    },
                    ct);
                return NoContent();
            }
            catch (ForbiddenException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(new { code = "ORDER_PAYMENT_REJECTED", message = ex.Message });
            }
        }

        [HttpPost]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult<CreateOrderResponse>> CreateAsync(
            [FromBody] CreateOrderRequest request,
            CancellationToken ct)
        {
            try
            {
                var command = new CreateOrderCommand
                {
                    BuyerId = request.BuyerId,
                    PaymentStatus = ParsePaymentStatus(request.PaymentStatus),
                    PaymentMethod = request.PaymentMethod,
                    TicketPurchase = new TicketPurchaseOrderInput
                    {
                        TicketPlanKindCode = request.TicketPurchase.TicketPlanKindCode,
                        BeneficiaryStudentIds = request.TicketPurchase.BeneficiaryStudentIds,
                        Quantity = request.TicketPurchase.Quantity
                    },
                    OperatorId = User.FindFirst("sub")?.Value ?? string.Empty
                };

                var result = await _handler.Handle(command, ct);
                return Ok(new CreateOrderResponse
                {
                    Success = result.Success,
                    ErrorCode = null,
                    ErrorMessage = result.ErrorMessage,
                    OrderId = result.OrderId
                });
            }
            catch (ForbiddenException) { return Forbid(); }
            catch (KeyNotFoundException ex)
            {
                return NotFound(Fail("TICKET_PLAN_NOT_AVAILABLE", ex.Message));
            }
            catch (TicketPurchaseRejectedException ex)
            {
                return Conflict(Fail(ex.Code, ex.Message));
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(Fail("INVALID_TICKET_PURCHASE", ex.Message));
            }
            catch (RenewalSourceAlreadyUsedException ex)
            {
                return Conflict(Fail("RENEWAL_SOURCE_ALREADY_USED", ex.Message));
            }
            catch
            {
                return StatusCode(
                    StatusCodes.Status500InternalServerError,
                    Fail("TICKET_PURCHASE_FAILED", "購買建立失敗，請稍後再試"));
            }
        }

        private static PaymentState ParsePaymentStatus(string status)
        {
            if (status.Equals("PAID", StringComparison.OrdinalIgnoreCase)
                || status.Equals("Paid", StringComparison.OrdinalIgnoreCase))
            {
                return PaymentState.Paid;
            }

            if (status.Equals("UNPAID", StringComparison.OrdinalIgnoreCase)
                || status.Equals("UnPaid", StringComparison.OrdinalIgnoreCase))
            {
                return PaymentState.UnPaid;
            }

            throw new InvalidOperationException("付款狀態不支援");
        }

        private static CreateOrderResponse Fail(string code, string message)
        {
            return new CreateOrderResponse
            {
                Success = false,
                ErrorCode = code,
                ErrorMessage = message,
                OrderId = null
            };
        }
    }
}
