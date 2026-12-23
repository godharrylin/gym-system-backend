namespace gym_system.Application.MembersUseCase.Queries;

public sealed class AttendancePassage
{
    public DateTime EventAt { get; set; }
    public int Direction { get; set; }
    public int? AttendanceSn { get; set; }
    public string Source { get; set; } = "";
    public long EvidenceSn { get; set; }
    public string? Kind { get; set; }
}

// Read model only. Never rewrite a settled attendance or manufacture a gate event.
public static class AttendanceExitHistory
{
    public static void Apply(IEnumerable<StudentAttendanceHistoryRow> rows, IEnumerable<AttendancePassage> history)
    {
        var days = history.ToLookup(e => e.EventAt.Date);
        foreach (var day in rows.Where(r => r.IsEligible && r.Status is "CheckIn" or "CheckOut")
                     .GroupBy(r => r.ClassStartAt.Date))
        {
            var events = days[day.Key].OrderBy(e => e.EventAt).ToArray();
            var confirmed = day.OrderBy(r => r.ClassStartAt).ToArray();
            for (var i = 0; i < confirmed.Length; i++)
            {
                var row = confirmed[i];
                if (row.Status != "CheckIn" || row.CheckOutAt != null) continue;
                // A records the original entry. A later return starts a new visit for this row.
                var start = Array.FindLastIndex(events, e => e.Direction == 1 &&
                    ((e.Source == row.CheckInEvidenceSource && e.EvidenceSn == row.CheckInEvidenceSn)
                     || (e.AttendanceSn == row.AttendanceSn && e.Kind is "Return" or "Manual")));
                if (start < 0) continue;
                var entry = events[start];
                if (start > 0 && events[start - 1].EventAt == entry.EventAt) continue;
                var following = events.ElementAtOrDefault(start + 1);
                if (following?.EventAt == entry.EventAt) continue;
                if (i + 1 < confirmed.Length)
                {
                    var next = confirmed[i + 1];
                    if (next.CheckInEvidenceSource == entry.Source && next.CheckInEvidenceSn == entry.EvidenceSn
                        && (following == null || following.EventAt > next.ClassStartAt.AddMinutes(10)))
                    {
                        row.ContinuedToNextClass = true;
                        continue;
                    }
                }
                // Never borrow an exit from another visit, even if its course was cancelled.
                if (following is not { Direction: 2 } exit || exit.EventAt <= row.ClassStartAt.AddMinutes(10)
                    || (exit.AttendanceSn != null && exit.AttendanceSn != row.AttendanceSn)
                    || events.ElementAtOrDefault(start + 2)?.EventAt == exit.EventAt) continue;
                row.CheckOutAt = exit.EventAt;
                row.Status = "CheckOut";
            }
        }
    }
}
