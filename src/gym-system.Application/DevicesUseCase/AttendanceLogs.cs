namespace gym_system.Application.DevicesUseCase;

public sealed record AttendanceLogRow(int Id, DateTime? RequestedAt, int Direction, string Name,
    string Phone, string Method, string Outcome,
    [property: System.Text.Json.Serialization.JsonIgnore] string? ResultCode = null)
{
    // Only expose reviewed messages. Device remarks may contain internal diagnostics.
    public string? DenialReason => Outcome != "Denied" ? null : ResultCode switch
    {
        "GYM_USER_NOT_FOUND" => "查無此手機號碼對應的會員資料。",
        "GYM_PHONE_REQUIRED" => "未輸入手機號碼。",
        "GYM_PHONE_INVALID" => "手機號碼格式不正確。",
        "GYM_ACCOUNT_INACTIVE" => "此會員帳號已停用。",
        "GYM_ROLE_NOT_ELIGIBLE" => "此帳號不具備通行資格。",
        "GYM_STUDENT_PROFILE_MISSING" => "學員資料不完整。",
        "GYM_NO_TICKET" => "此會員尚無票券。",
        "GYM_NO_USABLE_TICKET" or "CLASS_NO_USABLE_TICKET" => "目前沒有可用票券。",
        "GYM_TICKET_CANCELLED" => "票券已取消。",
        "GYM_TICKET_DATA_INVALID" => "票券資料異常。",
        "GYM_TICKET_DEPLETED" => "票券剩餘堂數已用完。",
        "GYM_TICKET_EXPIRED" => "票券已過期。",
        "GYM_TICKET_NOT_ACTIVE" => "票券尚未生效。",
        "CLASS_WINDOW_CLOSED" => "目前不在可進場或回場的課程時段。",
        "CLASS_WINDOW_CHANGED" => "課程時段已變更。",
        "CLASS_ALREADY_INSIDE" => "系統顯示學員已在館內。",
        "CLASS_GATE_RESULT_REVIEW" => "先前的進出場結果尚未確認。",
        "CLASS_SESSION_REVIEW" or "CLASS_SCHEDULE_INVALID" => "課程場次資料待確認。",
        "CLASS_SCHEDULE_CONFLICT" => "課程時段衝突。",
        "CLASS_ATTENDANCE_AMBIGUOUS" or "CLASS_ATTENDANCE_REVIEW" or "CLASS_CONFIRMATION_PENDING"
            => "此堂課的出席狀態尚未確認。",
        "CLASS_RETURN_CLOSED" => "此堂課已開始結算，回場已關閉。",
        "CLASS_RETURN_NOT_ELIGIBLE" => "沒有此堂課的有效回場資格。",
        "CLASS_RETURN_REVIEW" => "原出席票券或保留額度異常。",
        "CLASS_IDENTITY_CHANGED" => "學員資格已變更。",
        "CLASS_PROCESSING_NOT_ENABLED" or "CLASS_RESERVATION_NOT_IMPLEMENTED" => "課程進場功能尚未啟用。",
        "CLASS_PREPARATION_REJECTED" => "無法完成課程進場驗證。",
        "PREVIOUS_SETTLEMENT_TIMEOUT" => "等待前一堂課結算逾時。",
        "PREVIOUS_SETTLEMENT_PENDING" or "PREVIOUS_SETTLEMENT_PROCESSING" => "前一堂課尚未完成結算。",
        "PREVIOUS_SETTLEMENT_REVIEW" => "前一堂課的結算結果待確認。",
        "DEVICE_BUSY" => "門機使用中。",
        "DEVICE_AUTHORIZATION_CHANGED" => "門機授權已變更。",
        "REQUEST_CANCELLED" => "此次操作已取消。",
        _ => "無詳細拒絕原因紀錄。"
    };
}

public interface IAttendanceLogQuery
{
    Task<IReadOnlyList<AttendanceLogRow>> ReadAsync(string name, DateTime? beforeTime, int? beforeId, CancellationToken ct);
}

public interface IDeviceTestLog
{
    Task<bool> TryStartAsync(Guid requestId, int direction, string operatorId, bool simulated, CancellationToken ct);
    Task FinishAsync(Guid requestId, string outcome, string code);
}
