using gym_system.Domain.Entities.ScheduleRules;
using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;

namespace gym_system.Application.ScheduleRulesUseCase.Commands.UpdateScheduleRule
{
    public class UpdateScheduleRuleHandler
    {
        private readonly ICourseRepository _courseRepository;
        private readonly IUserRoleRepository _roleRepository;
        private readonly IScheduleRuleRepository _scheduleRuleRepository;
        private readonly IUnitOfWork _unitOfWork;

        public UpdateScheduleRuleHandler(
            ICourseRepository courseRepository,
            IUserRoleRepository roleRepository,
            IScheduleRuleRepository scheduleRuleRepository,
            IUnitOfWork unitOfWork)
        {
            _courseRepository = courseRepository;
            _roleRepository = roleRepository;
            _scheduleRuleRepository = scheduleRuleRepository;
            _unitOfWork = unitOfWork;
        }

        public async Task<ScheduleRuleSaveResult> Handle(UpdateScheduleRuleCommand command, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(command.RuleSn))
            {
                throw new InvalidOperationException("ruleSn 不可為空");
            }

            var existingRule = await _scheduleRuleRepository.GetByIdAsync(command.RuleSn, ct);
            if (existingRule is null)
            {
                return new(false, "模板課程不存在，請重新整理課表。");
            }

            var course = await _courseRepository.GetByIdAsync(command.ClassId, ct);
            if (course is null)
            {
                return new(false, "課程不存在");
            }

            if (!course.IsActive) return new(false, "課程已停用");

            var instructor = await _roleRepository.GetUserRoleAsync(command.InstructorId, UserRoleCode.Instructor, ct);
            if (instructor is null) return new(false, "教師不存在");
            if (!instructor.IsActive)
            {
                return new(false, "教師未啟用");
            }

            var duration = command.Duration > 0 ? command.Duration : course.Duration;
            if (!Enum.IsDefined(command.DayOfWeek) || duration <= 0)
                return new(false, "星期或課程時長無效");
            if (command.StartTime < TimeSpan.Zero || command.StartTime >= TimeSpan.FromDays(1) || command.StartTime + TimeSpan.FromMinutes(duration) >= TimeSpan.FromDays(1))
                return new(false, "課程時間必須在同一天內");

            await _unitOfWork.BeginAsync(ct);
            try
            {

                var updateRule = ScheduleRule.Rehydrate(
                    command.RuleSn,
                    command.ClassId,
                    command.DayOfWeek,
                    command.StartTime,
                    duration,
                    command.StartTime + TimeSpan.FromMinutes(duration),
                    ScheduleRule.ChangeoverMinutes,
                    command.InstructorId,
                    command.IsActive);

                var conflictSchedule = await _scheduleRuleRepository.GetOverlappingSchedulesRuleAsync(
                    updateRule,
                    ct,
                    excludeRuleSn: command.RuleSn);

                if (conflictSchedule is not null)
                {
                    var conflictingCourse = await _courseRepository.GetByIdAsync(conflictSchedule.ClassId, ct);
                    var conflict = ScheduleRuleSaveResult.Conflict(updateRule, conflictSchedule, conflictingCourse?.Name);
                    await _unitOfWork.RollbackAsync(ct);
                    return conflict;
                }

                var result = await _scheduleRuleRepository.UpdateAsync(updateRule, ct);
                if (result)
                {
                    await _unitOfWork.CommitAsync(ct);
                }
                else
                {
                    await _unitOfWork.RollbackAsync(ct);
                }

                return result ? new(true, "儲存成功") : new(false, "未能更新模板課程，可能已被刪除。請重新整理課表。");
            }
            catch
            {
                await _unitOfWork.RollbackAsync(ct);
                throw;
            }
        }
    }
}
