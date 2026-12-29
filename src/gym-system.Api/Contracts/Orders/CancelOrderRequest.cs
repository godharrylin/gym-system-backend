namespace gym_system.Api.Contracts.Orders;

public sealed record CancelOrderRequest(string? Reason, string[]? PassIds = null);
