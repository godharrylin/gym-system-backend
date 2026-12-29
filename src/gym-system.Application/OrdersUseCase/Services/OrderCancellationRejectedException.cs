namespace gym_system.Application.OrdersUseCase.Services;

public sealed class OrderCancellationRejectedException(string reasonCode, string message,
    IReadOnlyList<string>? relatedPassIds = null) : Exception(message)
{
    public string ReasonCode { get; } = reasonCode;
    public IReadOnlyList<string> RelatedPassIds { get; } = relatedPassIds ?? [];
}
