using System.Reflection;
using gym_system.Application.ClassAttendanceProcessing;
using gym_system.Domain.ClassAttendanceProcessing;
using gym_system.Domain.Repositories;
using Xunit;

namespace gym_system.Aplication.Tests;

public sealed class ClassSettlementOrderTests
{
    [Theory]
    [InlineData("Skipped", "NOT_PRESENT_AT_CUTOFF", false, false, false, false, false, "Skipped", "NO_CONFIRMED_ATTENDANCE")]
    [InlineData("Blocked", "PREVIOUS_SETTLEMENT_PENDING", false, false, false, false, false, "Blocked", "PREVIOUS_SETTLEMENT_PENDING")]
    [InlineData("Pending", null, false, false, false, false, false, "Blocked", "PREVIOUS_SETTLEMENT_PENDING")]
    [InlineData("NeedsReview", null, false, false, false, false, false, "Blocked", "PREVIOUS_SETTLEMENT_PENDING")]
    [InlineData("Missing", null, false, false, false, false, false, "Blocked", "PREVIOUS_SETTLEMENT_PENDING")]
    [InlineData("Skipped", "OTHER", false, false, false, false, false, "Blocked", "PREVIOUS_SETTLEMENT_PENDING")]
    [InlineData("Skipped", "NOT_PRESENT_AT_CUTOFF", true, false, false, false, false, "Blocked", "PREVIOUS_SETTLEMENT_PENDING")]
    [InlineData("Skipped", "NOT_PRESENT_AT_CUTOFF", false, true, false, false, false, "Blocked", "PREVIOUS_SETTLEMENT_PENDING")]
    [InlineData("Skipped", "NOT_PRESENT_AT_CUTOFF", false, false, true, false, false, "Blocked", "PREVIOUS_SETTLEMENT_PENDING")]
    [InlineData("Skipped", "NOT_PRESENT_AT_CUTOFF", false, false, false, true, false, "Blocked", "PREVIOUS_SETTLEMENT_PENDING")]
    [InlineData("Skipped", "NOT_PRESENT_AT_CUTOFF", false, false, false, false, true, "Blocked", "PREVIOUS_SETTLEMENT_PENDING")]
    [InlineData("Completed", "ATTENDANCE_CONFIRMED", true, true, true, false, false, "Blocked", "PREVIOUS_SETTLEMENT_PENDING")]
    public async Task OnlyClearNoShowBypassesEarlierUnsettledWork(string state, string? reason,
        bool hasAttendance, bool confirmationHasLink, bool currentHasLink, bool cancelled, bool orphan,
        string expectedState, string expectedCode)
    {
        var test = new Scenario(state, reason, hasAttendance, confirmationHasLink, currentHasLink, cancelled, orphan);
        var result = await test.RunAsync();
        Assert.Equal(expectedState, result.State);
        Assert.Equal(expectedCode, result.Code);
        Assert.Equal(expectedState == "Skipped" ? (long?)null : 118L, result.BlockedBy);
        Assert.Equal(expectedState == "Skipped" ? 0 : 1, test.DependencyReads);
    }

    [Fact]
    public async Task VerifyOnlyAndCrossDayKeepTheirExistingGuards()
    {
        var verification = new Scenario("Skipped", "NOT_PRESENT_AT_CUTOFF");
        Assert.Equal("Blocked", (await verification.RunAsync(verifyOnly: true)).State);
        var crossDay = new Scenario("Skipped", "NOT_PRESENT_AT_CUTOFF");
        Assert.Equal("CROSS_DAY_SETTLEMENT_REVIEW", (await crossDay.RunAsync(nextDay: true)).Code);
        Assert.Equal(0, crossDay.DependencyReads);
    }

    [Fact]
    public async Task LastClassStillWaitsUntilAfterReturnDeadline()
    {
        var test = new Scenario("Skipped", "NOT_PRESENT_AT_CUTOFF");
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.RunAsync(atDeadline: true));
        Assert.Equal(0, test.DependencyReads);
    }

    private sealed class Scenario(string state, string? reason, bool hasAttendance = false,
        bool confirmationHasLink = false, bool currentHasLink = false, bool cancelled = false, bool orphan = false)
    {
        public int DependencyReads { get; private set; }

        public Task<AttendanceConfirmationResult> RunAsync(bool verifyOnly = false, bool nextDay = false, bool atDeadline = false)
        {
            var start = new DateTime(2099, 9, 6, 19, 40, 0);
            var course = new CourseSessionWindow(24, "test", start, start.AddMinutes(55), "teacher", cancelled);
            var now = nextDay ? start.Date.AddDays(1) : course.ReturnUntil.AddSeconds(atDeadline ? 0 : 1);
            var row = new StudentClassAttendance(17, "student", 24, "Cancelled", null, null, start, start);
            var item = new ClassWorkItem(140, 40, "student", currentHasLink ? 17 : null, "Running", 1);
            var a = state == "Missing" ? null : new ClassWorkItem(127, 39, item.UserId,
                confirmationHasLink ? 17 : null, state, 1) { ResultCode = reason };
            var attendance = Stub<IClassAttendanceRepository>(name => name switch
            {
                nameof(IClassAttendanceRepository.GetAttendancesAsync) =>
                    Task.FromResult<IReadOnlyList<StudentClassAttendance>>(hasAttendance ? [row] : []),
                nameof(IClassAttendanceRepository.GetPriorUnsettledAsync) => ReadDependency(),
                _ => throw new InvalidOperationException(name)
            });
            var settlement = Stub<IClassSettlementRepository>(name => name switch
            {
                nameof(IClassSettlementRepository.FindConfirmationAsync) => Task.FromResult(a),
                nameof(IClassSettlementRepository.HasUnlinkedSettlementHistoryAsync) => Task.FromResult(orphan),
                _ => throw new InvalidOperationException(name)
            });
            var passes = Stub<ITicketPassRepository>(name => name == nameof(ITicketPassRepository.LockOwnerAsync)
                ? Task.CompletedTask : throw new InvalidOperationException(name));
            var holds = Stub<ICreditReservationRepository>(name => throw new InvalidOperationException(name));
            return new ClassSettlementService(attendance, holds, settlement, passes, new TestClock(now))
                .SettleAsync(course, item, default, verifyOnly: verifyOnly);
        }

        private Task<long?> ReadDependency()
        {
            DependencyReads++;
            return Task.FromResult<long?>(118);
        }
    }

    private static T Stub<T>(Func<string, object?> callback) where T : class
    {
        var proxy = DispatchProxy.Create<T, ClassProcessingIntegrityTests.TestProxy>();
        ((ClassProcessingIntegrityTests.TestProxy)(object)proxy).Handler = (method, _) => callback(method.Name);
        return proxy;
    }

    private sealed class TestClock(DateTime at) : IClock
    {
        public DateTime Now() => at;
        public DateOnly Today() => DateOnly.FromDateTime(at);
    }
}
