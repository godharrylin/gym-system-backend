namespace gym_system.Api.Contracts.TicketPasses
{
    public sealed class GetStudentTicketPassesResponse
    {
        public IReadOnlyList<StudentOrderDto> Orders { get; init; } = [];
        public decimal TotalOutstandingAmount { get; init; }
        public IReadOnlyList<StudentTicketPassDto> TicketPasses { get; init; } = [];
    }

    public sealed record StudentOrderDto(string OrderId, string PaymentStatus, string PurchasedAt,
        string PurchasedAtTimestamp, decimal ActualAmount, decimal OutstandingAmount, int TicketCount,
        bool CanPay, bool CanCancelOrder, string? CancellationReasonCode, string[] RelatedPassIds);

    public sealed class StudentTicketPassDto
    {
        public required string OrderId { get; init; }
        public required string PurchasedAt { get; init; }
        public required string PurchasedAtTimestamp { get; init; }
        public required string PassId { get; init; }
        public required string PlanCode { get; init; }
        public required string PlanName { get; init; }
        public required string PlanType { get; init; }
        public required string ValidStatus { get; init; }
        public required string PaymentStatus { get; init; }
        public required decimal UnitPrice { get; init; }
        public string? PaidAt { get; init; }
        public string? PaidAtTimestamp { get; init; }
        public string? ValidStartDate { get; init; }
        public string? ValidEndDate { get; init; }
        public int? CreditsTotal { get; init; }
        public int? CreditsRemaining { get; init; }
        public bool CanCancel { get; init; }
    }
}
