using gym_system.Domain.Entities.ScheduleRules;

namespace gym_system.Application.ScheduleRulesUseCase.Commands;

public sealed record ScheduleRuleSaveResult(bool Success, string Message)
{
    public static ScheduleRuleSaveResult Conflict(ScheduleRule candidate, ScheduleRule rule, string? courseName)
    {
        var day = "日一二三四五六"[(int)rule.DayOfWeek];
        var name = $"「{courseName ?? rule.ClassId}」（週{day} {rule.StartTime:hh\\:mm}–{rule.EndTime:hh\\:mm}）";
        var offset = ((int)rule.DayOfWeek - (int)candidate.DayOfWeek + 7) % 7;
        var shift = TimeSpan.FromDays(offset == 6 ? -1 : offset);
        if (candidate.StartTime >= rule.EndTime + shift)
        {
            var earliest = rule.EndTime + TimeSpan.FromMinutes(ScheduleRule.ChangeoverMinutes);
            return new(false, $"{name}結束後需保留 {ScheduleRule.ChangeoverMinutes} 分鐘換場，下一堂最早可排在 {earliest:hh\\:mm}。");
        }
        if (candidate.EndTime <= rule.StartTime + shift)
        {
            var latest = (TimeSpan.FromDays(1) + rule.StartTime - TimeSpan.FromMinutes(ScheduleRule.ChangeoverMinutes));
            return new(false, $"{name}開始前需保留 {ScheduleRule.ChangeoverMinutes} 分鐘換場，本堂最晚須在 {latest:hh\\:mm} 結束。");
        }
        return new(false, $"與{name}衝堂。");
    }
}
