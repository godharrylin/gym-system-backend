namespace gym_system.Application.DevicesUseCase;

public sealed class SendDeviceTestCommandHandler(
    ITurnstileCommandClient client, TurnstileSettings settings, DeviceTestCommandGate gate)
{
    public async Task<TurnstileCommandResult> Handle(string? direction, CancellationToken ct)
        => await Execute(direction, ct);

    public async Task<TurnstileCommandResult> HandleLogged(string? direction, Guid requestId, string operatorId,
        IDeviceTestLog log, CancellationToken ct)
    {
        if (direction is not ("Entry" or "Exit") || requestId == Guid.Empty)
            throw new DeviceCommandException("INVALID_DEVICE_REQUEST", "測試方向或操作識別碼無效。", 400);
        if (!await log.TryStartAsync(requestId, direction == "Entry" ? 1 : 2, operatorId, settings.Mode == "Mock", ct))
            throw new DeviceCommandException("DEVICE_TEST_DUPLICATE", "此操作已受理，請查閱操作紀錄。", 409);
        TurnstileCommandResult result;
        try
        {
            result = await Execute(direction, ct);
        }
        catch (DeviceCommandException ex)
        {
            await log.FinishAsync(requestId, ex.Code == "DEVICE_TEST_DISABLED" ? "Denied" : "Failed", ex.Code);
            throw;
        }
        catch
        {
            await log.FinishAsync(requestId, "Unknown", "DEVICE_TEST_RESULT_UNKNOWN");
            throw;
        }
        await log.FinishAsync(requestId, result.Outcome.ToString(), result.Code);
        return result;
    }

    private async Task<TurnstileCommandResult> Execute(string? direction, CancellationToken ct)
    {
        var doorNo = direction switch
        {
            "Entry" => settings.EntryDoorNo,
            "Exit" => settings.ExitDoorNo,
            _ => throw new DeviceCommandException("INVALID_DEVICE_DIRECTION", "只接受 Entry 或 Exit 操作方向。", 400)
        };
        if (!settings.DeviceTestEnabled)
            throw new DeviceCommandException("DEVICE_TEST_DISABLED", "Device Test 尚未開放。", 403);
        ct.ThrowIfCancellationRequested();
        if (!gate.TryEnter())
            throw new DeviceCommandException("DEVICE_BUSY", "控制器正在處理另一個測試請求，未發送此次指令。", 409);
        try
        {
            return await client.OpenDoorAsync(settings.ControllerSN, doorNo, ct);
        }
        finally { gate.Exit(); }
    }
}
