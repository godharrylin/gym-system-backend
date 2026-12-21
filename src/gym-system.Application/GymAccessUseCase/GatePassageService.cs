using System.Text.Json;
using gym_system.Application.DevicesUseCase;
using gym_system.Domain.Entities.Devices;
using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;
using Microsoft.Extensions.Logging;
using gym_system.Application.ClassAttendanceProcessing;

namespace gym_system.Application.GymAccessUseCase;

public sealed record GatePassageResult(
    Guid RequestId, string Outcome, string Code, string Message, GateDirection Direction,
    string? UserId = null, bool IsSimulated = false, bool Replayed = false)
{
    public bool Succeeded => Outcome == "Succeeded";
}

public sealed class GatePassageService(
    IGymAccessEligibilityService eligibility,
    IGateDeviceRepository devices,
    IGatePassageRepository passages,
    IStudentProfileRepository profiles,
    IUnitOfWork unitOfWork,
    IClock clock,
    ITurnstileCommandClient turnstile,
    TurnstileSettings turnstileSettings,
    DeviceTestCommandGate commandGate,
    ILogger<GatePassageService> logger,
    IClassAdmissionService? classes = null, ClassProcessingCoordinator? coordinator = null)
{
    public Task<GatePassageResult> ExecuteAsync(
        GateDeviceAuthorization device, Guid requestId, string? phone, CancellationToken ct)
        => ExecuteCoreAsync(new(device.Station.Direction, device), requestId, phone, ct);

    public Task<GatePassageResult> ExecuteManualAsync(string studentId, GateDirection direction,
        string operatorId, Guid requestId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(studentId) || studentId.Length > 50
            || string.IsNullOrWhiteSpace(operatorId) || operatorId.Length > 50
            || direction is not (GateDirection.Entry or GateDirection.Exit))
            throw new ArgumentException("Invalid manual passage identity or direction.");
        return ExecuteCoreAsync(new(direction, null, studentId.Trim(), operatorId.Trim()), requestId, null, ct);
    }

    private sealed record Operation(GateDirection Direction, GateDeviceAuthorization? Device,
        string? StudentId = null, string? OperatorId = null)
    {
        public bool Manual => OperatorId is not null;
    }

    private async Task<GatePassageResult> ExecuteCoreAsync(Operation operation, Guid requestId,
        string? phone, CancellationToken ct)
    {
        if (requestId == Guid.Empty)
            return RejectWithoutRecord(requestId, operation, "GATE_REQUEST_ID_REQUIRED", "缺少有效的請求識別碼。");

        var prior = await passages.FindByRequestIdAsync(requestId, ct);
        if (prior is not null) return ReplayFor(operation, prior);

        if (!commandGate.TryEnter())
            return RejectWithoutRecord(requestId, operation, "DEVICE_BUSY",
                "三叉機正在處理另一筆進出場，請稍候。");

        var ownsGate = true;
        void ReleaseGate()
        {
            if (!ownsGate) return;
            commandGate.Exit();
            ownsGate = false;
        }
        bool AcquireGate() => ownsGate || (ownsGate = commandGate.TryEnter());
        try
        {
            return await ProcessPassageAsync(operation, requestId, phone, ReleaseGate, AcquireGate, ct);
        }
        finally { if (ownsGate) commandGate.Exit(TimeSpan.FromSeconds(3)); }
    }

    private async Task<GatePassageResult> ProcessPassageAsync(Operation operation, Guid requestId,
        string? phone, Action releaseGate, Func<bool> acquireGate, CancellationToken ct)
    {
        Task<GymAccessEligibilityResult> Identify(CancellationToken token) => operation.Manual
            ? operation.Direction == GateDirection.Entry
                ? eligibility.IdentifyEntryByIdAsync(operation.StudentId!, token)
                : eligibility.CheckExitByIdAsync(operation.StudentId!, token)
            : operation.Direction == GateDirection.Entry
            ? classes is null
                ? eligibility.CheckEntryAsync(phone, token)
                : eligibility.IdentifyEntryAsync(phone, token)
            : eligibility.CheckExitAsync(phone, token);
        var check = await Identify(ct);
        var identity = Identity(check);
        var roles = JsonSerializer.Serialize(check.ActiveRoles.Select(x => x.ToString()));
        ClassPreparation? preparation = null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var studentEntry = coordinator != null && check.RequiresClassAndReservationCheck && operation.Direction == GateDirection.Entry;
        if (studentEntry)
        {
            releaseGate();
            budget.CancelAfter(TimeSpan.FromSeconds(3));
        }
        var prepareToken = budget.Token;
        bool created;
        if (classes is null)
            created = await CreateAsync(operation, requestId, check.UserId, identity, roles, check.EvaluatedAt, ct);
        else
        {
            await unitOfWork.BeginAsync(ct);
            try
            {
                // Calendar coordination precedes Requested insertion: A cannot deadlock on an
                // uncommitted request while its sender waits for the same calendar lock.
                await classes.LockAsync(prepareToken);
                created = await CreateAsync(operation, requestId, check.UserId, identity, roles, clock.Now(), prepareToken);
                if (created && check.RequiresClassAndReservationCheck && operation.Direction == GateDirection.Entry)
                    preparation = acquireGate()
                        ? await classes.PrepareEntryAsync(requestId, check.UserId!, prepareToken)
                        : new(false, "DEVICE_BUSY", "設備使用中，請稍後重新輸入電話。");
                prepareToken.ThrowIfCancellationRequested();
                await unitOfWork.CommitAsync(ct);
            }
            catch (OperationCanceledException) when (studentEntry && !ct.IsCancellationRequested)
            {
                await unitOfWork.RollbackAsync(CancellationToken.None);
                releaseGate();
                created = await CreateAsync(operation, requestId, check.UserId, identity, roles, clock.Now(), ct);
                preparation = new(false, "PREVIOUS_SETTLEMENT_TIMEOUT", "等待逾時，請稍後重新輸入電話。");
            }
            catch (InvalidOperationException error) when (check.RequiresClassAndReservationCheck)
            {
                await unitOfWork.RollbackAsync(CancellationToken.None);
                logger.LogWarning(error, "Student class preparation rejected. RequestId={RequestId}", requestId);
                // Roll back provisional lifecycle/attendance/holds together. Retain a separate denial attempt.
                created = await CreateAsync(operation, requestId, check.UserId, identity, roles, clock.Now(), ct);
                if (!created)
                    return ReplayFor(operation, await passages.FindByRequestIdAsync(requestId, ct)
                        ?? throw new InvalidOperationException("Duplicate gate request was not readable."));
                return await FinishAsync(operation, check, requestId, "Denied", "CLASS_PREPARATION_REJECTED",
                    "課程或額度狀態已變更，請洽工作人員。", false, false, false, clock.Now(), null, ct);
            }
            catch
            {
                await unitOfWork.RollbackAsync(CancellationToken.None);
                throw;
            }
        }
        if (!created)
            return ReplayFor(operation, await passages.FindByRequestIdAsync(requestId, ct)
                ?? throw new InvalidOperationException("Duplicate gate request was not readable after the unique conflict."));

        if (!check.BasicEligibilityPassed)
            return await FinishAsync(operation, check, requestId, "Denied", check.Code, check.Message,
                false, false, false, check.EvaluatedAt, null, ct);

        // Stage 03/04 must establish class-window permission and reserve the student's credit.
        // Never turn stage-01's basic ticket check into door authorization.
        if (operation.Direction == GateDirection.Entry && check.RequiresClassAndReservationCheck && classes is null)
            return await FinishAsync(operation, check, requestId, "Denied", "CLASS_RESERVATION_NOT_IMPLEMENTED",
                "學生進場仍需完成課程時段與額度占用驗證，目前不開門。", false, false, false,
                check.EvaluatedAt, "Awaiting stage 03/04 class/reservation authorization.", ct);

        if (preparation?.SettlementItemSn is long itemSn && coordinator != null)
        {
            releaseGate();
            try
            {
                var settled = await coordinator.SettleForEntryAsync(itemSn, check.UserId!, budget.Token);
                budget.Token.ThrowIfCancellationRequested();
                if (settled)
                {
                    var refreshed = await Identify(budget.Token);
                    budget.Token.ThrowIfCancellationRequested();
                    if (refreshed.UserId != check.UserId || !refreshed.BasicEligibilityPassed || !refreshed.RequiresClassAndReservationCheck)
                        preparation = new(false, "CLASS_IDENTITY_CHANGED", "學生資格已變更，請重新確認。");
                    else
                    {
                        await unitOfWork.BeginAsync(budget.Token);
                        try
                        {
                            await classes!.LockAsync(budget.Token);
                            preparation = acquireGate()
                                ? await classes.ResumeEntryAsync(requestId, check.UserId!, preparation, budget.Token)
                                : new(false, "DEVICE_BUSY", "設備使用中，請稍後重新輸入電話。");
                            budget.Token.ThrowIfCancellationRequested();
                            await unitOfWork.CommitAsync(budget.Token);
                        }
                        catch { await unitOfWork.RollbackAsync(CancellationToken.None); throw; }
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                preparation = new(false, "PREVIOUS_SETTLEMENT_TIMEOUT", "等待前堂結算逾時，請稍後重新輸入電話。");
            }
            catch (OperationCanceledException)
            {
                await FinishAsync(operation, check, requestId, "Denied", "REQUEST_CANCELLED", "本次進場已取消。",
                    false, false, false, clock.Now(), null, CancellationToken.None);
                throw;
            }
            catch (Exception error)
            {
                logger.LogWarning(error, "Settlement or resumed entry failed. RequestId={RequestId}", requestId);
                preparation = new(false, "CLASS_PREPARATION_REJECTED", "前堂結算或進場資格需要確認，請洽工作人員。");
            }
        }
        if (preparation is { Allowed: false })
            return await FinishAsync(operation, check, requestId, "Denied", preparation.Code, preparation.Message,
                false, false, false, clock.Now(), null, ct);

        try
        {
            // Revalidate immediately before dispatch. Never hold a database transaction over the network call.
            if (operation.Device is { } device)
            {
                var currentDevice = await devices.FindAuthorizationAsync(device.Session.Id, ct);
                if (currentDevice?.IsValidAt(clock.Now()) != true)
                    return await FinishAsync(operation, check, requestId, "Denied", "DEVICE_AUTHORIZATION_CHANGED",
                    "裝置授權已失效或被其他裝置取代，目前未送出開門指令。", false, false, false,
                    clock.Now(), null, ct);
            }
            var result = await turnstile.OpenDoorAsync(turnstileSettings.ControllerSN,
                operation.Direction == GateDirection.Entry
                    ? turnstileSettings.EntryDoorNo : turnstileSettings.ExitDoorNo, ct);
            var respondedAt = clock.Now(); // Confirmed business event time is receipt of the vendor success response.
            var affectsPresence = result.Outcome == TurnstileOutcome.Succeeded && !result.IsSimulated;
            return await FinishAsync(operation, check, requestId, result.Outcome.ToString(), result.Code,
                result.Message, result.Succeeded, result.IsSimulated, affectsPresence, respondedAt, null,
                CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            var at = clock.Now();
            await FinishAsync(operation, check, requestId, "Unknown", "REQUEST_CANCELLED_RESULT_UNKNOWN",
                "請求已中止，無法確認開門結果，請勿立即重送。", false, false, false, at,
                "Client/server cancellation after dispatch; result unknown.", CancellationToken.None);
            throw;
        }
    }

    private async Task<GatePassageResult> FinishAsync(
        Operation operation, GymAccessEligibilityResult check, Guid requestId,
        string outcome, string code, string message, bool success, bool simulated,
        bool affectsPresence, DateTime respondedAt, string? remark, CancellationToken ct)
    {
        await unitOfWork.BeginAsync(ct);
        try
        {
            if (classes is not null && code != "PREVIOUS_SETTLEMENT_TIMEOUT")
            {
                await classes.LockAsync(ct);
                if (check.UserId is not null && (operation.Direction == GateDirection.Exit
                    || check.IdentityKind == GymAccessIdentityKind.Student))
                {
                    var completion = await classes.CompleteAsync(requestId, check.UserId,
                        operation.Direction, outcome, simulated, respondedAt, ct);
                    code = completion.Code ?? code;
                    message = completion.Message ?? message;
                }
            }
            if (!await passages.CompleteAsync(requestId, outcome, code, success, simulated,
                    affectsPresence, respondedAt, remark, ct))
                throw new InvalidOperationException("Gate operation no longer has a Requested row to complete.");
            if (affectsPresence && operation.Direction == GateDirection.Entry &&
                check.IdentityKind == GymAccessIdentityKind.Student && check.UserId is not null &&
                !await profiles.UpdateLastVisitAsync(check.UserId, respondedAt, ct))
                throw new InvalidOperationException("Student profile visit timestamp could not be updated.");
            await unitOfWork.CommitAsync(ct);
        }
        catch
        {
            await unitOfWork.RollbackAsync(CancellationToken.None);
            logger.LogCritical("Gate result persistence failed. RequestId={RequestId} VendorOutcome={Outcome}", requestId, outcome);
            throw;
        }
        return new(requestId, outcome, code, message, operation.Direction, check.UserId, simulated);
    }

    private Task<bool> CreateAsync(Operation operation, Guid requestId, string? userId,
        string identity, string roles, DateTime at, CancellationToken ct)
        => operation.Manual
            ? passages.TryCreateManualAsync(requestId, operation.StudentId!, operation.OperatorId!,
                operation.Direction, identity, roles, at, ct)
            : passages.TryCreateAsync(requestId, operation.Device!, userId, identity, roles, at, ct);

    private static GatePassageResult ReplayFor(Operation operation, GatePassageRecord record)
    {
        var matches = operation.Manual
            ? record.OperationKind == "ManualGate" && record.UserId == operation.StudentId
                && record.OperatorId == operation.OperatorId && record.Direction == operation.Direction
            : record.OperationKind == "CustomerGate" && record.StationId == operation.Device!.Station.Id
                && record.DeviceSessionId == operation.Device.Session.Id && record.Direction == operation.Direction;
        return matches ? Replay(record) : RejectWithoutRecord(record.RequestId, operation,
            "GATE_REQUEST_CONTENT_MISMATCH", "相同操作識別碼已用於其他操作，未發送開門指令。");
    }

    private static GatePassageResult Replay(GatePassageRecord record) => record.Outcome switch
    {
        "Succeeded" => new(record.RequestId, record.Outcome, record.ResultCode,
            "此請求已完成；未再次發送開門指令。", record.Direction, record.UserId,
            record.IsSimulated == true, true),
        "Failed" or "Denied" => new(record.RequestId, record.Outcome, record.ResultCode,
            "此請求已處理；未再次發送開門指令。", record.Direction, record.UserId,
            record.IsSimulated == true, true),
        _ => new(record.RequestId, "Unknown", "DUPLICATE_REQUEST_RESULT_UNCONFIRMED",
            "相同請求已存在且結果未確認，請勿重送開門指令。", record.Direction,
            record.UserId, record.IsSimulated == true, true)
    };

    private static string Identity(GymAccessEligibilityResult check)
    {
        if (check.IdentityKind == GymAccessIdentityKind.Staff) return "Staff";
        if (check.IdentityKind == GymAccessIdentityKind.Student) return "Student";
        if (check.ActiveRoles.Any(x => x is UserRoleCode.Admin or UserRoleCode.Staff or UserRoleCode.Instructor)) return "Staff";
        if (check.ActiveRoles.Contains(UserRoleCode.Student)) return "Student";
        return check.IdentityKind.ToString();
    }

    private static GatePassageResult RejectWithoutRecord(Guid id, Operation operation, string code, string message) =>
        new(id, "Denied", code, message, operation.Direction);
}

