using gym_system.Application.MembersUseCase.Queries;
using Xunit;

namespace gym_system.Application.Tests;

public sealed class AttendanceExitHistoryTests
{
    private static readonly DateTime Start = new(2026, 12, 23, 17, 40, 0);
    private static StudentAttendanceHistoryRow Row(int id, int evidence) => new()
    {
        AttendanceSn = id, ClassStartAt = Start.AddMinutes(70 * (id - 1)),
        IsEligible = true, Status = "CheckIn", CheckInEvidenceSource = "Device", CheckInEvidenceSn = evidence
    };
    private static AttendancePassage Event(int sn, int direction, int minute) => new()
    {
        Direction = direction, EventAt = Start.AddMinutes(minute), Source = "Device", EvidenceSn = sn
    };

    [Theory]
    [InlineData(75, 0, false)]
    [InlineData(80, 0, false)]
    [InlineData(80, 1, true)]
    [InlineData(100, 0, true)]
    public void ReturnThenLeaveAtOrAfterNextCutoff(int minute, int ms, bool continued)
    {
        var first = Row(1, 1);
        var second = Row(2, 3);
        second.IsEligible = continued;
        second.Status = continued ? "CheckIn" : "Cancelled";
        var back = Event(3, 1, 62);
        back.AttendanceSn = 1;
        back.Kind = "Return";
        var exit = Event(4, 2, minute);
        exit.EventAt = exit.EventAt.AddMilliseconds(ms);
        AttendanceExitHistory.Apply([second, first], [exit, Event(1, 1, 0), Event(2, 2, 56), back]);
        Assert.Equal(continued, first.ContinuedToNextClass);
        Assert.Equal(exit.EventAt, (continued ? second : first).CheckOutAt);
        Assert.Null((continued ? first : second).CheckOutAt);
    }

    [Fact]
    public void DifferentVisitsKeepSeparateExits()
    {
        var first = Row(1, 1);
        var second = Row(2, 3);
        AttendanceExitHistory.Apply([first, second], [Event(1, 1, 0), Event(2, 2, 56), Event(3, 1, 66), Event(4, 2, 100)]);
        Assert.Equal(Start.AddMinutes(56), first.CheckOutAt);
        Assert.Equal(Start.AddMinutes(100), second.CheckOutAt);
        Assert.False(first.ContinuedToNextClass);
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("NeedsReview")]
    [InlineData("CheckIn")]
    public void NoContinuationFromUnconfirmedOrIneligibleRow(string status)
    {
        var first = Row(1, 1);
        var second = Row(2, 1);
        second.IsEligible = false;
        second.Status = status;
        AttendanceExitHistory.Apply([first, second], [Event(1, 1, 0)]);
        Assert.False(first.ContinuedToNextClass);
        Assert.Null(first.CheckOutAt);
    }
}
