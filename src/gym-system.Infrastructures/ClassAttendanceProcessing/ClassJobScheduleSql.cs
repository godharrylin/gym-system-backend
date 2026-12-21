namespace gym_system.Infrastructures.ClassAttendanceProcessing;

internal static class ClassJobScheduleSql
{
    // Only an immediate B includes its scheduled instant. A and delayed B keep an inclusive grace period.
    public const string Due = """
        (scheduled_at<@now OR (phase='B' AND scheduled_at=class_end_at AND scheduled_at=@now))
        """;

    // c is the actual session. Inspect only the first non-cancelled successor on that day.
    public static readonly string SettlementAt = $"""
        CASE WHEN (SELECT TOP (1) n.cls_scdle_arnge_st
                   FROM dbo.cls_scdle_arnge n
                   WHERE n.cls_scdle_date=c.cls_scdle_date AND n.cls_scdle_status<>'Cancel'
                     AND n.cls_scdle_arnge_st>c.cls_scdle_arnge_st
                   ORDER BY n.cls_scdle_arnge_st,n.cls_scdle_arnge_sn)
             BETWEEN DATEADD(MINUTE,{gym_system.Domain.Entities.ScheduleRules.ScheduleRule.ChangeoverMinutes},c.cls_scdle_arnge_et) AND DATEADD(MINUTE,10,c.cls_scdle_arnge_et)
             THEN c.cls_scdle_arnge_et ELSE DATEADD(MINUTE,10,c.cls_scdle_arnge_et) END
        """;

    // An edit can affect the predecessor at either the old or new start, including across dates.
    // Personal B can complete an item before the worker ever acquires the class lease.
    public static readonly string RefreshPredecessors = $"""
        UPDATE j SET scheduled_at=due.at_time, updated_at=COALESCE(@changedAt,SYSDATETIME())
        FROM dbo.class_processing_job j
        JOIN dbo.cls_scdle_arnge c ON c.cls_scdle_arnge_sn=j.cls_scdle_arnge_sn
        CROSS APPLY (SELECT {SettlementAt} AS at_time) due
        WHERE j.phase='B' AND j.processing_state='Pending' AND j.first_started_at IS NULL
          AND j.processing_attempts=0 AND c.cls_scdle_status<>'Cancel'
          AND c.cls_scdle_arnge_st=j.class_start_at AND c.cls_scdle_arnge_et=j.class_end_at
          AND (j.class_end_at BETWEEN DATEADD(MINUTE,-10,@newStart) AND @newStart
            OR j.class_end_at BETWEEN DATEADD(MINUTE,-10,@oldStart) AND @oldStart)
          AND j.scheduled_at<>due.at_time
          AND NOT EXISTS (SELECT 1 FROM dbo.class_processing_item i WITH (UPDLOCK,HOLDLOCK)
                          WHERE i.job_sn=j.job_sn AND (i.processing_state<>'Pending' OR i.first_started_at IS NOT NULL));
        """;
}
