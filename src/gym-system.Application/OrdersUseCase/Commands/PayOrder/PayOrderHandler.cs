using gym_system.Application.OrdersUseCase.Services;

namespace gym_system.Application.OrdersUseCase.Commands.PayOrder
{
    public sealed class PayOrderHandler(UnpaidTicketOrderPaymentService paymentService)
    {
        public Task Handle(PayOrderCommand command, CancellationToken ct = default) =>
            paymentService.PayAsync(command.OrderId, command.PaymentMethod, command.OperatorId, ct);
    }
}
