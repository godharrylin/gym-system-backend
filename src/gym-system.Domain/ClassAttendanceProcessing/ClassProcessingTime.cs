namespace gym_system.Domain.ClassAttendanceProcessing;

/// <summary>For datetime2(3) audit timestamps only. Keep full precision for cutoff decisions and gate evidence.</summary>
public static class ClassProcessingTime
{
    public static DateTime ToMilliseconds(DateTime value)
        => value.AddTicks(-(value.Ticks % TimeSpan.TicksPerMillisecond));
}
