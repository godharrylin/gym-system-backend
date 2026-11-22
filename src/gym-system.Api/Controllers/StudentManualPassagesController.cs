using System.ComponentModel.DataAnnotations;
using gym_system.Application.GymAccessUseCase;
using gym_system.Domain.Entities.Devices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace gym_system.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/v1/students/{studentId}/manual-passages")]
public sealed class StudentManualPassagesController(GatePassageService passages,
    ILogger<StudentManualPassagesController> logger) : ControllerBase
{
    [HttpPost]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Post(string studentId, StudentManualPassageRequest request, CancellationToken ct)
    {
        var operatorId = User.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(operatorId)) return Unauthorized();
        if (string.IsNullOrWhiteSpace(studentId) || studentId.Length > 50 || operatorId.Length > 50
            || request.RequestId == Guid.Empty || request.Direction is not ("Entry" or "Exit"))
            return BadRequest(new { code = "INVALID_MANUAL_PASSAGE", message = "請指定有效學生、操作識別碼及進場／出場方向。" });
        var direction = request.Direction == "Entry" ? GateDirection.Entry : GateDirection.Exit;
        try
        {
            var result = await passages.ExecuteManualAsync(studentId, direction, operatorId, request.RequestId, ct);
            var body = new { result.RequestId, result.Outcome, result.Code, result.Message,
                Direction = result.Direction.ToString(), result.UserId, result.IsSimulated,
                result.Replayed, result.Succeeded, TraceId = HttpContext.TraceIdentifier };
            var status = result.Succeeded ? 200 : result.Outcome == "Unknown" ? 504 : result.Code switch
            {
                "GATE_REQUEST_CONTENT_MISMATCH" or "DEVICE_BUSY" => 409,
                "GYM_USER_NOT_FOUND" => 404,
                "CONTROLLER_REJECTED" => 502,
                _ => 403
            };
            return StatusCode(status, body);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return StatusCode(499, Unconfirmed(request.RequestId));
        }
        catch (Exception error)
        {
            logger.LogError(error, "Manual passage failed. RequestId={RequestId} StudentId={StudentId} OperatorId={OperatorId}",
                request.RequestId, studentId, operatorId);
            // Persistence can fail after a real command. Never claim that the door did not open.
            return StatusCode(500, Unconfirmed(request.RequestId));
        }
    }

    private object Unconfirmed(Guid requestId) => new { requestId, outcome = "Unknown",
        code = "MANUAL_PASSAGE_RESULT_UNCONFIRMED", message = "操作結果未確認，請先確認現場，勿直接重送。",
        traceId = HttpContext.TraceIdentifier };
}

public sealed class StudentManualPassageRequest
{
    public Guid RequestId { get; init; }
    [Required] public string Direction { get; init; } = "";
}
