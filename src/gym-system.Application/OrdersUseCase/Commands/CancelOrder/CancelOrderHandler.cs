using gym_system.Application.OrdersUseCase.Services;

namespace gym_system.Application.OrdersUseCase.Commands.CancelOrder;

public sealed class CancelOrderHandler(UnpaidTicketOrderCancellationService service)
{
    public Task Handle(string orderId, string? reason, string operatorId, CancellationToken ct = default) =>
        service.CancelAsync(orderId, reason, operatorId, ct);
}
