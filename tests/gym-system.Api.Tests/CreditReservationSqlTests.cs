using Dapper;
using gym_system.Application.ClassAttendanceProcessing;
using gym_system.Application.GymAccessUseCase;
using gym_system.Application.MembersUseCase.Queries;
using gym_system.Application.DevicesUseCase;
using gym_system.Application.TicketsUseCase.Queries;
using gym_system.Application.TicketsUseCase.Services;
using gym_system.Domain.ClassAttendanceProcessing;
using gym_system.Domain.Entities.Devices;
using gym_system.Domain.Repositories;
using gym_system.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed partial class CreditReservationSqlTests
{
    [SqlServerFact]
    public async Task ContinuousAttendanceCreatesMissingRowsAtSubMillisecondTimes()
    {
        foreach (var type in new[] { "PACK", "M_PASS" })
        {
            await using var f = new Fixture();
            await f.InitializeAdmission(type);
            using var c = f.Tickets.Open();
            if (type == "PACK")
                Assert.Equal(1, await c.ExecuteAsync("""
                    UPDATE dbo.sdt_ticket_pass SET credits_total=3,credits_remaining=3
                    WHERE pass_sn=@pass AND owner_id=@student;
                    """, new { pass = f.Pass.Sn, student = f.Student }));
            var end = f.Now.AddMinutes(55);
            // Only the first session has Pending. A must insert and confirm each subsequent row.
            await f.AddUnmarkedSession(end.AddMinutes(5));
            await f.AddUnmarkedSession(end.AddMinutes(70));
            await f.FixAttendance();
            var second = end.AddMinutes(16).AddTicks(2718000);
            var third = end.AddMinutes(81).AddTicks(2720000);
            foreach (var at in new[] { end, second, end.AddMinutes(65), third, end.AddMinutes(141) })
            {
                f.Tickets.Clock.Value = at;
                await f.RunCoordinator();
            }
            var rows = await f.Tickets.Transaction(sp => sp.GetRequiredService<IClassAttendanceRepository>()
                .GetAttendancesAsync(f.Student, DateOnly.FromDateTime(end), default));
            var ordered = rows.OrderBy(x => x.CreatedAt).ToArray();
            Assert.Equal(3, ordered.Length);
            Assert.Equal(end.AddMinutes(16).AddMilliseconds(271), ordered[1].CreatedAt);
            Assert.Equal(third, ordered[2].CreatedAt);
            Assert.All(ordered.Skip(1), x => Assert.Equal(x.CreatedAt, x.UpdatedAt));
            foreach (var row in ordered)
            {
                Assert.True(row.ConfirmedEligible);
                Assert.Equal(type == "PACK" ? 1 : 0, await c.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM dbo.sdt_ticket_usage_log WHERE attendance_sn=@sn AND usage_action='Consume'",
                    new { sn = row.AttendanceSn }));
            }
        }
    }

    [SqlServerFact]
    public async Task FreshAttendanceCanReserveAndFixAtTheSameSubMillisecondTime()
    {
        // Exercise both SQL datetime's legacy rounding and datetime2(3)'s rounding
        // up, including a value that would otherwise round into the next second.
        foreach (var ticks in new[] { 18000, 1236000, 9996000 })
        {
            await using var f = new Fixture();
            await f.InitializeAdmission();
            await f.AddGateEvent(1, f.Now);
            f.Tickets.Clock.Value = f.Now.AddMinutes(6).AddTicks(ticks);
            var expected = f.Now.AddTicks(-(f.Now.Ticks % TimeSpan.TicksPerMillisecond));

            Assert.Equal("ATTENDANCE_CONFIRMED", (await f.Confirm()).Code);
            var hold = Assert.Single(await f.Holds());
            Assert.Equal(CreditReservationState.Fixed, hold.State);
            Assert.Equal(expected, hold.CreatedAt);
            Assert.Equal(expected, hold.FixedAt);
            Assert.Equal(expected, hold.UpdatedAt);
            Assert.Equal("ATTENDANCE_ALREADY_CONFIRMED", (await f.Confirm()).Code);
            Assert.Equal(hold, Assert.Single(await f.Holds()));
            Assert.Equal(1, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
            Assert.Equal(0, await f.UsageCount());
        }
    }

    [SqlServerFact]
    public async Task MissingSessionJobIsReviewedOnceAndDoesNotBlockAnotherDueJob()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var originalNow = f.Now;
        long orphanJob = 0;
        using var c = f.Tickets.Open();
        try
        {
            var missingSession = await c.ExecuteScalarAsync<int>(
                "SELECT MAX(cls_scdle_arnge_sn) + 100000 FROM dbo.cls_scdle_arnge");
            Assert.Equal(0, await c.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.cls_scdle_arnge WHERE cls_scdle_arnge_sn=@missingSession", new { missingSession }));
            orphanJob = await c.ExecuteScalarAsync<long>("""
                INSERT dbo.class_processing_job
                    (cls_scdle_arnge_sn,phase,processing_state,class_start_at,class_end_at,
                     instructor_id,scheduled_at,created_at,updated_at)
                OUTPUT inserted.job_sn
                VALUES (@missingSession,'A','Pending',@start,@endAt,@Student,@scheduled,@now,@now);
                """, new { missingSession, start = originalNow.AddMinutes(-20),
                    endAt = originalNow.AddMinutes(40), scheduled = originalNow.AddMinutes(-10),
                    f.Student, now = originalNow });
            f.Tickets.Clock.Value = originalNow.AddMinutes(6);
            Assert.Equal(1, await f.RunCoordinator());
            Assert.Equal("NeedsReview", await c.ExecuteScalarAsync<string>(
                "SELECT processing_state FROM dbo.class_processing_job WHERE job_sn=@orphanJob", new { orphanJob }));
            Assert.Equal("SESSION_MISSING", await c.ExecuteScalarAsync<string>(
                "SELECT last_error_code FROM dbo.class_processing_job WHERE job_sn=@orphanJob", new { orphanJob }));
            Assert.Equal(0, await c.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.class_processing_item WHERE job_sn=@orphanJob", new { orphanJob }));
            Assert.NotEqual("Pending", await c.ExecuteScalarAsync<string>(
                "SELECT processing_state FROM dbo.class_processing_job WHERE job_sn=@job", new { job = f.Contexts[0].Job }));
            Assert.Equal(0, await f.RunCoordinator());
            Assert.Equal(1, await c.ExecuteScalarAsync<int>(
                "SELECT processing_attempts FROM dbo.class_processing_job WHERE job_sn=@orphanJob", new { orphanJob }));
        }
        finally
        {
            if (orphanJob != 0)
                await c.ExecuteAsync("DELETE dbo.class_processing_job WHERE job_sn=@orphanJob AND instructor_id=@Student",
                    new { orphanJob, f.Student });
        }
    }

    [SqlServerFact]
    public async Task SnapshotMismatchStopsAutomaticWorkAndShowsMaintenanceReasonAtGate()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var originalNow = f.Now;
        using var c = f.Tickets.Open();
        await c.ExecuteAsync("""
            UPDATE dbo.cls_scdle_arnge
            SET cls_scdle_arnge_st=DATEADD(MINUTE,-1,cls_scdle_arnge_st),
                cls_scdle_arnge_et=DATEADD(MINUTE,-1,cls_scdle_arnge_et)
            WHERE cls_scdle_arnge_sn=@session AND class_name=@Marker;
            """, new { session = f.Contexts[0].Session, f.Tickets.Marker });
        f.Tickets.Clock.Value = originalNow.AddMinutes(6);
        Assert.Equal(0, await f.RunCoordinator());
        Assert.Equal("NeedsReview", await c.ExecuteScalarAsync<string>(
            "SELECT processing_state FROM dbo.class_processing_job WHERE job_sn=@job", new { job = f.Contexts[0].Job }));
        Assert.Equal("SESSION_SNAPSHOT_MISMATCH", await c.ExecuteScalarAsync<string>(
            "SELECT last_error_code FROM dbo.class_processing_job WHERE job_sn=@job", new { job = f.Contexts[0].Job }));
        Assert.Equal("Pending", await c.ExecuteScalarAsync<string>(
            "SELECT sdt_att_record_status FROM dbo.sdt_att_record WHERE sdt_att_record_sn=@attendance",
            new { attendance = f.Contexts[0].Attendance }));
        Assert.Equal("CLASS_SESSION_REVIEW", (await f.Prepare(Guid.NewGuid())).Code);
        Assert.Equal(0, await f.RunCoordinator());
        Assert.Equal(1, await c.ExecuteScalarAsync<int>(
            "SELECT processing_attempts FROM dbo.class_processing_job WHERE job_sn=@job", new { job = f.Contexts[0].Job }));
    }

    [SqlServerFact]
    public async Task ManualGateRecordsRealOperatorWithoutDeviceSessionAndUsesNormalReservationAndA()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var command = new ManualCommand(() => { f.Tickets.Clock.Value = f.Now.AddMilliseconds(125); return TurnstileCommandResult.Accepted(false); });
        var request = Guid.NewGuid();
        Assert.True((await f.ExecuteManualGate(command, GateDirection.Entry, request)).Succeeded);
        Assert.True((await f.ExecuteManualGate(command, GateDirection.Entry, request)).Replayed);
        Assert.Equal(1, command.Calls);
        using var c = f.Tickets.Open();
        var row = await c.QuerySingleAsync<(string Method, string Kind, string Operator, int? Station, Guid? Session, bool Affects)>("""
            SELECT method,operation_kind,operator_id,gate_station_sn,gate_device_session_id,affects_presence
            FROM dbo.device_record WHERE request_id=@request AND usr_id=@Student;
            """, new { request, f.Student });
        Assert.Equal("Manual_Open", row.Method);
        Assert.Equal("ManualGate", row.Kind);
        Assert.Equal(f.ManualOperator, row.Operator);
        Assert.NotEqual(f.Student, row.Operator);
        Assert.Null(row.Station);
        Assert.Null(row.Session);
        Assert.True(row.Affects);
        Assert.Equal(CreditReservationState.Reserved, Assert.Single(await f.Holds()).State);
        Assert.Equal(1, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
        f.Tickets.Clock.Value = f.Now.AddMinutes(6);
        Assert.Equal("ATTENDANCE_CONFIRMED", (await f.Confirm()).Code);
        Assert.Equal(CreditReservationState.Fixed, Assert.Single(await f.Holds()).State);
    }

    [SqlServerFact]
    public async Task ManualGateExitStillWorksWithExpiredTicketAndReleasesOnlyTemporaryCredit()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var command = new ManualCommand(() => { f.Tickets.Clock.Value = f.Now.AddMilliseconds(125); return TurnstileCommandResult.Accepted(false); });
        Assert.True((await f.ExecuteManualGate(command, GateDirection.Entry)).Succeeded);
        using var c = f.Tickets.Open();
        await c.ExecuteAsync("UPDATE dbo.sdt_ticket_pass SET valid_status='Expire' WHERE pass_sn=@pass AND owner_id=@Student",
            new { pass = f.Pass.Sn, f.Student });
        Assert.True((await f.ExecuteManualGate(command, GateDirection.Exit)).Succeeded);
        Assert.Equal(CreditReservationState.Released, Assert.Single(await f.Holds()).State);
        Assert.Equal(2, command.Calls);
    }

    [SqlServerFact]
    public async Task ManualGateCannotBypassDisabledClassProcessing()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        f.Tickets.Provider.GetRequiredService<ClassProcessingSettings>().Enabled = false;
        var command = new ManualCommand(() => TurnstileCommandResult.Accepted(false));
        var result = await f.ExecuteManualGate(command, GateDirection.Entry);
        Assert.Equal("CLASS_PROCESSING_NOT_ENABLED", result.Code);
        Assert.Equal(0, command.Calls);
        Assert.Equal(0, await f.HoldCount());
    }

    [SqlServerFact]
    public async Task ManualGateUnknownRetainsCreditForReviewAndNeverClaimsPresence()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var command = new ManualCommand(() => new(TurnstileOutcome.Unknown, false, "CONTROL_COMMAND_TIMEOUT", "Test unknown"));
        var request = Guid.NewGuid();
        Assert.Equal("Unknown", (await f.ExecuteManualGate(command, GateDirection.Entry, request)).Outcome);
        Assert.Equal("Unknown", (await f.ExecuteManualGate(command, GateDirection.Entry, request)).Outcome);
        Assert.Equal(1, command.Calls);
        Assert.Equal(CreditReservationState.NeedsReview, Assert.Single(await f.Holds()).State);
        using var c = f.Tickets.Open();
        Assert.False(await c.ExecuteScalarAsync<bool>("SELECT affects_presence FROM dbo.device_record WHERE request_id=@request", new { request }));
    }

    private sealed class ManualCommand(Func<TurnstileCommandResult> reply) : ITurnstileCommandClient
    {
        public int Calls;
        public Task<TurnstileCommandResult> OpenDoorAsync(int sn, int door, CancellationToken ct)
        { Calls++; return Task.FromResult(reply()); }
        public Task<TurnstileCommandResult> QueryStatusAsync(int sn, CancellationToken ct) => throw new NotSupportedException();
    }

    [SqlServerFact]
    public async Task SettlementFailureOfOneStudentDoesNotPreventAnotherFromCompleting()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var broken = await f.AddBrokenAttendanceCandidate();
        await f.FixAttendance();
        await f.AdvanceToSettlement(1);
        Assert.Equal(1, await f.RunCoordinator());
        Assert.Equal("Completed", await f.SettlementState());
        Assert.Equal(1, await f.UsageCount());
        using var c = f.Tickets.Open();
        Assert.Equal("NeedsReview", await c.ExecuteScalarAsync<string>("""
            SELECT i.processing_state FROM dbo.class_processing_item i
            INNER JOIN dbo.class_processing_job j ON j.job_sn=i.job_sn
            WHERE j.cls_scdle_arnge_sn=@session AND j.phase='B' AND i.user_id=@broken;
            """, new { session = f.Contexts[0].Session, broken }));
        Assert.Equal(0, await f.RunCoordinator());
        Assert.Equal(1, await f.UsageCount());
    }

    [SqlServerFact]
    public async Task SettlementReclaimsExpiredLeaseAndPreservesPreviouslyStartedAttempt()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.FixAttendance();
        await f.AdvanceToSettlement(1);
        using var c = f.Tickets.Open();
        var job = await c.ExecuteScalarAsync<long>("SELECT job_sn FROM dbo.class_processing_job WHERE cls_scdle_arnge_sn=@session AND phase='B'",
            new { session = f.Contexts[0].Session });
        await f.Tickets.Transaction(async sp =>
        {
            await sp.GetRequiredService<IClassAttendanceRepository>().LockCalendarAsync(default);
            var work = sp.GetRequiredService<IClassProcessingRepository>();
            Assert.NotNull(await work.TryLeaseAsync(job, Guid.NewGuid(), f.Tickets.Marker, f.Now, default));
            var item = Assert.Single(await work.EnsureItemsAsync(job, new[] { f.Student }, f.Now, default));
            Assert.NotNull(await work.BeginItemAsync(item, f.Now, default));
            return true;
        });
        Assert.Equal(("Running", 1), await f.SettlementAttempts());
        f.Tickets.Clock.Value = f.Now.AddMinutes(2);
        Assert.Equal(1, await f.RunCoordinator());
        Assert.Equal(("Completed", 2), await f.SettlementAttempts());
        Assert.Equal(1, await f.UsageCount());
    }

    [SqlServerFact]
    public async Task OneTickSettlesPreviousClassBeforeNextAttendanceAndActivatesSuccessorWithoutNewEntry()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.FixAttendance();
        var nextPlan = await f.Tickets.AddPlan(type: "M_PASS");
        var nextPass = await f.Tickets.SeedPass(f.Student, nextPlan, paidAt: f.Now);
        var end = await f.AdvanceToSettlement();
        var next = await f.AddContext(end.AddMinutes(10));
        f.Tickets.Clock.Value = end.AddMinutes(20).AddMilliseconds(1);
        Assert.Equal(2, await f.RunCoordinator());
        Assert.Equal("Completed", await f.SettlementState());
        Assert.Equal("Depleted", (await f.Tickets.Pass(f.Pass.Sn)).Status);
        Assert.Equal("Active", (await f.Tickets.Pass(nextPass.Sn)).Status);
        var attendance = await f.Tickets.Transaction(sp => sp.GetRequiredService<IClassAttendanceRepository>()
            .FindAttendanceAsync(next.Attendance, default));
        Assert.Equal("Eligible", attendance!.Eligibility);
        Assert.Equal(nextPass.Id, attendance.PassId);
        Assert.Equal(1, await f.UsageCount());
    }

    [SqlServerFact]
    public async Task SameDayLateAAndBReconstructAttendanceBeforeSettling()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.AddGateEvent(1, f.Now);
        await f.AdvanceToSettlement(1);
        Assert.Equal(2, await f.RunCoordinator());
        Assert.Equal("Completed", await f.SettlementState());
        Assert.Equal(CreditReservationState.Consumed, Assert.Single(await f.Holds()).State);
        Assert.Equal(1, await f.UsageCount());
    }

    [SqlServerFact]
    public async Task UnknownUsageRelationshipStopsSettlementWithoutAnotherDebit()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.FixAttendance();
        await f.AdvanceToSettlement(1);
        using var c = f.Tickets.Open();
        await c.ExecuteAsync("""
            INSERT dbo.sdt_ticket_usage_log (pass_id,attendance_sn,usage_action,usage_type,
                deducted_credits,credits_before_snapshot,rem_credits_snapshot,usage_dt,recorded_at)
            SELECT @pass,@attendance,'Consume','Manual',1,1,0,cls_scdle_arnge_et,@now
            FROM dbo.cls_scdle_arnge WHERE cls_scdle_arnge_sn=@session;
            """, new { pass = f.Pass.Id, attendance = f.Contexts[0].Attendance, session = f.Contexts[0].Session, now = f.Now });
        Assert.Equal(1, await f.RunCoordinator());
        Assert.Equal("NeedsReview", await f.SettlementState());
        Assert.Equal(1, await f.UsageCount());
        Assert.Equal(1, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
        Assert.Equal(CreditReservationState.NeedsReview, Assert.Single(await f.Holds()).State);
    }

    [SqlServerFact]
    public async Task SettlementTransientFailureRollsBackAndRetriesAtMostThreeTimesFifteenSecondsApart()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.FixAttendance();
        await f.AdvanceToSettlement(1);
        Assert.Equal(1, await f.RunCoordinator(failAfterDebit: true));
        Assert.Equal(("Failed", 1), await f.SettlementAttempts());
        Assert.Equal(0, await f.UsageCount());
        Assert.Equal(1, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
        f.Tickets.Clock.Value = f.Now.AddSeconds(14);
        Assert.Equal(0, await f.RunCoordinator(failAfterDebit: true));
        f.Tickets.Clock.Value = f.Now.AddSeconds(1);
        Assert.Equal(1, await f.RunCoordinator(failAfterDebit: true));
        Assert.Equal(("Failed", 2), await f.SettlementAttempts());
        f.Tickets.Clock.Value = f.Now.AddSeconds(15);
        Assert.Equal(1, await f.RunCoordinator(failAfterDebit: true));
        Assert.Equal(("NeedsReview", 3), await f.SettlementAttempts());
        f.Tickets.Clock.Value = f.Now.AddSeconds(15);
        Assert.Equal(0, await f.RunCoordinator(failAfterDebit: true));
        Assert.Equal(0, await f.UsageCount());
        Assert.Equal(1, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
        Assert.True(Assert.Single(await f.Holds()).HoldsCredit);
        var retryEvents = f.ProcessingLogs.Events.Where(e => e.Fields.GetValueOrDefault("EventType") as string ==
            "ClassWorkRetryScheduled").ToArray();
        // Each committed retry must match the exception from the same attempt.
        Assert.Equal(2, retryEvents.Length);
        Assert.All(retryEvents, retry => Assert.Contains(f.ProcessingLogs.Events,
            e => e.Error is TimeoutException && Equals(e.Fields.GetValueOrDefault("AttemptId"), retry.Fields["AttemptId"])));
        Assert.Contains(f.ProcessingLogs.Events, e => e.Fields.GetValueOrDefault("CurrentState") as string == "NeedsReview");
    }

    [SqlServerFact]
    public async Task ConfirmationCommitFailureRollsBackAndLogsRecoveryOnRetry()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.AddGateEvent(1, f.Now);
        f.Tickets.Clock.Value = f.Now.AddMinutes(6);
        await f.RunCoordinator(failConfirmationCommit: true);
        var context = f.Contexts[0];
        var row = await f.Tickets.Transaction(sp => sp.GetRequiredService<IClassAttendanceRepository>()
            .FindAttendanceAsync(context.Attendance, default));
        Assert.Equal("Pending", row!.Status);
        Assert.Empty(await f.Holds());
        var failed = Assert.Single(f.ProcessingLogs.Events, e => e.Error is TimeoutException);
        Assert.Equal("A", failed.Fields["Phase"]);
        Assert.Equal(context.Item, failed.Fields["ItemSn"]);
        var retry = Assert.Single(f.ProcessingLogs.Events, e =>
            Equals(e.Fields.GetValueOrDefault("EventType"), "ClassWorkRetryScheduled"));
        Assert.Equal(failed.Fields["AttemptId"], retry.Fields["AttemptId"]);
        Assert.DoesNotContain(f.ProcessingLogs.Events, e => Equals(e.Fields.GetValueOrDefault("CurrentState"), "Completed"));
        f.Tickets.Clock.Value = f.Now.AddSeconds(15);
        await f.RunCoordinator();
        var recovered = Assert.Single(f.ProcessingLogs.Events, e =>
            Equals(e.Fields.GetValueOrDefault("EventType"), "ClassWorkRecovered"));
        Assert.Equal(2, recovered.Fields["Attempt"]);
        Assert.Equal("Completed", recovered.Fields["CurrentState"]);
        Assert.Equal(CreditReservationState.Fixed, Assert.Single(await f.Holds()).State);
        Assert.Equal(0, await f.UsageCount());
    }

    [SqlServerFact]
    public async Task NoShowSettlementSkipsOnceWhileEarlierDebitStillNeedsReview()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var end = f.Now.AddMinutes(55);
        var missed = await f.AddUnmarkedSession(end.AddMinutes(5));
        var next = await f.AddUnmarkedSession(end.AddMinutes(70));
        await f.FixAttendance();
        foreach (var seconds in new[] { 0, 15, 30 })
        {
            f.Tickets.Clock.Value = end.AddSeconds(seconds);
            await f.RunCoordinator(failAfterDebit: true);
        }
        await f.AddGateEvent(2, end.AddMinutes(6));
        f.Tickets.Clock.Value = end.AddMinutes(16);
        await f.RunCoordinator();

        using var c = f.Tickets.Open();
        const string read = """
            SELECT i.item_sn AS Item, i.processing_state AS State, i.result_code AS Code, i.processing_attempts AS Attempts
            FROM dbo.class_processing_item i JOIN dbo.class_processing_job j ON j.job_sn=i.job_sn
            WHERE j.cls_scdle_arnge_sn=@session AND j.phase=@phase AND i.user_id=@Student;
            """;
        Task<(long Item, string State, string Code, int Attempts)> Read(string phase)
            => c.QuerySingleAsync<(long, string, string, int)>(read, new { session = missed, phase, f.Student });
        var confirmation = await Read("A");
        Assert.Equal(("Skipped", "NOT_PRESENT_AT_CUTOFF"), (confirmation.State, confirmation.Code));
        // The worker creates B candidates when the job starts. Seed a pending item to exercise
        // the race with an existing work item before the background worker takes its lease.
        Assert.Equal(1, await c.ExecuteAsync("""
            INSERT dbo.class_processing_item (job_sn,user_id,processing_state,created_at,updated_at)
            SELECT job_sn,@Student,'Pending',created_at,updated_at
            FROM dbo.class_processing_job WHERE cls_scdle_arnge_sn=@missed AND phase='B';
            """, new { missed, f.Student }));
        var pending = await Read("B");
        Assert.Equal("Pending", pending.State);
        f.Tickets.Clock.Value = end.AddMinutes(65);
        var personal = f.SettleForEntry(pending.Item);
        await Task.WhenAll(personal, f.RunCoordinator());
        Assert.True(await personal);
        Assert.True(await f.SettleForEntry(pending.Item));
        var skipped = await Read("B");
        Assert.Equal(("Skipped", "NO_CONFIRMED_ATTENDANCE", 1), (skipped.State, skipped.Code, skipped.Attempts));
        Assert.Equal(("NeedsReview", 3), await f.SettlementAttempts());
        Assert.Equal(0, await f.UsageCount());
        Assert.Equal(1, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
        f.Tickets.Clock.Value = end.AddMinutes(70);
        var gate = await f.ExecuteGate();
        Assert.Equal("Denied", gate.Outcome);
        Assert.Equal("PREVIOUS_SETTLEMENT_REVIEW", gate.Code);
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM dbo.sdt_att_record WHERE user_id=@Student AND cls_scdle_arnge_sn IN (@missed,@next);
            """, new { f.Student, missed, next }));
    }

    [SqlServerFact]
    public async Task RepeatedDependencyIsLoggedOnceAndCrossDayReviewRetainsItsItemNumber()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var end = f.Now.AddMinutes(55);
        var next = await f.AddContext(end.AddMinutes(5));
        await f.FixAttendance();
        foreach (var seconds in new[] { 0, 15, 30 })
        {
            f.Tickets.Clock.Value = end.AddSeconds(seconds);
            await f.RunCoordinator(failAfterDebit: true);
        }
        f.Tickets.Clock.Value = end.AddMinutes(16);
        await f.RunCoordinator();
        f.Tickets.Clock.Value = f.Now.AddSeconds(15);
        await f.RunCoordinator();
        var blocked = Assert.Single(f.ProcessingLogs.Events, e =>
            Equals(e.Fields.GetValueOrDefault("ItemSn"), next.Item)
            && Equals(e.Fields.GetValueOrDefault("EventType"), "ClassWorkBlocked"));
        Assert.Equal("A", blocked.Fields["Phase"]);
        var prior = Assert.IsType<long>(blocked.Fields["BlockedByItemSn"]);

        f.Tickets.Clock.Value = end.Date.AddDays(1).AddMinutes(1);
        await f.RunCoordinator();
        var review = Assert.Single(f.ProcessingLogs.Events, e =>
            Equals(e.Fields.GetValueOrDefault("ItemSn"), next.Item)
            && Equals(e.Fields.GetValueOrDefault("ResultCode"), "CROSS_DAY_WORK_REVIEW"));
        Assert.Equal(prior, review.Fields["PreviousBlockedByItemSn"]);
        Assert.Equal("NeedsReview", review.Fields["CurrentState"]);
        Assert.Equal(0, await f.UsageCount());
    }

    [SqlServerFact]
    public async Task OperatorPreviewAndApplyPreserveHistoryAndRejectStaleAndRepeatedDebits()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        using var c = f.Tickets.Open();
        Assert.Equal(1, await c.ExecuteAsync("""
            UPDATE dbo.sdt_ticket_pass SET credits_total=2,credits_remaining=2 WHERE pass_sn=@sn AND owner_id=@student
            """, new {sn=f.Pass.Sn,student=f.Student}));
        await f.FixAttendance();
        await f.AdvanceToSettlement(1);
        await f.RunCoordinator();
        var original = await c.ExecuteScalarAsync<int>("SELECT usage_sn FROM dbo.sdt_ticket_usage_log WHERE attendance_sn=@att",
            new {att=f.Contexts[0].Attendance});
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../doc/spec/IO_gyms/06-人工操作與異常處理/sql/03-credit-correction.sql"));
        var script = await File.ReadAllTextAsync(path);
        var suffix = Guid.NewGuid().ToString("N")[..12];
        foreach (var name in new[] { "credit_correction_operation", "gym_credit_correct", "gym_credit_lookup", "gym_credit_operator" })
            script = script.Replace(name, name + suffix);
        // Isolate the procedure clock to the same synthetic course day used by the coordinator.
        var time = f.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
        script = script.Replace("SYSUTCDATETIME() AT TIME ZONE 'UTC' AT TIME ZONE 'Taipei Standard Time'", $"'{time}'");
        foreach (var check in new[] { "replay", "stale", "occupied" })
        {
            using var tx = c.BeginTransaction();
            foreach (var batch in System.Text.RegularExpressions.Regex.Split(script, @"(?im)^GO\s*$"))
                if (!string.IsNullOrWhiteSpace(batch)) await c.ExecuteAsync(batch, transaction: tx);
            Task<dynamic> Call(string mode, Guid operation, int? target=null, string? action=null) =>
                c.QuerySingleAsync("dbo.gym_credit_correct" + suffix, new {mode,operation,target,action,reason="fixture correction"},
                    tx, commandType:System.Data.CommandType.StoredProcedure);
            var id = Guid.NewGuid();
            var other = Guid.NewGuid();
            var preview = await Call("Preview", id, original, "Reverse");
            Assert.Equal(1,(int)preview.expected_before);
            Assert.Equal(2,(int)preview.expected_after);
            await Call("Preview", other, original, "Reverse");
            var reversed = await Call("Apply", id);
            Assert.Equal((int)reversed.result_sn,(int)(await Call("Result",id)).result_sn);
            Assert.Equal((int)reversed.result_sn,(int)(await Call("Apply",id)).result_sn);
            if (check == "stale")
            {
                var ex = await Assert.ThrowsAsync<SqlException>(async () => { await Call("Apply",other); });
                Assert.Equal(51011,ex.Number);
                continue; // SQL rolled back the entire fixture transaction.
            }
            var restore = Guid.NewGuid();
            await Call("Preview",restore,(int)reversed.result_sn,"Consume");
            if (check == "occupied")
            {
                await c.ExecuteAsync("UPDATE dbo.sdt_ticket_pass SET credits_remaining=1 WHERE pass_sn=@sn",
                    new {sn=f.Pass.Sn},tx);
                var ex = await Assert.ThrowsAsync<SqlException>(async () => { await Call("Apply",restore); });
                Assert.Equal(51013,ex.Number);
                continue;
            }
            var restored = await Call("Apply",restore);
            Assert.Equal((int)restored.result_sn,(int)(await Call("Apply",restore)).result_sn);
            Assert.Equal(1,await c.ExecuteScalarAsync<int>("SELECT credits_remaining FROM dbo.sdt_ticket_pass WHERE pass_sn=@sn",new {sn=f.Pass.Sn},tx));
            Assert.Equal(1,await c.ExecuteScalarAsync<int>("SELECT sdt_cur_ticket_remain_count FROM dbo.sdt_profile WHERE usr_id=@student",new {student=f.Student},tx));
            Assert.Equal(3,await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.sdt_ticket_usage_log WHERE attendance_sn=@att",new {att=f.Contexts[0].Attendance},tx));
            tx.Rollback();
        }
        Assert.Equal(1,await f.UsageCount());
    }

    [SqlServerFact]
    public async Task CorrectedUsageIsNeverAutomaticallyDebitedAgain()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.FixAttendance();
        await f.AdvanceToSettlement(1);
        Assert.Equal(1, await f.RunCoordinator());
        using var c = f.Tickets.Open();
        var attendance = f.Contexts[0].Attendance;
        foreach (var reverse in new[] { true, false })
        {
            await c.ExecuteAsync("""
                INSERT dbo.sdt_ticket_usage_log (pass_id,usage_dt,usage_type,deducted_credits,
                    rem_credits_snapshot,operator_id,attendance_sn,usage_action,credits_before_snapshot,
                    recorded_at,reversed_usage_sn,reinstates_reverse_sn)
                SELECT TOP (1) pass_id,usage_dt,'Manual',@credits,rem_credits_snapshot-@credits,
                    'TEST',attendance_sn,@action,rem_credits_snapshot,recorded_at,
                    CASE WHEN @credits=-1 THEN usage_sn END,CASE WHEN @credits=1 THEN usage_sn END
                FROM dbo.sdt_ticket_usage_log WHERE attendance_sn=@attendance ORDER BY usage_sn DESC;
                """, new { attendance, credits = reverse ? -1 : 1, action = reverse ? "Reverse" : "Consume" });
            var result = await f.Tickets.Transaction(sp => f.SettleIn(sp));
            Assert.Equal(reverse ? "SETTLEMENT_ALREADY_REVERSED" : "SETTLEMENT_ALREADY_REINSTATED", result.Code);
        }
        await c.ExecuteAsync("""
            UPDATE dbo.sdt_ticket_usage_log SET deducted_credits=1
            WHERE attendance_sn=@attendance AND usage_action='Reverse';
            """, new { attendance });
        Assert.Equal("NeedsReview", (await f.Tickets.Transaction(sp => f.SettleIn(sp))).State);
        Assert.Equal(3, await f.UsageCount());
        Assert.Equal(0, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
    }

    [SqlServerFact]
    public async Task RunningPersonalSettlementTimesOutWithoutDispatchAndReleasesDeviceForExit()
        => await RunWaitingEntry("timeout");

    [SqlServerFact]
    public async Task WaitingEntryResumesAfterCommitOnlyWithinOriginalCutoff()
    {
        await RunWaitingEntry("completed");
        await RunWaitingEntry("past-cutoff");
    }

    private async Task RunWaitingEntry(string mode, PaymentState successor = PaymentState.Paid)
    {
        await using var f = new Fixture();
        await using var exiting = new Fixture();
        await f.InitializeAdmission();
        if (mode == "timeout")
        {
            exiting.Tickets.Clock.Value = f.Now.AddDays(1);
            await exiting.Initialize();
        }
        var end = f.Now.AddMinutes(55);
        await f.AddContext(end.AddMinutes(5));
        await f.FixAttendance();
        await f.AddGateEvent(2, end);
        f.Tickets.Clock.Value = end.AddMinutes(1);
        var id = await f.PendingItem(end);
        var plan = await f.Tickets.AddPlan(type: "M_PASS");
        var queued = await f.Tickets.SeedPass(f.Student, plan, source: f.Pass.Sn, orderCreatedAt: end,
            paymentState: successor);
        if (successor == PaymentState.UnPaid)
        {
            // Verify eligibility before racing the worker so a rejected candidate fails deterministically.
            var probe = await f.AddGateEvent(1, f.Now, "Requested");
            var preparation = await f.Prepare(probe);
            Assert.True(preparation.SettlementItemSn == id, preparation.Code);
            await f.CompleteGate(probe, "Failed");
        }
        var lease = Guid.NewGuid();
        await f.Tickets.Transaction(async sp =>
        {
            await sp.GetRequiredService<IClassAttendanceRepository>().LockCalendarAsync(default);
            var work = sp.GetRequiredService<IClassProcessingRepository>();
            var target = (await work.LockSettlementAsync(id, f.Student, default))!.Value;
            Assert.NotNull(await work.TryLeaseAsync(target.Job.JobSn, lease, "TEST", f.Now, default));
            Assert.NotNull(await work.BeginItemAsync(target.Item, f.Now, default));
            return true;
        });
        var command = new ManualCommand(() => TurnstileCommandResult.Accepted(false));
        var gate = new DeviceTestCommandGate();
        var request = Guid.NewGuid();
        var entry = f.ExecuteManualGate(command, GateDirection.Entry, request, gate);
        using var c = f.Tickets.Open();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.device_record WHERE request_id=@request", new { request }) == 0)
            await Task.Delay(10, deadline.Token);
        while (!gate.TryEnter()) await Task.Delay(10, deadline.Token);
        try { Assert.False(entry.IsCompleted); } finally { gate.Exit(); }
        if (mode == "timeout")
        {
            exiting.Tickets.Clock.Value = f.Now;
            var exitCommand = new ManualCommand(() => TurnstileCommandResult.Accepted(false));
            var exitRequest = Guid.NewGuid();
            Assert.True((await exiting.ExecuteManualGate(exitCommand, GateDirection.Exit, exitRequest, gate)).Succeeded);
            Assert.Equal(1, exitCommand.Calls);
            Assert.False(entry.IsCompleted);
            Assert.Equal(1, await c.ExecuteScalarAsync<int>("""
                SELECT COUNT(*) FROM dbo.device_record
                WHERE request_id=@exitRequest AND usr_id=@student AND direction=2
                  AND outcome='Succeeded' AND affects_presence=1
                """, new { exitRequest, student=exiting.Student }));
        }
        async Task FinishWorker()
        {
            await f.Tickets.Transaction(async sp =>
            {
                var attendance = sp.GetRequiredService<IClassAttendanceRepository>();
                await attendance.LockCalendarAsync(default);
                var work = sp.GetRequiredService<IClassProcessingRepository>();
                var target = (await work.LockSettlementAsync(id, f.Student, default))!.Value;
                await work.VerifyAndRenewLeaseAsync(target.Job.JobSn, lease, f.Now, default);
                var course = (await attendance.LockSessionAsync(target.Job.SessionSn, default))!;
                var result = await sp.GetRequiredService<ClassSettlementService>().SettleAsync(course,
                    target.Item, default, job: target.Job);
                await work.CompleteItemAsync(target.Item, result.State, result.AttendanceSn, result.Code,
                    result.Message, result.BlockedBy, f.Now, default);
                if (mode == "past-cutoff") f.Tickets.Clock.Value = end.AddMinutes(15).AddMilliseconds(1);
                return true;
            });
        }
        if (mode != "timeout") await FinishWorker();
        var response = await entry;
        if (mode == "timeout") Assert.Equal("PREVIOUS_SETTLEMENT_TIMEOUT", response.Code);
        Assert.Equal(mode == "completed", response.Succeeded);
        Assert.True((await f.ExecuteManualGate(command, GateDirection.Entry, request, gate)).Replayed);
        Assert.Equal(mode == "completed" ? 1 : 0, command.Calls);
        Assert.Equal(mode == "timeout" ? 0 : 1, await f.UsageCount());
        if (successor == PaymentState.UnPaid)
        {
            if (mode == "timeout")
            {
                await FinishWorker();
                var retry = await f.ExecuteManualGate(command, GateDirection.Entry);
                Assert.True(retry.Succeeded, retry.Code);
            }
            Assert.Equal(1, command.Calls);
            Assert.Equal(1, await f.UsageCount());
            Assert.Equal("Active", (await f.Tickets.Pass(queued.Sn)).Status);
            await AssertUnpaid(f, queued);
        }
    }

    [SqlServerFact]
    public async Task ThreeAdjacentSessionsSettleExactlyOneCreditEachForStudentWhoStays()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        using var c = f.Tickets.Open();
        Assert.Equal(1, await c.ExecuteAsync("""
            UPDATE dbo.sdt_ticket_pass SET credits_total=3, credits_remaining=3
            WHERE pass_sn=@pass AND owner_id=@student;
            """, new { pass=f.Pass.Sn, student=f.Student }));
        var end = f.Now.AddMinutes(55);
        await f.AddContext(end.AddMinutes(5));
        await f.AddContext(end.AddMinutes(70));
        await f.FixAttendance();
        foreach (var minutes in new[] { 0, 16, 65, 81, 141 })
        {
            f.Tickets.Clock.Value = end.AddMinutes(minutes);
            await f.RunCoordinator();
        }
        var departed = end.AddMinutes(142);
        await f.AddGateEvent(2, departed);
        using var scope = f.Tickets.Provider.CreateScope();
        var history = await scope.ServiceProvider.GetRequiredService<IStudentAttendanceHistoryQuery>()
            .GetAsync(f.Student, default);
        Assert.Equal(3, history.Count);
        Assert.Equal(departed, history[0].CheckOutAt);
        Assert.False(history[0].ContinuedToNextClass);
        Assert.All(history.Skip(1), row =>
        {
            Assert.True(row.ContinuedToNextClass);
            Assert.Null(row.CheckOutAt);
        });
        foreach (var context in f.Contexts)
            Assert.Equal(1, await c.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.sdt_ticket_usage_log WHERE attendance_sn=@sn AND usage_action='Consume'",
                new { sn=context.Attendance }));
        Assert.Equal(0, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
    }

    private sealed class GateClock(Fixture fixture) : TimeProvider
    {
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => fixture.Now.Ticks;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(fixture.Now, TimeSpan.FromHours(8)).ToUniversalTime();
    }

    private sealed class HeldDoor : ITurnstileCommandClient
    {
        public readonly TaskCompletionSource Sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;

        public async Task<TurnstileCommandResult> OpenDoorAsync(int sn, int door, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Sent.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            return TurnstileCommandResult.Accepted(false);
        }

        public Task<TurnstileCommandResult> QueryStatusAsync(int sn, CancellationToken ct) => throw new NotSupportedException();
    }

    [SqlServerFact]
    public Task TwoStudentsReturnAndPreEnterThenExitDuringOverlap() => CheckSharedGateOverlap(false);

    [SqlServerFact]
    public Task PreviousStudentExitsWhileNextStudentEntersDuringOverlap() => CheckSharedGateOverlap(true);

    private static async Task CheckSharedGateOverlap(bool oppositeDirections)
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var end = f.Now.AddMinutes(55);
        var next = await f.AddNextClassAndNewcomer(end.AddMinutes(5));
        await f.FixAttendance();
        using var c = f.Tickets.Open();
        var gate = new DeviceTestCommandGate(new GateClock(f));
        var hardware = new ManualCommand(() => TurnstileCommandResult.Accepted(false));
        var first = f.Contexts[0];
        var pair = new { a = f.Student, b = next.User, one = first.Session, two = next.Session };

        async Task Compete(string leader, GateDirection direction, string follower, GateDirection other)
        {
            var door = new HeldDoor();
            var pending = f.ExecuteManualGate(door, direction, Guid.NewGuid(), gate, leader);
            var busy = Guid.NewGuid();
            var cooldown = Guid.NewGuid();
            try
            {
                await Task.WhenAny(door.Sent.Task, pending).WaitAsync(TimeSpan.FromSeconds(10));
                if (pending.IsCompleted) Assert.Fail("No dispatch: " + (await pending).Code);
                Assert.Equal("Processing", gate.Status().State);
                var denied = await f.ExecuteManualGate(door, other, busy, gate, follower);
                Assert.Equal("DEVICE_BUSY", denied.Code);
                Assert.Equal(1, door.Calls);
            }
            finally
            {
                door.Release.TrySetResult();
                await pending;
            }
            Assert.True((await pending).Succeeded, (await pending).Code);
            f.Tickets.Clock.Value = f.Now.AddMilliseconds(2999);
            Assert.Equal("Cooldown", gate.Status().State);
            Assert.Equal("DEVICE_BUSY", (await f.ExecuteManualGate(door, other, cooldown, gate, follower)).Code);
            Assert.Equal(1, door.Calls);
            Assert.Equal(0, await c.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.device_record WHERE request_id IN (@busy,@cooldown)", new { busy, cooldown }));
            if (follower == next.User)
                Assert.Equal(0, await c.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM dbo.sdt_att_record WHERE user_id=@b", pair));
            f.Tickets.Clock.Value = f.Now.AddMilliseconds(1);
            Assert.Equal("Ready", gate.Status().State);
            var retry = await f.ExecuteManualGate(door, other, Guid.NewGuid(), gate, follower);
            Assert.True(retry.Succeeded, retry.Code);
            Assert.Equal(2, door.Calls);
        }

        if (!oppositeDirections)
        {
            f.Tickets.Clock.Value = end.AddMinutes(-4);
            Assert.True((await f.ExecuteManualGate(hardware, GateDirection.Exit, sharedGate: gate)).Succeeded);
        }
        f.Tickets.Clock.Value = end.AddMinutes(-3);
        await Compete(f.Student, oppositeDirections ? GateDirection.Exit : GateDirection.Entry,
            next.User, GateDirection.Entry);
        var rows = (await c.QueryAsync<(string User, int Session, string Status, string State)>("""
            SELECT a.user_id, a.cls_scdle_arnge_sn, a.sdt_att_record_status, r.reservation_state
            FROM dbo.sdt_att_record a LEFT JOIN dbo.sdt_ticket_credit_reservation r
                ON r.attendance_sn=a.sdt_att_record_sn
            WHERE a.user_id IN (@a,@b) AND a.cls_scdle_arnge_sn IN (@one,@two);
            """, pair)).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Contains((f.Student, first.Session, oppositeDirections ? "CheckOut" : "CheckIn", "Fixed"), rows);
        Assert.Contains((next.User, next.Session, "Pending", "Reserved"), rows);
        var entries = (await c.QueryAsync<(string User, int Session, string Kind)>("""
            SELECT d.usr_id,a.cls_scdle_arnge_sn,d.admission_kind
            FROM dbo.device_record d JOIN dbo.sdt_att_record a ON a.sdt_att_record_sn=d.attendance_sn
            WHERE d.usr_id IN (@a,@b) AND d.direction=1 AND d.outcome='Succeeded' AND d.operation_kind='ManualGate';
            """, pair)).ToArray();
        Assert.Equal(oppositeDirections ? 1 : 2, entries.Length);
        if (!oppositeDirections) Assert.Contains((f.Student, first.Session, "Return"), entries);
        Assert.Contains((next.User, next.Session, "PreEntry"), entries);

        f.Tickets.Clock.Value = end.AddMinutes(-2);
        if (oppositeDirections)
            Assert.True((await f.ExecuteManualGate(hardware, GateDirection.Exit, sharedGate: gate, studentId: next.User)).Succeeded);
        else
            await Compete(next.User, GateDirection.Exit, f.Student, GateDirection.Exit);

        var exits = (await c.QueryAsync<(string User, int Session, string Status, DateTime At, string State)>("""
            SELECT a.user_id,a.cls_scdle_arnge_sn,a.sdt_att_record_status,a.sdt_att_record_chk_out_time,r.reservation_state
            FROM dbo.sdt_att_record a JOIN dbo.sdt_ticket_credit_reservation r ON r.attendance_sn=a.sdt_att_record_sn
            WHERE a.user_id IN (@a,@b) AND a.cls_scdle_arnge_sn IN (@one,@two);
            """, pair)).ToArray();
        Assert.Equal(2, exits.Length);
        Assert.Contains((f.Student, first.Session, "CheckOut",
            oppositeDirections ? end.AddMinutes(-3) : end.AddMinutes(-2).AddSeconds(3), "Fixed"), exits);
        Assert.Contains((next.User, next.Session, "Cancelled", end.AddMinutes(-2), "Released"), exits);
        Assert.Equal(0, await f.UsageCount());
        foreach (var minute in new[] { 0, 16, 76 })
        {
            f.Tickets.Clock.Value = end.AddMinutes(minute);
            await f.RunCoordinator();
        }
        Assert.Equal(1, await f.UsageCount());
        Assert.Equal(0, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
        Assert.Equal(1, (await f.Tickets.Pass(next.Pass.Sn)).Remaining);
        Assert.Equal(0, await c.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.sdt_ticket_usage_log WHERE pass_id=@id", new { id = next.Pass.Id }));
    }

    [SqlServerFact]
    public async Task AdjacentClassExitBoundaryAndReentrySettleOnlyAttendedClasses()
    {
        foreach (var scenario in new[] { "preentry-exit", "return", "stay-exit", "cutoff", "cutoff-plus-ms" })
        {
            await using var f = new Fixture();
            await f.InitializeAdmission();
            using var c = f.Tickets.Open();
            Assert.Equal(1, await c.ExecuteAsync("""
                UPDATE dbo.sdt_ticket_pass SET credits_total=2,credits_remaining=2
                WHERE pass_sn=@pass AND owner_id=@student;
                """, new { pass = f.Pass.Sn, student = f.Student }));
            var end = f.Now.AddMinutes(55);
            var next = await f.AddContext(end.AddMinutes(5));
            await f.FixAttendance();
            var hardware = new ManualCommand(() => TurnstileCommandResult.Accepted(false));
            async Task Gate(DateTime at, GateDirection direction)
            {
                f.Tickets.Clock.Value = at;
                var result = await f.ExecuteManualGate(hardware, direction);
                Assert.True(result.Succeeded, scenario + " " + result.Code);
            }
            if (scenario != "stay-exit")
            {
                await Gate(end.AddMinutes(1), GateDirection.Exit);
                await Gate(end.AddMinutes(2), GateDirection.Entry);
            }
            var exit = scenario switch
            {
                "preentry-exit" => end.AddMinutes(4),
                "return" => end.AddMinutes(7),
                "stay-exit" => end.AddMinutes(10),
                "cutoff" => end.AddMinutes(15),
                _ => end.AddMinutes(15).AddMilliseconds(1)
            };
            await Gate(exit, GateDirection.Exit);
            if (scenario == "return") await Gate(end.AddMinutes(13), GateDirection.Entry);
            f.Tickets.Clock.Value = end.AddMinutes(15).AddSeconds(1);
            await f.RunCoordinator();
            f.Tickets.Clock.Value = end.AddMinutes(75).AddSeconds(1);
            await f.RunCoordinator();
            var expected = scenario is "return" or "cutoff-plus-ms" ? 1 : 0;
            Assert.Equal(1, await f.UsageCount());
            Assert.Equal(expected, await c.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.sdt_ticket_usage_log WHERE attendance_sn=@sn AND usage_action='Consume'",
                new { sn = next.Attendance }));
            Assert.Equal(1-expected, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
        }
    }

    [SqlServerFact]
    public async Task SameGateRequestSettlesLastCreditThenAdmitsToAdjacentClassOnce()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var end = f.Now.AddMinutes(55);
        var next = await f.AddContext(end.AddMinutes(5));
        await f.FixAttendance();
        await f.AddGateEvent(2, end);
        f.Tickets.Clock.Value = end.AddMinutes(1);
        var plan = await f.Tickets.AddPlan(type: "M_PASS");
        var renewed = await f.Tickets.SeedPass(f.Student, plan, source: f.Pass.Sn, paidAt: end);
        var command = new ManualCommand(() => TurnstileCommandResult.Accepted(false));
        var request = Guid.NewGuid();
        var entry = await f.ExecuteManualGate(command, GateDirection.Entry, request);
        Assert.True(entry.Succeeded, entry.Code);
        Assert.True((await f.ExecuteManualGate(command, GateDirection.Entry, request)).Replayed);
        Assert.Equal(1, command.Calls);
        Assert.Equal(1, await f.UsageCount());
        Assert.Equal("Active", (await f.Tickets.Pass(renewed.Sn)).Status);
        f.Tickets.Clock.Value = end.AddMinutes(2);
        Assert.True((await f.ExecuteManualGate(command, GateDirection.Exit)).Succeeded);
        var row = await f.Tickets.Transaction(sp => sp.GetRequiredService<IClassAttendanceRepository>()
            .FindAttendanceAsync(next.Attendance, default));
        Assert.Equal("Cancelled", row?.Status);
    }

    [SqlServerFact]
    public async Task Adjacent_04_09_ShouldRequestSettlementOnlyWhenLastCreditHasEligibleSuccessor()
    {
        foreach (var scenario in new[] { "monthly", "extra", "last" })
        {
            await using var f = new Fixture();
            await f.InitializeAdmission(scenario == "monthly" ? "M_PASS" : "PACK");
            if (scenario == "extra")
            {
                using var c = f.Tickets.Open();
                Assert.Equal(1, await c.ExecuteAsync("""
                    UPDATE dbo.sdt_ticket_pass SET credits_remaining=2,credits_total=2
                    WHERE pass_sn=@pass AND owner_id=@student;
                    """, new { pass = f.Pass.Sn, student = f.Student }));
            }
            var end = f.Now.AddMinutes(55);
            var next = await f.AddContext(end.AddMinutes(5));
            await f.FixAttendance();
            f.Tickets.Clock.Value = end;
            var id = await f.PendingItem(end);
            Task<ClassPreparation?> Check() => f.Tickets.Transaction(async sp =>
            {
                var repo = sp.GetRequiredService<IClassAttendanceRepository>();
                await repo.LockCalendarAsync(default);
                var course = (await repo.LockSessionAsync(next.Session, default))!;
                await sp.GetRequiredService<ITicketPassRepository>().LockOwnerAsync(f.Student, default);
                return await sp.GetRequiredService<AdjacentSettlementService>()
                    .CheckAsync(f.Student, course, id, f.Now, default);
            });
            if (scenario != "last")
            {
                Assert.Null(await Check());
                Assert.Equal(0, await f.UsageCount());
                continue;
            }
            Assert.Equal("CLASS_NO_USABLE_TICKET", (await Check())?.Code);
            var plan = await f.Tickets.AddPlan(type: "M_PASS");
            var renewed = await f.Tickets.SeedPass(f.Student, plan, source: f.Pass.Sn, paidAt: f.Now);
            Assert.Equal(id, (await Check())?.SettlementItemSn);
            Assert.Equal(0, await f.UsageCount());
            Assert.Equal("CLASS_SETTLED", (await f.SettlePending(id))?.Code);
            Assert.Equal("UnActive", (await f.Tickets.Pass(renewed.Sn)).Status);
            await Assert.ThrowsAsync<ForcedRollback>(() => f.Tickets.Transaction<bool>(async sp =>
            {
                var active = await sp.GetRequiredService<ICurrentTicketService>()
                    .ReconcileAsync(f.Student, f.Now, "SYSTEM", default);
                Assert.Equal(renewed.Id, active?.TicketId);
                throw new ForcedRollback();
            }));
            Assert.Equal("UnActive", (await f.Tickets.Pass(renewed.Sn)).Status);
            Assert.Null(await f.SettlePending(id));
            Assert.Equal(1, await f.UsageCount());
            Assert.Equal("Depleted", (await f.Tickets.Pass(f.Pass.Sn)).Status);
        }
    }

    [SqlServerFact]
    public async Task ActualSessionConflictUsesFiveMinuteGap()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.Tickets.Transaction(async sp =>
        {
            var repo = sp.GetRequiredService<IScheduleSessionRepository>();
            var first = (await repo.GetByIdAsync(f.Contexts[0].Session.ToString(), default))!;
            foreach (var gap in new[] { 4, 5, 10, 11 })
            {
                var start = first.EndAt.AddMinutes(gap);
                var candidate = gym_system.Domain.Entities.ScheduleSessions.ScheduleSession.Rehydrate(
                    first.ArrangeSn + 1, "TEST", first.Date, first.ClassId, first.ClassName, first.ClassLabelColor,
                    first.InstructorId, first.InstructorName, start, start.AddMinutes(55), first.Status,
                    first.Source, first.RuleSn, first.IsFree);
                var conflict = await repo.GetOverlappingSchedulesSessionAsync(candidate, default);
                Assert.Equal(gap < 5, conflict != null);
            }
            return true;
        });
    }

    [SqlServerFact]
    public async Task AdjacentSettlementIncludesEndForBothPersonalAndBackgroundWork()
    {
        foreach (var gap in new[] { 5, 10, 11 })
        {
            await using var f = new Fixture();
            await f.InitializeAdmission();
            var end = f.Now.AddMinutes(55);
            await f.AddContext(end.AddMinutes(gap));
            await f.FixAttendance();
            f.Tickets.Clock.Value = end.AddMilliseconds(-1);
            var id = await f.PendingItem(end);
            Assert.Null(await f.SettlePending(id));
            Assert.Equal(0, await f.RunCoordinator());
            f.Tickets.Clock.Value = end;
            if (gap == 5)
                Assert.Equal("CLASS_SETTLED", (await f.SettlePending(id))?.Code);
            if (gap == 11)
            {
                Assert.Null(await f.SettlePending(id));
                Assert.Equal(0, await f.RunCoordinator());
                f.Tickets.Clock.Value = end.AddMinutes(10);
                Assert.Equal(0, await f.RunCoordinator());
                f.Tickets.Clock.Value = end.AddMinutes(10).AddMilliseconds(1);
            }
            Assert.Equal(1, await f.RunCoordinator());
            Assert.Equal(("Completed", 1), await f.SettlementAttempts());
            Assert.Equal(1, await f.UsageCount());
        }
    }

    [SqlServerFact]
    public async Task PersonalSettlementHonorsDeadlineAndLeavesClassLeaseForWorker()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.FixAttendance();
        var end = await f.AdvanceToSettlement();
        var id = await f.PendingItem(end);
        Assert.Null(await f.SettlePending(id));
        await f.AdvanceToSettlement(1);
        Assert.Equal("CLASS_SETTLED", (await f.SettlePending(id))?.Code);
        Assert.Null(await f.SettlePending(id));
        Assert.Equal(1, await f.RunCoordinator());
        Assert.Equal(("Completed", 1), await f.SettlementAttempts());
        Assert.Equal(1, await f.UsageCount());
    }

    [SqlServerFact]
    public async Task LostCommitResponseRechecksCompletedItemWithoutDebitingAgain()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.FixAttendance();
        var id = await f.PendingItem(await f.AdvanceToSettlement(1));
        var result = await f.SettlePending(id, loseResponse: true);
        Assert.Equal("SETTLEMENT_ALREADY_CONSUMED", result?.Code);
        Assert.Equal(("Completed", 1), await f.SettlementAttempts());
        Assert.Equal(1, await f.UsageCount());
        Assert.Equal(0, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
    }

    [SqlServerFact]
    public async Task WorkerAndPersonalSettlementShareOneDebitAndOneAttempt()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.FixAttendance();
        var id = await f.PendingItem(await f.AdvanceToSettlement(1));
        await Task.WhenAll(f.RunCoordinator(), f.SettlePending(id));
        Assert.Equal(("Completed", 1), await f.SettlementAttempts());
        Assert.Equal(1, await f.UsageCount());
        Assert.Equal(0, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
    }

    [SqlServerFact]
    public async Task ConcurrentSettlementOfOneAttendanceDebitsOnlyOnce()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.FixAttendance();
        await f.AdvanceToSettlement(1);
        var results = await Task.WhenAll(
            f.Tickets.Transaction(sp => f.SettleIn(sp, "Manual")),
            f.Tickets.Transaction(sp => f.SettleIn(sp)));
        Assert.All(results, result => Assert.Equal("Completed", result.State));
        Assert.Single(results.Where(x => x.Code == "CLASS_SETTLED"));
        Assert.Single(results.Where(x => x.Code == "SETTLEMENT_ALREADY_CONSUMED"));
        Assert.Equal(1, await f.UsageCount());
        Assert.Equal(0, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
    }

    [SqlServerFact]
    public async Task SettlementHonorsStrictBoundaryDebitsOnceAndDoesNotActivateSuccessor()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.FixAttendance();
        var nextPlan = await f.Tickets.AddPlan();
        var next = await f.Tickets.SeedPass(f.Student, nextPlan, paidAt: f.Now.AddMinutes(-30));
        var end = await f.AdvanceToSettlement();
        Assert.Equal(0, await f.RunCoordinator()); // Exact end + 10 is still within return window.
        f.Tickets.Clock.Value = f.Now.AddMilliseconds(1);
        Assert.Equal(1, await f.RunCoordinator());
        Assert.Equal(0, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
        Assert.Equal("Depleted", (await f.Tickets.Pass(f.Pass.Sn)).Status);
        Assert.Equal(end, (await f.Tickets.Pass(f.Pass.Sn)).EndedAt);
        Assert.Equal("UnActive", (await f.Tickets.Pass(next.Sn)).Status);
        var hold = Assert.Single(await f.Holds());
        Assert.Equal(CreditReservationState.Consumed, hold.State);
        using var c = f.Tickets.Open();
        var usage = await c.QuerySingleAsync<ClassTicketUsage>("""
            SELECT usage_sn AS UsageSn,pass_id AS PassId,attendance_sn AS AttendanceSn,usage_action AS Action,
                usage_type AS Source,deducted_credits AS Credits,credits_before_snapshot AS [Before],
                rem_credits_snapshot AS [After],usage_dt AS BusinessAt,recorded_at AS RecordedAt,
                reversed_usage_sn AS ReversedUsageSn,reinstates_reverse_sn AS ReinstatesReverseSn
            FROM dbo.sdt_ticket_usage_log WHERE attendance_sn=@attendance;
            """, new { attendance = f.Contexts[0].Attendance });
        Assert.Equal(hold.UsageSn, usage.UsageSn);
        Assert.Equal(("Consume", "Auto_Settlement", 1, 1, 0),
            (usage.Action, usage.Source, usage.Credits, usage.Before, usage.After));
        Assert.Equal(end, usage.BusinessAt);
        Assert.NotNull(usage.RecordedAt);
        Assert.Equal(0, await f.RunCoordinator());
        Assert.Equal(1, await f.UsageCount());
    }

    [SqlServerFact]
    public async Task SettlementMonthlyCompletesWithoutUsageOrCreditHold()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS");
        await f.FixAttendance();
        await f.AdvanceToSettlement(1);
        Assert.Equal(1, await f.RunCoordinator());
        Assert.Equal(0, await f.UsageCount());
        Assert.Empty(await f.Holds());
        Assert.Equal("Completed", await f.SettlementState());
    }

    [SqlServerFact]
    public async Task SettlementRollsBackDebitUsageAndConsumptionWithCallerTransaction()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.FixAttendance();
        await f.AdvanceToSettlement(1);
        await Assert.ThrowsAsync<ForcedRollback>(() => f.Tickets.Transaction<bool>(async sp =>
        {
            Assert.Equal("Completed", (await f.SettleIn(sp)).State);
            throw new ForcedRollback();
        }));
        Assert.Equal(1, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
        Assert.Equal(CreditReservationState.Fixed, Assert.Single(await f.Holds()).State);
        Assert.Equal(0, await f.UsageCount());
        Assert.Equal(1, await f.RunCoordinator());
        Assert.Equal(1, await f.UsageCount());
    }

    [SqlServerFact]
    public async Task ManualAndAutomaticSettlementShareTheSameAttendanceDeduplication()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.FixAttendance();
        await f.AdvanceToSettlement(1);
        await f.Tickets.Transaction(async sp =>
        {
            Assert.Equal("CLASS_SETTLED", (await f.SettleIn(sp, "Manual")).Code);
            // The manual application flow must complete its B item in this transaction too.
            return true;
        });
        Assert.Equal(1, await f.RunCoordinator());
        Assert.Equal(1, await f.UsageCount());
        Assert.Equal(0, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
        Assert.Equal("Completed", await f.SettlementState());
    }

    [SqlServerFact]
    public async Task FixedBalanceConflictRetainsHoldAndDoesNotDebitNegative()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.FixAttendance();
        using var c = f.Tickets.Open();
        await c.ExecuteAsync("UPDATE dbo.sdt_ticket_pass SET credits_remaining=0 WHERE pass_sn=@pass AND owner_id=@Student",
            new { pass = f.Pass.Sn, f.Student });
        await f.AdvanceToSettlement(1);
        Assert.Equal(1, await f.RunCoordinator());
        Assert.Equal("NeedsReview", await f.SettlementState());
        Assert.Equal(CreditReservationState.NeedsReview, Assert.Single(await f.Holds()).State);
        Assert.Equal(0, await f.UsageCount());
        Assert.Equal(0, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
    }

    [SqlServerFact]
    public async Task FixedAttendanceUnfinishedAcrossDateGoesToReviewWithoutDebit()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.FixAttendance();
        f.Tickets.Clock.Value = f.Now.Date.AddDays(1).AddHours(1);
        Assert.Equal(1, await f.RunCoordinator());
        Assert.Equal("NeedsReview", await f.SettlementState());
        Assert.Equal(1, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
        Assert.Equal(0, await f.UsageCount());
        Assert.True(Assert.Single(await f.Holds()).HoldsCredit);
    }

    [SqlServerFact]
    public async Task SettlementRunningIsPerStudentAndDoesNotSendHardware()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS");
        var previous = await f.AddContext(f.Now.AddHours(-2));
        using var c = f.Tickets.Open();
        await c.ExecuteAsync("""
            INSERT dbo.class_processing_job (cls_scdle_arnge_sn,phase,processing_state,class_start_at,
                class_end_at,instructor_id,scheduled_at,created_at,updated_at,lease_token,lease_owner,lease_expires_at)
            SELECT @session,'B','Running',cls_scdle_arnge_st,cls_scdle_arnge_et,@Student,
                DATEADD(MINUTE,10,cls_scdle_arnge_et),@now,@now,NEWID(),@Marker,DATEADD(MINUTE,2,@now)
            FROM dbo.cls_scdle_arnge WHERE cls_scdle_arnge_sn=@session;
            INSERT dbo.class_processing_item (job_sn,user_id,attendance_sn,processing_state,created_at,updated_at)
            SELECT job_sn,@Student,@attendance,'Running',@now,@now FROM dbo.class_processing_job WHERE cls_scdle_arnge_sn=@session AND phase='B';
            """, new { session = previous.Session, f.Student, attendance = previous.Attendance, now = f.Now, f.Tickets.Marker });
        var result = await f.ExecuteGate();
        Assert.Equal("Denied", result.Outcome);
        Assert.Equal("PREVIOUS_SETTLEMENT_PROCESSING", result.Code);
    }

    [SqlServerFact]
    public async Task ActualGatePipelineDoesNotActivateQueuedTicketBeforePreviousSettlement()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS");
        var next = await f.SeedExpiredTicketWithQueuedSuccessor(previousAttendance: true);
        var result = await f.ExecuteGate();
        Assert.Equal("Denied", result.Outcome);
        Assert.Equal("PREVIOUS_SETTLEMENT_PENDING", result.Code);
        Assert.Equal("Active", (await f.Tickets.Pass(f.Pass.Sn)).Status);
        Assert.Equal("UnActive", (await f.Tickets.Pass(next.Sn)).Status);
        Assert.Equal(0, await f.HoldCount());
    }

    [SqlServerFact]
    public async Task NextAttendanceWaitsForPreviousSettlementWithoutActivatingQueuedTicket()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS");
        var next = await f.SeedExpiredTicketWithQueuedSuccessor(previousAttendance: true);
        await f.AddGateEvent(1, f.Now);
        f.Tickets.Clock.Value = f.Now.AddMinutes(6);
        var result = await f.Confirm();
        Assert.Equal("Blocked", result.State);
        Assert.Equal("PREVIOUS_SETTLEMENT_PENDING", result.Code);
        Assert.NotNull(result.BlockedBy);
        Assert.Equal("Active", (await f.Tickets.Pass(f.Pass.Sn)).Status);
        Assert.Equal("UnActive", (await f.Tickets.Pass(next.Sn)).Status);
    }

    [SqlServerFact]
    public async Task NextAttendanceCanActivateQueuedTicketWithoutNewEntryRequest()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission("M_PASS");
        var next = await f.SeedExpiredTicketWithQueuedSuccessor(previousAttendance: false);
        // Existing successful presence event, not a new gate request at confirmation time.
        await f.AddGateEvent(1, f.Now);
        f.Tickets.Clock.Value = f.Now.AddMinutes(6);
        Assert.Equal("ATTENDANCE_CONFIRMED", (await f.Confirm()).Code);
        Assert.Equal("Expire", (await f.Tickets.Pass(f.Pass.Sn)).Status);
        Assert.Equal("Active", (await f.Tickets.Pass(next.Sn)).Status);
        Assert.Equal(0, await f.HoldCount());
        var row = await f.Tickets.Transaction(sp => sp.GetRequiredService<IClassAttendanceRepository>()
            .FindAttendanceAsync(f.Contexts[0].Attendance, default));
        Assert.Equal(next.Id, row!.PassId);
    }

    private sealed class FailConfirmationCommit(IUnitOfWork inner) : IUnitOfWork
    {
        private int commits;
        public Task BeginAsync(CancellationToken ct) => inner.BeginAsync(ct);
        public Task RollbackAsync(CancellationToken ct) => inner.RollbackAsync(ct);
        public Task CommitAsync(CancellationToken ct)
        {
            // Discovery, lease and attempt have committed. Fail the confirmation transaction.
            if (++commits == 4) throw new TimeoutException("Test-only A commit failure.");
            return inner.CommitAsync(ct);
        }
    }

    private sealed class LostCommitResponse(IUnitOfWork inner) : IUnitOfWork
    {
        public Task BeginAsync(CancellationToken ct) => inner.BeginAsync(ct);
        public Task RollbackAsync(CancellationToken ct) => inner.RollbackAsync(ct);
        public async Task CommitAsync(CancellationToken ct)
        {
            await inner.CommitAsync(ct);
            throw new TimeoutException("Test-only lost commit response.");
        }
    }

    private sealed class TimeoutPolicy : IClassProcessingErrorPolicy
    {
        public bool IsTransient(Exception error) => error is TimeoutException;
    }

    private sealed class FailAfterDebit(IClassSettlementRepository inner) : IClassSettlementRepository
    {
        public Task<ClassWorkItem?> FindConfirmationAsync(int sessionSn, string userId, CancellationToken ct)
            => inner.FindConfirmationAsync(sessionSn, userId, ct);
        public Task<bool> HasUnlinkedSettlementHistoryAsync(string userId, CancellationToken ct)
            => inner.HasUnlinkedSettlementHistoryAsync(userId, ct);
        public Task<IReadOnlyList<ClassTicketUsage>> GetUsageAsync(int attendanceSn, CancellationToken ct)
            => inner.GetUsageAsync(attendanceSn, ct);
        public async Task<int> DebitAsync(AdmissionTicket ticket, int attendanceSn, DateTime businessAt,
            DateTime recordedAt, string source, string operatorId, CancellationToken ct)
        {
            await inner.DebitAsync(ticket, attendanceSn, businessAt, recordedAt, source, operatorId, ct);
            throw new TimeoutException("Test-only post-debit timeout.");
        }
    }

    private sealed class NeverDispatch : ITurnstileCommandClient
    {
        public Task<TurnstileCommandResult> OpenDoorAsync(int controllerSN, int doorNo, CancellationToken ct)
            => throw new InvalidOperationException("Denied settlement must never dispatch hardware.");
        public Task<TurnstileCommandResult> QueryStatusAsync(int controllerSN, CancellationToken ct)
            => throw new NotSupportedException();
    }

    [SqlServerFact]
    public async Task CleanupFailureRollsBackChildrenAndPreservesParentOwnershipForRecovery()
    {
        await using var f = new Fixture();
        await f.Initialize();
        await f.Reserve(f.Contexts[0]);
        var request = await f.AddGateEvent(1, f.Now);
        using var c = f.Tickets.Open();
        // An event not carrying this fixture's device marker must stop cleanup, not widen it.
        Assert.Equal(1, await c.ExecuteAsync("""
            UPDATE dbo.device_record SET device_id='UNEXPECTED_TEST_SOURCE'
            WHERE request_id=@request AND usr_id=@Student AND device_id=@Marker;
            """, new { request, f.Student, f.Tickets.Marker }));
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.DisposeAsync().AsTask());
            Assert.Equal(1, await c.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.users WHERE usr_id=@Student AND usr_name=@Marker", new { f.Student, f.Tickets.Marker }));
            Assert.Equal(1, await c.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.sdt_ticket_pass WHERE pass_sn=@pass AND owner_id=@Student", new { pass = f.Pass.Sn, f.Student }));
            Assert.Equal(1, await f.HoldCount());
            Assert.Equal(1, await c.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.sdt_att_record WHERE sdt_att_record_sn=@attendance AND user_id=@Student",
                new { attendance = f.Contexts[0].Attendance, f.Student }));
        }
        finally
        {
            // Restore only this exact test event so normal disposal can complete.
            await c.ExecuteAsync("""
                UPDATE dbo.device_record SET device_id=@Marker
                WHERE request_id=@request AND usr_id=@Student AND device_id='UNEXPECTED_TEST_SOURCE';
                """, new { request, f.Student, f.Tickets.Marker });
        }
    }

    [SqlServerFact]
    public async Task OneStudentsTechnicalFailureDoesNotRollbackOthersOrBecomeNoTicket()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.AddGateEvent(1, f.Now);
        var brokenUser = await f.AddBrokenAttendanceCandidate();
        f.Tickets.Clock.Value = f.Now.AddMinutes(6);
        Assert.Equal(1, await f.RunCoordinator());
        Assert.Equal(CreditReservationState.Fixed, Assert.Single(await f.Holds()).State);
        using var c = f.Tickets.Open();
        var broken = await c.QuerySingleAsync<(string State, string Code)>("""
            SELECT processing_state,result_code FROM dbo.class_processing_item
            WHERE job_sn=@job AND user_id=@brokenUser;
            """, new { job = f.Contexts[0].Job, brokenUser });
        Assert.Equal(("NeedsReview", "CLASS_WORK_REVIEW_REQUIRED"), broken);
        Assert.Equal("Completed", await c.ExecuteScalarAsync<string>(
            "SELECT processing_state FROM dbo.class_processing_item WHERE item_sn=@item", new { item = f.Contexts[0].Item }));
        Assert.Equal("NeedsReview", await c.ExecuteScalarAsync<string>(
            "SELECT processing_state FROM dbo.class_processing_job WHERE job_sn=@job", new { job = f.Contexts[0].Job }));
        Assert.Equal(0, await f.RunCoordinator());
        Assert.Equal(1, await f.HoldCount());
    }

    [SqlServerFact]
    public async Task CoordinatorProcessesDueAttendanceOnceAndDoesNotPretendBCompleted()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.AddGateEvent(1, f.Now);
        f.Tickets.Clock.Value = f.Now.AddMinutes(6);
        Assert.Equal(1, await f.RunCoordinator());
        Assert.Equal(CreditReservationState.Fixed, Assert.Single(await f.Holds()).State);
        Assert.Equal(1, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
        Assert.Equal(0, await f.RunCoordinator());
        Assert.Equal(1, await f.HoldCount());
        using var c = f.Tickets.Open();
        var phases = (await c.QueryAsync<(string Phase, string State)>("""
            SELECT phase,processing_state FROM dbo.class_processing_job
            WHERE cls_scdle_arnge_sn=@session ORDER BY phase;
            """, new { session = f.Contexts[0].Session })).ToArray();
        Assert.Equal(new[] { ("A", "Completed"), ("B", "Pending") }, phases);
    }

    [SqlServerFact]
    public async Task CoordinatorRecoversExpiredLeaseAndKeepsMissingHistoryUnsettled()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        f.Tickets.Clock.Value = f.Now.AddMinutes(6);
        await f.Tickets.Transaction(async sp =>
        {
            Assert.NotNull(await sp.GetRequiredService<IClassProcessingRepository>()
                .TryLeaseAsync(f.Contexts[0].Job, Guid.NewGuid(), f.Tickets.Marker, f.Now, default));
            return true;
        });
        f.Tickets.Clock.Value = f.Now.AddMinutes(2);
        Assert.Equal(1, await f.RunCoordinator());
        using var c = f.Tickets.Open();
        Assert.Equal("NeedsReview", await c.ExecuteScalarAsync<string>(
            "SELECT processing_state FROM dbo.class_processing_job WHERE job_sn=@job", new { job = f.Contexts[0].Job }));
        Assert.Equal("NeedsReview", await c.ExecuteScalarAsync<string>(
            "SELECT processing_state FROM dbo.class_processing_item WHERE item_sn=@item", new { item = f.Contexts[0].Item }));
        Assert.Equal(0, await f.RunCoordinator());
    }

    [SqlServerFact]
    public async Task FirstCoursePreEntryBindsAndReservesExactlyTenMinutesBeforeStart()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission(startOffsetMinutes: 10);
        var request = await f.AddGateEvent(1, f.Now, "Requested");
        Assert.True((await f.Prepare(request)).Allowed);
        var context = await f.Tickets.Transaction(sp => sp.GetRequiredService<IClassAttendanceRepository>()
            .GetRequestContextAsync(request, f.Student, default));
        Assert.Equal("PreEntry", context?.Kind);
        Assert.Equal(CreditReservationState.Reserved, Assert.Single(await f.Holds()).State);
        await f.CompleteGate(request, "Failed");
        Assert.Equal(CreditReservationState.Released, Assert.Single(await f.Holds()).State);
        Assert.Equal(1, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
    }

    [SqlServerFact]
    public async Task GatePreparationStoresExactContextAndFailureReleasesOnlyNewHold()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var request = await f.AddGateEvent(1, f.Now, "Requested");
        Assert.True((await f.Prepare(request)).Allowed);
        var context = await f.Tickets.Transaction(sp => sp.GetRequiredService<IClassAttendanceRepository>()
            .GetRequestContextAsync(request, f.Student, default));
        Assert.NotNull(context);
        Assert.Equal("RegularEntry", context.Kind);
        Assert.True(context.CreatedReservation);
        Assert.False(context.CreatedPending); // This fixture already owns a Pending attendance.
        await f.CompleteGate(request, "Failed");
        var hold = Assert.Single(await f.Holds());
        Assert.Equal(context.ReservationSn, hold.ReservationSn);
        Assert.Equal(CreditReservationState.Released, hold.State);
        Assert.Equal(1, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
    }

    [SqlServerFact]
    public async Task FailedSecondAttemptDoesNotReleaseHoldCreatedByFirstRequest()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var first = await f.AddGateEvent(1, f.Now, "Requested");
        Assert.True((await f.Prepare(first)).Allowed);
        await f.CompleteGate(first, "Succeeded");
        var second = await f.AddGateEvent(1, f.Now.AddSeconds(1), "Requested");
        f.Tickets.Clock.Value = f.Now.AddSeconds(1);
        Assert.True((await f.Prepare(second)).Allowed);
        await f.CompleteGate(second, "Failed");
        Assert.Equal(CreditReservationState.Reserved, Assert.Single(await f.Holds()).State);
    }

    [SqlServerFact]
    public async Task UnknownGateCompletionKeepsReservationAndMarksAttendanceForReview()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var request = await f.AddGateEvent(1, f.Now, "Requested");
        Assert.True((await f.Prepare(request)).Allowed);
        await f.CompleteGate(request, "Unknown");
        Assert.Equal(CreditReservationState.NeedsReview, Assert.Single(await f.Holds()).State);
        var row = await f.Tickets.Transaction(sp => sp.GetRequiredService<IClassAttendanceRepository>()
            .FindAttendanceAsync(f.Contexts[0].Attendance, default));
        Assert.Equal("NeedsReview", row!.Status);
    }

    [SqlServerFact]
    public async Task SimulatedGateSuccessDoesNotKeepNewCreditHold()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var request = await f.AddGateEvent(1, f.Now, "Requested");
        Assert.True((await f.Prepare(request)).Allowed);
        await f.CompleteGate(request, "Succeeded", simulated: true);
        Assert.Equal(CreditReservationState.Released, Assert.Single(await f.Holds()).State);
    }

    [SqlServerFact]
    public async Task GateSuccessReceivedAfterCutoffPreservesActualTimeAndRequiresReview()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var request = await f.AddGateEvent(1, f.Now, "Requested");
        Assert.True((await f.Prepare(request)).Allowed);
        f.Tickets.Clock.Value = f.Now.AddMinutes(5).AddMilliseconds(1);
        Assert.Equal("CLASS_ENTRY_LATE", (await f.CompleteGate(request, "Succeeded")).Code);
        Assert.Equal(CreditReservationState.NeedsReview, Assert.Single(await f.Holds()).State);
    }

    [SqlServerFact]
    public async Task SuccessfulEntryFixesPackAtCutoffWithoutDebitingAndReplayKeepsSameHold()
    {
        await using var f = new Fixture();
        await f.Initialize(-11, -30);
        await f.AddGateEvent(1, f.Now.AddMinutes(-1));
        var first = await f.Confirm();
        Assert.Equal("Completed", first.State);
        Assert.Equal("ATTENDANCE_CONFIRMED", first.Code);
        var rows = await f.Tickets.Transaction(sp => sp.GetRequiredService<ICreditReservationRepository>()
            .GetByAttendanceAsync(f.Contexts[0].Attendance, default));
        var hold = Assert.Single(rows);
        Assert.Equal(CreditReservationState.Fixed, hold.State);
        Assert.Equal(f.Pass.Sn, hold.PassSn);
        Assert.Equal(1, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
        Assert.Equal("ATTENDANCE_ALREADY_CONFIRMED", (await f.Confirm()).Code);
        Assert.Equal(1, await f.HoldCount());
    }

    [SqlServerFact]
    public async Task MonthlyAttendanceFreezesTicketWithoutCreditReservation()
    {
        await using var f = new Fixture();
        await f.Initialize(-11, -30, "M_PASS");
        await f.AddGateEvent(1, f.Now.AddMinutes(-2));
        Assert.Equal("ATTENDANCE_CONFIRMED", (await f.Confirm()).Code);
        Assert.Equal(0, await f.HoldCount());
        var row = await f.Tickets.Transaction(sp => sp.GetRequiredService<IClassAttendanceRepository>()
            .FindAttendanceAsync(f.Contexts[0].Attendance, default));
        Assert.True(row!.ConfirmedEligible);
        Assert.Equal(f.Pass.Id, row.PassId);
    }

    [SqlServerFact]
    public async Task ExitBeforeCutoffReleasesTemporaryHoldAndDoesNotConfirmAttendance()
    {
        await using var f = new Fixture();
        await f.Initialize(-11, -30);
        await f.Reserve(f.Contexts[0]);
        await f.AddGateEvent(1, f.Now.AddMinutes(-5));
        await f.AddGateEvent(2, f.Now.AddMinutes(-2));
        Assert.Equal("Skipped", (await f.Confirm()).State);
        var holds = await f.Tickets.Transaction(sp => sp.GetRequiredService<ICreditReservationRepository>()
            .GetByAttendanceAsync(f.Contexts[0].Attendance, default));
        Assert.Equal(CreditReservationState.Released, Assert.Single(holds).State);
        Assert.Equal(1, (await f.Tickets.Pass(f.Pass.Sn)).Remaining);
    }

    [SqlServerFact]
    public async Task UnknownGateOutcomeCannotCreateGuessedAttendanceOrReleaseHeldCredit()
    {
        await using var f = new Fixture();
        await f.Initialize(-11, -30);
        await f.Reserve(f.Contexts[0]);
        await f.AddGateEvent(1, f.Now.AddMinutes(-2), "Unknown");
        var result = await f.Confirm();
        Assert.Equal("NeedsReview", result.State);
        Assert.Equal("GATE_RESULT_UNRESOLVED", result.Code);
        var holds = await f.Tickets.Transaction(sp => sp.GetRequiredService<ICreditReservationRepository>()
            .GetByAttendanceAsync(f.Contexts[0].Attendance, default));
        Assert.Equal(CreditReservationState.NeedsReview, Assert.Single(holds).State);
    }

    [SqlServerFact]
    public async Task ConfirmationCannotSealExactlyAtInclusiveCutoff()
    {
        await using var f = new Fixture();
        await f.Initialize(-10);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Confirm());
        Assert.Equal(0, await f.HoldCount());
    }

    [SqlServerFact]
    public async Task MissingOriginalGateHistoryPreservesHoldForReviewWithoutGuessingAttendance()
    {
        await using var f = new Fixture();
        await f.Initialize(-11);
        await f.Reserve(f.Contexts[0]);
        var result = await f.Confirm();
        Assert.Equal("NeedsReview", result.State);
        Assert.Equal("GATE_HISTORY_INCOMPLETE", result.Code);
        var holds = await f.Tickets.Transaction(sp => sp.GetRequiredService<ICreditReservationRepository>()
            .GetByAttendanceAsync(f.Contexts[0].Attendance, default));
        Assert.Equal(CreditReservationState.NeedsReview, Assert.Single(holds).State);
        Assert.True(holds[0].HoldsCredit);
        Assert.Equal("NeedsReview", (await f.Confirm()).State);
    }

    [SqlServerFact]
    public async Task ConfirmedPackAttendanceWithoutFixedHoldCannotBeDeclaredComplete()
    {
        await using var f = new Fixture();
        await f.Initialize(-11);
        await f.Tickets.Transaction(async sp =>
        {
            var repo = sp.GetRequiredService<IClassAttendanceRepository>();
            var row = (await repo.FindAttendanceAsync(f.Contexts[0].Attendance, default))!;
            await repo.UpdateAttendanceAsync(row, row with { Status = "CheckIn", Eligibility = "Eligible", PassId = f.Pass.Id }, default);
            return true;
        });
        var result = await f.Confirm();
        Assert.Equal("NeedsReview", result.State);
        Assert.Equal("CONFIRMED_ATTENDANCE_INCONSISTENT", result.Code);
    }

    [SqlServerFact]
    public async Task ExpiredLeaseCanBeReclaimedAndOldTokenCannotWrite()
    {
        await using var f = new Fixture();
        await f.Initialize(-11);
        var id = f.Contexts[0].Job;
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await f.Tickets.Transaction(async sp =>
        {
            var work = sp.GetRequiredService<IClassProcessingRepository>();
            Assert.NotNull(await work.TryLeaseAsync(id, first, f.Tickets.Marker, f.Now, default));
            Assert.Null(await work.TryLeaseAsync(id, second, f.Tickets.Marker, f.Now.AddSeconds(1), default));
            Assert.NotNull(await work.TryLeaseAsync(id, second, f.Tickets.Marker, f.Now.AddMinutes(2), default));
            return true;
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Tickets.Transaction(sp => sp
            .GetRequiredService<IClassProcessingRepository>().VerifyAndRenewLeaseAsync(id, first, f.Now.AddMinutes(2), default)));
    }

    [SqlServerFact]
    public async Task CompletedWorkItemCannotBeProcessedTwice()
    {
        await using var f = new Fixture();
        await f.Initialize(-11);
        var context = f.Contexts[0];
        var item = new ClassWorkItem(context.Item, context.Job, f.Student, context.Attendance, "Pending", 0);
        await f.Tickets.Transaction(async sp =>
        {
            await sp.GetRequiredService<IClassProcessingRepository>().CompleteItemAsync(item,
                "Completed", context.Attendance, "TEST_COMPLETED", "Test-owned work completed.", null, f.Now, default);
            return true;
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Tickets.Transaction(async sp =>
        {
            await sp.GetRequiredService<IClassProcessingRepository>().CompleteItemAsync(item,
                "Completed", context.Attendance, "TEST_COMPLETED", "Do not replay.", null, f.Now, default);
            return true;
        }));
    }

    [SqlServerFact]
    public async Task RepositoryRejectsCallsWithoutCallerTransaction()
    {
        await using var f = new Fixture();
        using var scope = f.Tickets.Provider.CreateScope();
        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.ServiceProvider
            .GetRequiredService<ICreditReservationRepository>().FindByKeyAsync("not-written", default));
    }

    [SqlServerFact]
    public async Task ReserveReplayAndFixRoundTripThroughSqlWithStoredTimePrecision()
    {
        await using var f = new Fixture();
        await f.Initialize();
        var first = await f.Reserve(f.Contexts[0]);
        var again = await f.Reserve(f.Contexts[0]);
        Assert.True(first.Created);
        Assert.False(again.Created);
        Assert.Equal(first.Reservation, again.Reservation);
        Assert.Equal(0, first.Reservation.CreatedAt.Ticks % TimeSpan.TicksPerMillisecond);
        var fixedHold = await f.Tickets.Transaction(sp => sp.GetRequiredService<CreditReservationService>()
            .FixAsync(f.Student, first.Reservation.ReservationSn!.Value, f.Now.AddMinutes(5)));
        Assert.Equal(CreditReservationState.Fixed, fixedHold.State);
        Assert.True(fixedHold.HoldsCredit);
    }

    [SqlServerFact]
    public async Task FailedCallerTransactionRollsBackInsertedHold()
    {
        await using var f = new Fixture();
        await f.Initialize();
        await Assert.ThrowsAsync<ForcedRollback>(() => f.Tickets.Transaction<int>(async sp =>
        {
            await f.ReserveIn(sp, f.Contexts[0]);
            throw new ForcedRollback();
        }));
        Assert.Equal(0, await f.HoldCount());
    }

    [SqlServerFact]
    public async Task StaleOriginalSnapshotCannotOverwriteCommittedFixedState()
    {
        await using var f = new Fixture();
        await f.Initialize();
        var original = (await f.Reserve(f.Contexts[0])).Reservation;
        await f.Tickets.Transaction(sp => sp.GetRequiredService<CreditReservationService>()
            .FixAsync(f.Student, original.ReservationSn!.Value, f.Now.AddMinutes(5)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Tickets.Transaction(sp =>
            sp.GetRequiredService<ICreditReservationRepository>().UpdateAsync(original,
                original.Release(f.Now.AddMinutes(6), "STALE", "Old request."), default)));
        var current = await f.Tickets.Transaction(sp => sp.GetRequiredService<ICreditReservationRepository>()
            .FindByIdAsync(original.ReservationSn!.Value, default));
        Assert.Equal(CreditReservationState.Fixed, current!.State);
    }

    [SqlServerFact]
    public async Task InvalidRawSqlDataIsRejectedWhenReadWithoutCheckConstraints()
    {
        await using var f = new Fixture();
        await f.Initialize();
        var row = (await f.Reserve(f.Contexts[0])).Reservation;
        using (var c = f.Tickets.Open())
            await c.ExecuteAsync("UPDATE dbo.sdt_ticket_credit_reservation SET reserved_credits=2 WHERE reservation_sn=@id",
                new { id = row.ReservationSn });
        await Assert.ThrowsAsync<ArgumentException>(() => f.Tickets.Transaction(sp =>
            sp.GetRequiredService<ICreditReservationRepository>().FindByIdAsync(row.ReservationSn!.Value, default)));
    }

    [SqlServerFact]
    public async Task UniqueIndexRejectsSecondLiveHoldEvenIfApplicationCapacityCheckIsBypassed()
    {
        await using var f = new Fixture();
        await f.Initialize();
        await f.Reserve(f.Contexts[0]);
        var error = await Assert.ThrowsAsync<SqlException>(() => f.Tickets.Transaction(sp =>
            sp.GetRequiredService<ICreditReservationRepository>().InsertAsync(
                CreditReservation.Reserve(f.Contexts[0].Attendance, f.Pass.Sn, f.Tickets.Marker + ":duplicate",
                    f.Now, CreditReservationSource.ClassWorkItem,
                    CreditReservationSource.NumberKey(f.Contexts[0].Item)), default)));
        Assert.Contains(error.Number, new[] { 2601, 2627 });
        Assert.Equal(1, await f.HoldCount());
    }

    [SqlServerFact]
    public async Task ConcurrentDifferentAttendancesCompeteForLastCreditWithoutOverReservation()
    {
        await using var f = new Fixture();
        await f.Initialize();
        var second = await f.AddContext(f.Now.AddHours(2));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Attempt(Context context)
        {
            await start.Task;
            try { return (await f.Reserve(context)).Created; }
            catch (InvalidOperationException e) when (e.Message == "票券可占用堂數不足。") { return false; }
        }
        var a = Attempt(f.Contexts[0]);
        var b = Attempt(second);
        start.SetResult();
        var results = await Task.WhenAll(a, b);
        Assert.Single(results.Where(x => x));
        Assert.Equal(1, await f.HoldCount());
    }

    [SqlServerFact]
    public async Task ConcurrentSameOperationReturnsOneCreatedAndOneReplay()
    {
        await using var f = new Fixture();
        await f.Initialize();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<ReserveCreditResult> Attempt()
        { await start.Task; return await f.Reserve(f.Contexts[0]); }
        var a = Attempt();
        var b = Attempt();
        start.SetResult();
        var results = await Task.WhenAll(a, b);
        Assert.Single(results.Where(x => x.Created));
        Assert.Equal(results[0].Reservation.ReservationSn, results[1].Reservation.ReservationSn);
        Assert.Equal(1, await f.HoldCount());
    }

    [SqlServerFact]
    public async Task ReleasedHoldAllowsNewOperationAndReviewStillReservesCapacity()
    {
        await using var f = new Fixture();
        await f.Initialize();
        var context = f.Contexts[0];
        var first = (await f.Reserve(context)).Reservation;
        await f.Tickets.Transaction(sp => sp.GetRequiredService<CreditReservationService>()
            .ReleaseAsync(f.Student, first.ReservationSn!.Value, f.Now.AddMinutes(1), "EXIT", "Left before cutoff."));
        var returned = await f.Tickets.Transaction(sp => sp.GetRequiredService<CreditReservationService>()
            .ReserveAsync(f.Student, context.Attendance, f.Pass.Sn, f.Tickets.Marker + ":return", f.Now.AddMinutes(2),
                CreditReservationSource.ClassWorkItem, CreditReservationSource.NumberKey(context.Item),
                previousReservationSn: first.ReservationSn));
        await f.Tickets.Transaction(sp => sp.GetRequiredService<CreditReservationService>()
            .RequireReviewAsync(f.Student, returned.Reservation.ReservationSn!.Value,
                f.Now.AddMinutes(3), "UNKNOWN", "Awaiting evidence."));
        var another = await f.AddContext(f.Now.AddHours(2));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Reserve(another));
        Assert.Equal(2, await f.HoldCount());
    }

    [SqlServerFact]
    public async Task CancellingNextClassAfterSettlementKeepsDeadlineAndClosesMonthlyReturn()
    {
        foreach (var personal in new[] { true, false })
        {
            await using var f = new Fixture();
            await f.InitializeAdmission("M_PASS");
            var end = f.Now.AddMinutes(55);
            await f.AddContext(end.AddMinutes(10));
            await f.FixAttendance();
            f.Tickets.Clock.Value = end;
            if (personal)
                Assert.Equal("Completed", (await f.SettlePending(await f.PendingItem(end)))?.State);
            else
                Assert.Equal(1, await f.RunCoordinator());
            await f.ChangeSchedule(end.AddMinutes(10), true, contextIndex: 1);
            using var c = f.Tickets.Open();
            Assert.Equal(end, await c.ExecuteScalarAsync<DateTime>("""
                SELECT scheduled_at FROM dbo.class_processing_job WHERE cls_scdle_arnge_sn=@session AND phase='B';
                """, new { session = f.Contexts[0].Session }));
            var result = await f.Tickets.Transaction(sp => sp.GetRequiredService<IClassAdmissionService>()
                .PrepareEntryAsync(Guid.NewGuid(), f.Student, default));
            Assert.Equal("CLASS_RETURN_CLOSED", result.Code);
            Assert.Equal(("Completed", 1), await f.SettlementAttempts());
        }
    }

    [SqlServerFact]
    public async Task MovingAndCancellingNextSessionRecalculatesUnstartedPreviousSettlement()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        var end = f.Now.AddMinutes(55);
        await f.AddContext(end.AddMinutes(15));
        await f.FixAttendance();
        using var c = f.Tickets.Open();
        Task<DateTime> Deadline() => c.ExecuteScalarAsync<DateTime>("""
            SELECT scheduled_at FROM dbo.class_processing_job
            WHERE cls_scdle_arnge_sn=@session AND phase='B';
            """, new { session = f.Contexts[0].Session });
        Assert.Equal(end.AddMinutes(10), await Deadline());
        await f.ChangeSchedule(end.AddMinutes(10), false, contextIndex: 1);
        Assert.Equal(end, await Deadline());
        await f.ChangeSchedule(end.AddMinutes(10), true, contextIndex: 1);
        Assert.Equal(end.AddMinutes(10), await Deadline());
    }

    [SqlServerFact]
    public async Task ScheduleTimeChangeKeepsPendingAndHoldAndMovesBothJobDeadlines()
    {
        await using var f = new Fixture();
        await f.Initialize(startOffsetMinutes: 5);
        var original = (await f.Reserve(f.Contexts[0])).Reservation;
        var movedStart = f.Now.AddHours(2);
        await f.ChangeSchedule(movedStart, false);
        using var c = f.Tickets.Open();
        Assert.Equal("Pending", await c.ExecuteScalarAsync<string>(
            "SELECT sdt_att_record_status FROM dbo.sdt_att_record WHERE sdt_att_record_sn=@id",
            new { id = f.Contexts[0].Attendance }));
        var after = await f.Tickets.Transaction(sp => sp.GetRequiredService<ICreditReservationRepository>()
            .FindByIdAsync(original.ReservationSn!.Value, default));
        Assert.Equal(original, after);
        var deadlines = (await c.QueryAsync<DateTime>("""
            SELECT scheduled_at FROM dbo.class_processing_job WHERE cls_scdle_arnge_sn=@id ORDER BY phase;
            """, new { id = f.Contexts[0].Session })).ToArray();
        Assert.Equal(new[] { movedStart.AddMinutes(10), movedStart.AddHours(1).AddMinutes(10) }, deadlines);
    }

    [SqlServerFact]
    public async Task CancellingBeforeStartCancelsPendingReleasesHoldAndSkipsUnstartedWork()
    {
        await using var f = new Fixture();
        await f.Initialize(startOffsetMinutes: 5);
        var hold = (await f.Reserve(f.Contexts[0])).Reservation;
        await f.ChangeSchedule(f.Now.AddMinutes(5), true);
        using var c = f.Tickets.Open();
        Assert.Equal("Cancelled", await c.ExecuteScalarAsync<string>(
            "SELECT sdt_att_record_status FROM dbo.sdt_att_record WHERE sdt_att_record_sn=@id",
            new { id = f.Contexts[0].Attendance }));
        var after = await f.Tickets.Transaction(sp => sp.GetRequiredService<ICreditReservationRepository>()
            .FindByIdAsync(hold.ReservationSn!.Value, default));
        Assert.Equal(CreditReservationState.Released, after!.State);
        Assert.Equal("CLASS_CANCELLED", after.ReasonCode);
        Assert.Equal(2, await c.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM dbo.class_processing_job WHERE cls_scdle_arnge_sn=@id AND processing_state='Cancelled';
            """, new { id = f.Contexts[0].Session }));
        Assert.Equal("Skipped", await c.ExecuteScalarAsync<string>(
            "SELECT processing_state FROM dbo.class_processing_item WHERE item_sn=@id", new { id = f.Contexts[0].Item }));
    }

    [SqlServerFact]
    public async Task FailureAfterScheduleSyncRollsBackScheduleHoldAndAttendanceTogether()
    {
        await using var f = new Fixture();
        await f.Initialize(startOffsetMinutes: 5);
        var original = (await f.Reserve(f.Contexts[0])).Reservation;
        await Assert.ThrowsAsync<ForcedRollback>(() => f.ChangeSchedule(f.Now.AddMinutes(5), true, failAfterSync: true));
        using var c = f.Tickets.Open();
        Assert.Equal("Open", await c.ExecuteScalarAsync<string>(
            "SELECT cls_scdle_status FROM dbo.cls_scdle_arnge WHERE cls_scdle_arnge_sn=@id",
            new { id = f.Contexts[0].Session }));
        Assert.Equal("Pending", await c.ExecuteScalarAsync<string>(
            "SELECT sdt_att_record_status FROM dbo.sdt_att_record WHERE sdt_att_record_sn=@id",
            new { id = f.Contexts[0].Attendance }));
        var after = await f.Tickets.Transaction(sp => sp.GetRequiredService<ICreditReservationRepository>()
            .FindByIdAsync(original.ReservationSn!.Value, default));
        Assert.Equal(original, after);
    }

    [SqlServerFact]
    public async Task UnexpectedFixedHoldAbortsCancellationRatherThanFreeingFixedCredit()
    {
        await using var f = new Fixture();
        await f.Initialize(startOffsetMinutes: 5);
        var hold = (await f.Reserve(f.Contexts[0])).Reservation;
        await f.Tickets.Transaction(sp => sp.GetRequiredService<CreditReservationService>()
            .FixAsync(f.Student, hold.ReservationSn!.Value, f.Now.AddMinutes(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.ChangeSchedule(f.Now.AddMinutes(5), true));
        using var c = f.Tickets.Open();
        Assert.Equal("Open", await c.ExecuteScalarAsync<string>(
            "SELECT cls_scdle_status FROM dbo.cls_scdle_arnge WHERE cls_scdle_arnge_sn=@id",
            new { id = f.Contexts[0].Session }));
    }

    private sealed class ForcedRollback : Exception;
    private sealed record Context(int Session, int Attendance, long Job, long Item);

    [SqlServerFact]
    public async Task CrossDayEntryRequiresTodaysManualEvidenceBeforeAttendanceConfirmation()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.AddGateEvent(1, f.Now.Date.AddDays(-1).AddHours(20));
        using var scope = f.Tickets.Provider.CreateScope();
        var corrections = scope.ServiceProvider.GetRequiredService<ManualPresenceCorrectionService>();
        Assert.Equal(CurrentPresenceState.CrossDay, (await corrections.GetCurrentAsync(f.Student, default)).State);

        var correctedAt = f.Now;
        var correction = await corrections.CorrectAsync(Guid.NewGuid(), f.Student,
            "Inside", "現場確認學生今日仍在館內", f.Tickets.Marker, default);
        Assert.Equal("CrossDay", correction.BeforePresence);
        Assert.Equal(f.Contexts[0].Attendance, correction.AttendanceSn);
        Assert.Equal(CurrentPresenceState.Inside, (await corrections.GetCurrentAsync(f.Student, default)).State);
        var hold = Assert.Single(await f.Holds());
        Assert.Equal(CreditReservationSource.ManualPresence, hold.SourceType);
        Assert.Equal(CreditReservationSource.NumberKey(correction.CorrectionSn), hold.SourceKey);

        f.Tickets.Clock.Value = correctedAt.AddMinutes(6);
        Assert.Equal("Completed", (await f.Confirm()).State);
        var attendance = await f.Tickets.Transaction(sp => sp.GetRequiredService<IClassAttendanceRepository>()
            .FindAttendanceAsync(f.Contexts[0].Attendance, default));
        Assert.Equal("CheckIn", attendance!.Status);
        Assert.Equal(correctedAt, attendance.CheckInAt);
        Assert.Equal("Manual", attendance.CheckInEvidenceSource);
        Assert.Equal(correction.CorrectionSn, attendance.CheckInEvidenceSn);
    }

    [SqlServerFact]
    public async Task CrossDayOutsideCorrectionClearsCurrentStateWithoutFabricatingDeviceEvent()
    {
        await using var f = new Fixture();
        await f.InitializeAdmission();
        await f.AddGateEvent(1, f.Now.Date.AddDays(-1).AddHours(20));
        using var scope = f.Tickets.Provider.CreateScope();
        var corrections = scope.ServiceProvider.GetRequiredService<ManualPresenceCorrectionService>();
        var correction = await corrections.CorrectAsync(Guid.NewGuid(), f.Student,
            "Outside", "現場確認學生已不在館內", f.Tickets.Marker, default);
        Assert.Equal("CrossDay", correction.BeforePresence);
        Assert.Equal(CurrentPresenceState.Outside, (await corrections.GetCurrentAsync(f.Student, default)).State);
        using var connection = f.Tickets.Open();
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.device_record WHERE usr_id=@Student AND device_id=@Marker",
            new { f.Student, f.Tickets.Marker }));
    }

    private sealed class ProcessingLogger : ILogger<ClassProcessingCoordinator>
    {
        public List<(Exception? Error, Dictionary<string, object?> Fields)> Events { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> fields)
                lock (Events) Events.Add((exception, fields.ToDictionary()));
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public TicketSqlFixture Tickets { get; } = new();
        public ProcessingLogger ProcessingLogs { get; } = new();
        public DateTime Now => Tickets.Clock.Now();
        public string Student { get; private set; } = "";
        public SqlPassState Pass { get; private set; } = null!;
        public List<Context> Contexts { get; } = [];
        private readonly List<int> sessions = [];
        private readonly List<int> attendances = [];
        private readonly HashSet<string> ownedStudents = [];
        private readonly Dictionary<Guid, string> manualRequests = [];
        private readonly List<(int Session, string User)> dynamicAttendances = [];
        public string? ManualOperator { get; private set; }

        public async Task<GatePassageResult> ExecuteManualGate(ITurnstileCommandClient commands, GateDirection direction, Guid? requestId = null,
            DeviceTestCommandGate? sharedGate = null, string? studentId = null)
        {
            var subject = studentId ?? Student;
            if (!ownedStudents.Contains(subject)) throw new InvalidOperationException("Unknown fixture student.");
            if (ManualOperator is null)
            {
                ManualOperator = await Tickets.AddStudent();
                ownedStudents.Add(ManualOperator);
                using var c = Tickets.Open();
                Assert.Equal(1, await c.ExecuteAsync("""
                    INSERT dbo.user_role (usr_id,bmc_role_id,user_role_is_active,user_role_cdt)
                    SELECT @admin,bmc_role_id,1,@now FROM dbo.bmc_role WHERE bmc_role_code='Admin';
                    """, new { admin = ManualOperator, now = Now }));
            }
            var id = requestId ?? Guid.NewGuid();
            manualRequests.TryAdd(id, subject);
            using var scope = Tickets.Provider.CreateScope();
            var sp = scope.ServiceProvider;
            var identity = new GymAccessEligibilityService(sp.GetRequiredService<IUserRepository>(),
                sp.GetRequiredService<IUserRoleRepository>(), sp.GetRequiredService<IStudentProfileRepository>(),
                sp.GetRequiredService<ICurrentTicketService>(), sp.GetRequiredService<IStudentTicketPassQueryService>(),
                sp.GetRequiredService<IUnitOfWork>(), Tickets.Clock, NullLogger<GymAccessEligibilityService>.Instance);
            var service = new GatePassageService(identity, sp.GetRequiredService<IGateDeviceRepository>(),
                sp.GetRequiredService<IGatePassageRepository>(), sp.GetRequiredService<IStudentProfileRepository>(),
                sp.GetRequiredService<IUnitOfWork>(), Tickets.Clock, commands, new TurnstileSettings(),
                sharedGate ?? new DeviceTestCommandGate(), NullLogger<GatePassageService>.Instance, sp.GetRequiredService<IClassAdmissionService>(),
                Coordinator(sp, false));
            return await service.ExecuteManualAsync(subject, direction, ManualOperator, id, default);
        }

        public async Task Initialize(int startOffsetMinutes = -5, int paidAtOffsetMinutes = 0, string type = "PACK",
            PaymentState paymentState = PaymentState.Paid, DateTime? orderCreatedAt = null,
            DateTime? paidAt = null, int remaining = 1)
        {
            Student = await Tickets.AddStudent();
            ownedStudents.Add(Student);
            var plan = await Tickets.AddPlan(type: type);
            Pass = await Tickets.SeedPass(Student, plan, "Active", Now.Date, Now.Date.AddDays(29),
                remaining: remaining, paidAt: paidAt ?? Now.AddMinutes(paidAtOffsetMinutes),
                orderCreatedAt: orderCreatedAt ?? Now.AddMinutes(paidAtOffsetMinutes), paymentState: paymentState);
            await AddContext(Now.AddMinutes(startOffsetMinutes));
        }

        public async Task InitializeAdmission(string type = "PACK", int startOffsetMinutes = -5,
            PaymentState paymentState = PaymentState.Paid, DateTime? orderCreatedAt = null,
            DateTime? paidAt = null, int remaining = 1, DateTime? at = null)
        {
            // Keep discovery/policy tests away from any existing development schedule.
            Tickets.Clock.Value = at ?? new DateTime(2099, 9, 6, 10, 0, 0, DateTimeKind.Unspecified);
            var settings = Tickets.Provider.GetRequiredService<ClassProcessingSettings>();
            settings.Enabled = true;
            settings.StartDate = Tickets.Clock.Today();
            await Initialize(startOffsetMinutes, -30, type, paymentState, orderCreatedAt, paidAt, remaining);
        }

        public async Task<SqlPassState> SeedExpiredTicketWithQueuedSuccessor(bool previousAttendance)
        {
            if (previousAttendance)
            {
                var previous = await AddContext(Now.AddDays(-1).AddHours(-2));
                await Tickets.Transaction(async sp =>
                {
                    var repo = sp.GetRequiredService<IClassAttendanceRepository>();
                    await repo.LockCalendarAsync(default);
                    var course = (await repo.LockSessionAsync(previous.Session, default))!;
                    await repo.EnsureJobsAsync(course, Now, default);
                    var row = (await repo.FindAttendanceAsync(previous.Attendance, default))!;
                    await repo.UpdateAttendanceAsync(row, row with { Status = "CheckIn", Eligibility = "Eligible", PassId = Pass.Id }, default);
                    return true;
                });
            }
            using var c = Tickets.Open();
            Assert.Equal(1, await c.ExecuteAsync("""
                UPDATE dbo.sdt_ticket_pass SET valid_sdate=@start,valid_edate=@endAt
                WHERE pass_sn=@pass AND owner_id=@Student;
                """, new { start = Now.Date.AddDays(-29), endAt = Now.Date.AddDays(-1), pass = Pass.Sn, Student }));
            var plan = await Tickets.AddPlan();
            return await Tickets.SeedPass(Student, plan, paidAt: Now.AddDays(-1));
        }

        public async Task<GatePassageResult> ExecuteGate()
        {
            using var c = Tickets.Open();
            string phone;
            do { phone = "09" + Random.Shared.Next(100_000_000).ToString("D8", System.Globalization.CultureInfo.InvariantCulture); }
            while (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.users WHERE usr_phone=@phone", new { phone }) != 0);
            Assert.Equal(1, await c.ExecuteAsync("UPDATE dbo.users SET usr_phone=@phone WHERE usr_id=@Student AND usr_name=@Marker",
                new { phone, Student, Tickets.Marker }));
            using var scope = Tickets.Provider.CreateScope();
            var sp = scope.ServiceProvider;
            var identity = new GymAccessEligibilityService(sp.GetRequiredService<IUserRepository>(),
                sp.GetRequiredService<IUserRoleRepository>(), sp.GetRequiredService<IStudentProfileRepository>(),
                sp.GetRequiredService<ICurrentTicketService>(), sp.GetRequiredService<IStudentTicketPassQueryService>(),
                sp.GetRequiredService<IUnitOfWork>(), Tickets.Clock, NullLogger<GymAccessEligibilityService>.Instance);
            var sessionId = Guid.NewGuid();
            // Only a service-level authorization input; no real station/session is created or replaced.
            var device = new GateDeviceAuthorization(new(1, Tickets.Marker, Tickets.Marker, GateDirection.Entry, true, sessionId),
                new(sessionId, 1, "Active", Now, null));
            var service = new GatePassageService(identity, sp.GetRequiredService<IGateDeviceRepository>(),
                sp.GetRequiredService<IGatePassageRepository>(), sp.GetRequiredService<IStudentProfileRepository>(),
                sp.GetRequiredService<IUnitOfWork>(), Tickets.Clock, new NeverDispatch(), new TurnstileSettings(),
                new DeviceTestCommandGate(), NullLogger<GatePassageService>.Instance, sp.GetRequiredService<IClassAdmissionService>());
            return await service.ExecuteAsync(device, Guid.NewGuid(), phone, default);
        }

        public async Task<string> AddBrokenAttendanceCandidate()
        {
            var user = await Tickets.AddStudent();
            ownedStudents.Add(user);
            using var c = Tickets.Open();
            // Deliberately invalid persisted state exercises per-student rollback/error isolation.
            var attendance = await c.ExecuteScalarAsync<int>("""
                INSERT dbo.sdt_att_record (user_id,cls_scdle_arnge_sn,sdt_att_record_status,
                    sdt_att_record_create_dt,sdt_att_record_upd_date)
                OUTPUT inserted.sdt_att_record_sn VALUES (@user,@session,'InvalidTestState',@now,@now);
                """, new { user, session = Contexts[0].Session, now = Now });
            attendances.Add(attendance);
            return user;
        }

        public Task<ClassPreparation> Prepare(Guid request)
            => Tickets.Transaction(sp => sp.GetRequiredService<IClassAdmissionService>()
                .PrepareEntryAsync(request, Student, default));

        public async Task FixAttendance()
        {
            await AddGateEvent(1, Now);
            Tickets.Clock.Value = Now.AddMinutes(6);
            Assert.Equal(1, await RunCoordinator());
        }

        public async Task<DateTime> AdvanceToSettlement(int millisecondsAfter = 0)
        {
            using var c = Tickets.Open();
            var end = await c.ExecuteScalarAsync<DateTime>("SELECT cls_scdle_arnge_et FROM dbo.cls_scdle_arnge WHERE cls_scdle_arnge_sn=@session",
                new { session = Contexts[0].Session });
            Tickets.Clock.Value = end.AddMinutes(10).AddMilliseconds(millisecondsAfter);
            return end;
        }

        public async Task<int> UsageCount()
        {
            using var c = Tickets.Open();
            return await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.sdt_ticket_usage_log WHERE attendance_sn=@attendance",
                new { attendance = Contexts[0].Attendance });
        }

        public async Task<string?> SettlementState()
        {
            using var c = Tickets.Open();
            return await c.ExecuteScalarAsync<string>("""
                SELECT i.processing_state FROM dbo.class_processing_item i INNER JOIN dbo.class_processing_job j ON j.job_sn=i.job_sn
                WHERE j.cls_scdle_arnge_sn=@session AND j.phase='B' AND i.user_id=@Student;
                """, new { session = Contexts[0].Session, Student });
        }

        public async Task<AttendanceConfirmationResult> SettleIn(IServiceProvider sp, string source = "Auto_Settlement")
        {
            var repo = sp.GetRequiredService<IClassAttendanceRepository>();
            await repo.LockCalendarAsync(default);
            var course = (await repo.LockSessionAsync(Contexts[0].Session, default))!;
            // B's work identity is not used as a new debit identity; attendance is the business key.
            return await sp.GetRequiredService<ClassSettlementService>().SettleAsync(course,
                new(0, 0, Student, Contexts[0].Attendance, "Running", 1), default, source);
        }

        public async Task<long> PendingItem(DateTime end)
            => await Tickets.Transaction(sp => sp.GetRequiredService<IClassAttendanceRepository>()
                .GetPriorUnsettledAsync(Student, end.AddMinutes(5), default)) ?? throw new InvalidOperationException();

        public async Task<AttendanceConfirmationResult?> SettlePending(long id, bool loseResponse = false)
        {
            using var scope = Tickets.Provider.CreateScope();
            return await Coordinator(scope.ServiceProvider, false, loseResponse).TrySettlePendingAsync(id, Student, default);
        }

        public async Task<bool> SettleForEntry(long id)
        {
            using var scope = Tickets.Provider.CreateScope();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            return await Coordinator(scope.ServiceProvider, false).SettleForEntryAsync(id, Student, timeout.Token);
        }

        public async Task<int> RunCoordinator(bool failAfterDebit = false, bool failConfirmationCommit = false)
        {
            using var scope = Tickets.Provider.CreateScope();
            return await Coordinator(scope.ServiceProvider, failAfterDebit,
                failConfirmationCommit: failConfirmationCommit).RunOnceAsync(default);
        }

        private ClassProcessingCoordinator Coordinator(IServiceProvider sp, bool failAfterDebit, bool loseResponse = false,
            bool failConfirmationCommit = false)
            => new ClassProcessingCoordinator(sp.GetRequiredService<IClassAttendanceRepository>(),
                sp.GetRequiredService<IClassProcessingRepository>(), sp.GetRequiredService<AttendanceConfirmationService>(),
                failAfterDebit ? new ClassSettlementService(sp.GetRequiredService<IClassAttendanceRepository>(),
                    sp.GetRequiredService<ICreditReservationRepository>(), new FailAfterDebit(sp.GetRequiredService<IClassSettlementRepository>()),
                    sp.GetRequiredService<ITicketPassRepository>(), Tickets.Clock) : sp.GetRequiredService<ClassSettlementService>(),
                loseResponse ? new LostCommitResponse(sp.GetRequiredService<IUnitOfWork>())
                    : failConfirmationCommit ? new FailConfirmationCommit(sp.GetRequiredService<IUnitOfWork>())
                    : sp.GetRequiredService<IUnitOfWork>(),
                Tickets.Clock, sp.GetRequiredService<ClassProcessingSettings>(),
                failAfterDebit || failConfirmationCommit ? new TimeoutPolicy()
                    : sp.GetRequiredService<IClassProcessingErrorPolicy>(), ProcessingLogs);

        public Task<IReadOnlyList<CreditReservation>> Holds()
            => Tickets.Transaction(sp => sp.GetRequiredService<ICreditReservationRepository>()
                .GetByAttendanceAsync(Contexts[0].Attendance, default));

        public async Task<(string State, int Attempts)> SettlementAttempts()
        {
            using var c = Tickets.Open();
            return await c.QuerySingleAsync<(string State, int Attempts)>("""
                SELECT i.processing_state,i.processing_attempts FROM dbo.class_processing_item i
                INNER JOIN dbo.class_processing_job j ON j.job_sn=i.job_sn
                WHERE j.cls_scdle_arnge_sn=@session AND j.phase='B' AND i.user_id=@Student;
                """, new { session = Contexts[0].Session, Student });
        }

        public Task<ClassCompletion> CompleteGate(Guid request, string outcome, bool simulated = false)
            => Tickets.Transaction(async sp =>
            {
                var completion = await sp.GetRequiredService<IClassAdmissionService>().CompleteAsync(request,
                    Student, GateDirection.Entry, outcome, simulated, Now, default);
                Assert.True(await sp.GetRequiredService<IGatePassageRepository>().CompleteAsync(request, outcome,
                    completion.Code ?? "TEST_RESULT", outcome == "Succeeded", simulated,
                    outcome == "Succeeded" && !simulated, Now, null, default));
                return completion;
            });

        public Task<bool> ChangeSchedule(DateTime newStart, bool cancelled, bool failAfterSync = false, int contextIndex = 0)
            => Tickets.Transaction(async sp =>
            {
                var repository = sp.GetRequiredService<IScheduleSessionRepository>();
                var id = Contexts[contextIndex].Session.ToString(System.Globalization.CultureInfo.InvariantCulture);
                await repository.AcquireSessionMutationLockAsync(id, default);
                var old = (await repository.GetByIdAsync(id, default))!;
                old.EnsureEditable(Now.AddMinutes(2));
                var changed = gym_system.Domain.Entities.ScheduleSessions.ScheduleSession.Rehydrate(
                    old.ArrangeSn, old.ArrangeId, DateOnly.FromDateTime(newStart),
                    old.ClassId, old.ClassName, old.ClassLabelColor, old.InstructorId, old.InstructorName,
                    newStart, newStart.AddHours(1), cancelled
                        ? gym_system.Domain.Entities.ScheduleSessions.SessionStatus.Cancel
                        : gym_system.Domain.Entities.ScheduleSessions.SessionStatus.Open,
                    old.Source, old.RuleSn, old.IsFree);
                // Keep all schedule and dependent writes in the same scoped SQL session.
                await repository.UpdateAsync(changed, default);
                await sp.GetRequiredService<IScheduleAttendanceSynchronizer>()
                    .SynchronizeAsync(changed, Now.AddMinutes(2), Tickets.Marker, default);
                if (failAfterSync) throw new ForcedRollback();
                return true;
            });

        public async Task<(int Session, string User, SqlPassState Pass)> AddNextClassAndNewcomer(DateTime start)
        {
            var user = await Tickets.AddStudent();
            ownedStudents.Add(user);
            var plan = await Tickets.AddPlan(type: "PACK");
            var pass = await Tickets.SeedPass(user, plan, "Active", Now.Date, Now.Date.AddDays(29),
                remaining: 1, paidAt: Now.AddMinutes(-30));
            var session = await AddSession(start);
            // Let the real admission flow create Pending. Track only this fixture's own pairs.
            foreach (var sn in sessions)
                foreach (var id in new[] { Student, user })
                    dynamicAttendances.Add((sn, id));
            return (session, user, pass);
        }

        public async Task<int> AddUnmarkedSession(DateTime start)
        {
            var session = await AddSession(start);
            dynamicAttendances.Add((session, Student));
            return session;
        }

        private async Task<int> AddSession(DateTime start)
        {
            using var c = Tickets.Open();
            var session = await c.ExecuteScalarAsync<int>("""
                INSERT dbo.cls_scdle_arnge
                    (cls_scdle_date,class_name,cls_scdle_arnge_instructor_id,instructor_name,
                     cls_scdle_arnge_st,cls_scdle_arnge_et,cls_scdle_status,cls_scdle_arnge_is_free,
                     cls_scdle_source,cls_scdle_arnge_create_dt)
                OUTPUT inserted.cls_scdle_arnge_sn
                VALUES (@day,@Marker,@Student,@Marker,@start,@endAt,'Open',0,'Manual',@now);
                """, new { day = start.Date, Tickets.Marker, Student, start, endAt = start.AddHours(1), now = Now });
            sessions.Add(session);
            return session;
        }

        public async Task<Context> AddContext(DateTime start)
        {
            var session = await AddSession(start);
            using var c = Tickets.Open();
            var attendance = await c.ExecuteScalarAsync<int>("""
                INSERT dbo.sdt_att_record (user_id,cls_scdle_arnge_sn,sdt_att_record_status,
                    sdt_att_record_create_dt,sdt_att_record_upd_date)
                OUTPUT inserted.sdt_att_record_sn VALUES (@Student,@session,'Pending',@now,@now);
                """, new { Student, session, now = Now });
            attendances.Add(attendance);
            var job = await c.ExecuteScalarAsync<long>("""
                INSERT dbo.class_processing_job
                    (cls_scdle_arnge_sn,phase,processing_state,class_start_at,class_end_at,instructor_id,
                     scheduled_at,created_at,updated_at)
                OUTPUT inserted.job_sn
                VALUES (@session,'A','Pending',@start,@endAt,@Student,@scheduled,@now,@now);
                """, new { session, start, endAt = start.AddHours(1), Student, scheduled = start.AddMinutes(10), now = Now });
            var item = await c.ExecuteScalarAsync<long>("""
                INSERT dbo.class_processing_item
                    (job_sn,user_id,attendance_sn,processing_state,created_at,updated_at)
                OUTPUT inserted.item_sn VALUES (@job,@Student,@attendance,'Pending',@now,@now);
                """, new { job, Student, attendance, now = Now });
            var context = new Context(session, attendance, job, item);
            Contexts.Add(context);
            return context;
        }

        public Task<ReserveCreditResult> Reserve(Context context)
            => Tickets.Transaction(sp => ReserveIn(sp, context));
        public async Task<Guid> AddGateEvent(int direction, DateTime response, string outcome = "Succeeded")
        {
            using var c = Tickets.Open();
            var request = Guid.NewGuid();
            await c.ExecuteAsync("""
                INSERT dbo.device_record
                    (usr_id,direction,method,device_id,is_success,device_record_dt,request_id,
                     identity_kind,role_snapshot,operation_kind,outcome,result_code,requested_at,
                     responded_at,affects_presence,is_simulated)
                VALUES (@Student,@direction,N'Phone',@Marker,@succeeded,@response,@request,
                    'Student',N'["Student"]','CustomerGate',@outcome,'TEST_EVENT',@requested,
                    @response,@succeeded,0);
                """, new { Student, direction, Tickets.Marker, response, outcome,
                    request, requested = response.AddSeconds(-1), succeeded = outcome == "Succeeded" });
            return request;
        }
        public Task<AttendanceConfirmationResult> Confirm()
            => Tickets.Transaction(async sp =>
            {
                var context = Contexts[0];
                var repository = sp.GetRequiredService<IClassAttendanceRepository>();
                await repository.LockCalendarAsync(default);
                var course = (await repository.LockSessionAsync(context.Session, default))!;
                return await sp.GetRequiredService<AttendanceConfirmationService>().ConfirmAsync(course,
                    new(context.Item, context.Job, Student, context.Attendance, "Pending", 0), default);
            });
        public Task<ReserveCreditResult> ReserveIn(IServiceProvider sp, Context context)
            => sp.GetRequiredService<CreditReservationService>().ReserveAsync(Student, context.Attendance,
                Pass.Sn, Tickets.Marker + ":" + context.Item, Now.AddTicks(1234),
                CreditReservationSource.ClassWorkItem, CreditReservationSource.NumberKey(context.Item));
        public async Task<int> HoldCount()
        {
            using var c = Tickets.Open();
            return await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.sdt_ticket_credit_reservation WHERE pass_sn=@id", new { id = Pass.Sn });
        }

        public async ValueTask DisposeAsync()
        {
                if (Student != "")
                {
                    using var c = Tickets.Open();
                    using var tx = c.BeginTransaction();
                    if (await c.ExecuteScalarAsync<string>("SELECT usr_name FROM dbo.users WHERE usr_id=@Student", new { Student }, tx) != Tickets.Marker)
                        throw new InvalidOperationException("Reservation cleanup ownership mismatch.");
                    foreach (var owner in ownedStudents)
                        if (await c.ExecuteScalarAsync<string>("SELECT usr_name FROM dbo.users WHERE usr_id=@owner", new { owner }, tx) != Tickets.Marker)
                            throw new InvalidOperationException("Additional test student ownership mismatch.");
                    foreach (var (session, user) in dynamicAttendances)
                    {
                        var ids = await c.QueryAsync<int>("""
                            SELECT sdt_att_record_sn FROM dbo.sdt_att_record
                            WHERE cls_scdle_arnge_sn=@session AND user_id=@user;
                            """, new { session, user }, tx);
                        foreach (var id in ids)
                            if (!attendances.Contains(id)) attendances.Add(id);
                    }
                    foreach (var (request, subject) in manualRequests)
                    {
                        var rows = (await c.QueryAsync<(string User, string Operator, string Kind)>(
                            "SELECT usr_id,operator_id,operation_kind FROM dbo.device_record WHERE request_id=@request", new { request }, tx)).ToArray();
                        if (rows.Any(row => row.User != subject || row.Operator != ManualOperator || row.Kind != "ManualGate"))
                            throw new InvalidOperationException("Manual gate cleanup ownership mismatch.");
                        await c.ExecuteAsync("""
                            DELETE dbo.device_record WHERE request_id=@request AND usr_id=@Student
                                AND operator_id=@admin AND operation_kind='ManualGate';
                            """, new { request, Student = subject, admin = ManualOperator }, tx);
                        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.device_record WHERE request_id=@request", new { request }, tx) != 0)
                            throw new InvalidOperationException("Manual gate test event remains.");
                    }
                    foreach (var attendance in attendances)
                    {
                        var usageOwners = await c.QueryAsync<string?>("""
                            SELECT p.owner_id FROM dbo.sdt_ticket_usage_log u LEFT JOIN dbo.sdt_ticket_pass p ON p.pass_id=u.pass_id
                            WHERE u.attendance_sn=@attendance;
                            """, new { attendance }, tx);
                        if (usageOwners.Any(owner => owner is null || !ownedStudents.Contains(owner)))
                            throw new InvalidOperationException("Usage cleanup ownership mismatch.");
                        foreach (var owner in ownedStudents)
                            await c.ExecuteAsync("""
                                DELETE u FROM dbo.sdt_ticket_usage_log u INNER JOIN dbo.sdt_ticket_pass p ON p.pass_id=u.pass_id
                                WHERE u.attendance_sn=@attendance AND p.owner_id=@owner;
                                """, new { attendance, owner }, tx);
                    }
                    foreach (var owner in ownedStudents)
                        await c.ExecuteAsync("DELETE dbo.device_record WHERE usr_id=@owner AND device_id=@Marker",
                            new { owner, Tickets.Marker }, tx);
                    foreach (var owner in ownedStudents)
                        await c.ExecuteAsync("""
                            DELETE dbo.sdt_presence_correction_log
                            WHERE user_id=@owner AND operator_id=@Marker;
                            """, new { owner, Tickets.Marker }, tx);
                    foreach (var attendance in attendances)
                    {
                        foreach (var owner in ownedStudents)
                            await c.ExecuteAsync("""
                                DELETE r FROM dbo.sdt_ticket_credit_reservation r
                                INNER JOIN dbo.sdt_att_record a ON a.sdt_att_record_sn=r.attendance_sn
                                WHERE r.attendance_sn=@attendance AND a.user_id=@owner;
                                """, new { attendance, owner }, tx);
                    }
                    foreach (var session in sessions)
                    {
                        if (await c.ExecuteScalarAsync<int>("""
                            SELECT COUNT(*) FROM dbo.cls_scdle_arnge
                            WHERE cls_scdle_arnge_sn=@session AND class_name=@Marker
                              AND cls_scdle_arnge_instructor_id=@Student;
                            """, new { session, Student, Tickets.Marker }, tx) != 1)
                            throw new InvalidOperationException("Session cleanup ownership mismatch.");
                        var itemOwners = await c.QueryAsync<string>("""
                            SELECT i.user_id FROM dbo.class_processing_item i
                            INNER JOIN dbo.class_processing_job j ON j.job_sn=i.job_sn
                            WHERE j.cls_scdle_arnge_sn=@session;
                            """, new { session }, tx);
                        if (itemOwners.Any(owner => !ownedStudents.Contains(owner)))
                            throw new InvalidOperationException("Unexpected processing item owner during cleanup.");
                        foreach (var owner in ownedStudents)
                            await c.ExecuteAsync("""
                                DELETE i FROM dbo.class_processing_item i
                                INNER JOIN dbo.class_processing_job j ON j.job_sn=i.job_sn
                                INNER JOIN dbo.cls_scdle_arnge s ON s.cls_scdle_arnge_sn=j.cls_scdle_arnge_sn
                                WHERE j.cls_scdle_arnge_sn=@session AND i.user_id=@owner AND s.class_name=@Marker;
                                """, new { session, owner, Tickets.Marker }, tx);
                        await c.ExecuteAsync("""
                            DELETE j FROM dbo.class_processing_job j
                            INNER JOIN dbo.cls_scdle_arnge s ON s.cls_scdle_arnge_sn=j.cls_scdle_arnge_sn
                            WHERE j.cls_scdle_arnge_sn=@session AND s.class_name=@Marker;
                            """, new { session, Tickets.Marker }, tx);
                    }
                    foreach (var attendance in attendances)
                        foreach (var owner in ownedStudents)
                            await c.ExecuteAsync("DELETE dbo.sdt_att_record WHERE sdt_att_record_sn=@attendance AND user_id=@owner",
                                new { attendance, owner }, tx);
                    foreach (var session in sessions)
                        await c.ExecuteAsync("DELETE dbo.cls_scdle_arnge WHERE cls_scdle_arnge_sn=@session AND class_name=@Marker",
                            new { session, Tickets.Marker }, tx);
                    foreach (var owner in ownedStudents)
                        if (await c.ExecuteScalarAsync<int>("""
                        SELECT (SELECT COUNT(*) FROM dbo.sdt_att_record WHERE user_id=@owner)
                             + (SELECT COUNT(*) FROM dbo.cls_scdle_arnge WHERE class_name=@Marker)
                             + (SELECT COUNT(*) FROM dbo.sdt_ticket_credit_reservation WHERE pass_sn=@pass)
                             + (SELECT COUNT(*) FROM dbo.class_processing_item WHERE user_id=@owner)
                             + (SELECT COUNT(*) FROM dbo.device_record WHERE usr_id=@owner)
                             + (SELECT COUNT(*) FROM dbo.sdt_presence_correction_log
                                WHERE user_id=@owner AND operator_id=@Marker);
                        """, new { owner, Tickets.Marker, pass = Pass?.Sn ?? 0 }, tx) != 0)
                        throw new InvalidOperationException("Reservation test data remains.");
                    foreach (var session in sessions)
                        if (await c.ExecuteScalarAsync<int>(
                            "SELECT COUNT(*) FROM dbo.class_processing_job WHERE cls_scdle_arnge_sn=@session",
                            new { session }, tx) != 0)
                            throw new InvalidOperationException("Reservation processing jobs remain.");
                    tx.Commit();
                }
            // Do not delete parent fixtures if dependent cleanup/verification failed.
            // Keeping their ownership markers allows a later exact, recoverable cleanup.
            await Tickets.DisposeAsync();
        }
    }
}
