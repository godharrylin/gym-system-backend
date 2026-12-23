using System.Text.Json;
using gym_system.Application.DevicesUseCase;
using Xunit;

namespace gym_system.Application.Tests;

public class AttendanceLogTests
{
    [Theory]
    [InlineData("Denied", "GYM_USER_NOT_FOUND", "查無此手機號碼對應的會員資料。")]
    [InlineData("Denied", "CLASS_WINDOW_CLOSED", "目前不在可進場或回場的課程時段。")]
    [InlineData("Denied", "UNMAPPED", "無詳細拒絕原因紀錄。")]
    [InlineData("Denied", null, "無詳細拒絕原因紀錄。")]
    [InlineData("Succeeded", "GYM_USER_NOT_FOUND", null)]
    [InlineData("Failed", "GYM_USER_NOT_FOUND", null)]
    [InlineData("Unknown", null, null)]
    [InlineData("Requested", null, null)]
    public void ExposesOnlyReviewedDenialText(string outcome, string? code, string? expected)
    {
        var row = new AttendanceLogRow(1, null, 1, "未知", "-", "電話輸入", outcome, code);
        var json = JsonSerializer.SerializeToElement(row, JsonSerializerOptions.Web);
        Assert.Equal(expected, json.GetProperty("denialReason").GetString());
        Assert.False(json.TryGetProperty("resultCode", out _));
    }
}
