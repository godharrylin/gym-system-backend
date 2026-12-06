using gym_system.Domain.Entities.ScheduleRules;
using gym_system.Domain.Enums;
using Microsoft.Extensions.Logging;
using gym_system.Domain.Repositories;

namespace gym_system.Application.ScheduleRulesUseCase.Commands.CreateScheduleRule
{
    public class CreateScheduleRuleHandler
    {
        private readonly ICourseRepository _courseRepository;
        private readonly IUserRoleRepository _roleRepository;
        private readonly IScheduleRuleRepository _scheduleRuleRepository;
        private readonly IUnitOfWork _unitOfWork;

        private readonly ILogger<CreateScheduleRuleHandler> _logger;

        public CreateScheduleRuleHandler(ICourseRepository courseRepository, IUserRoleRepository roleRepository,
                            IScheduleRuleRepository scheduleRuleRepository, IUnitOfWork unitOfWork, ILogger<CreateScheduleRuleHandler> logger)
        {
            _courseRepository = courseRepository;
            _roleRepository = roleRepository;
            _scheduleRuleRepository = scheduleRuleRepository;
            _unitOfWork = unitOfWork;
            _logger = logger;
        }
        public async Task<ScheduleRuleSaveResult> Handle(CreateScheduleRuleCommand command ,CancellationToken ct)
        {
            //  1. 確認 command 合法性
            //      1) 檢查class id , instructor 是否存在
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

            var duration = command.Duration;
            if (!Enum.IsDefined(command.DayOfWeek) || duration <= 0)
                return new(false, "星期或課程時長無效");
            if (command.StartTime < TimeSpan.Zero || command.StartTime >= TimeSpan.FromDays(1) || command.StartTime + TimeSpan.FromMinutes(duration) >= TimeSpan.FromDays(1))
                return new(false, "課程時間必須在同一天內");

            await _unitOfWork.BeginAsync(ct);
            try
            {
                //      2) 檢查DayOfWork 是否小於 0，放到Schedule Rule entity 處理
                var newScheduleRule = ScheduleRule.Create(command.ClassId, command.DayOfWeek, command.StartTime, command.Duration, command.InstructorId);

                //      3) 檢查時間是否有和原本的schedule template衝堂
                var conflictSchedule = await _scheduleRuleRepository.GetOverlappingSchedulesRuleAsync(newScheduleRule, ct);
                if (conflictSchedule is not null)
                {
                    var conflictingCourse = await _courseRepository.GetByIdAsync(conflictSchedule.ClassId, ct);
                    var conflict = ScheduleRuleSaveResult.Conflict(newScheduleRule, conflictSchedule, conflictingCourse?.Name);
                    await _unitOfWork.RollbackAsync(ct);
                    return conflict;
                }

                //  2. 新增該筆schedule template
                var result = await _scheduleRuleRepository.AddAsync(newScheduleRule, ct);
                if (result)
                {
                    await _unitOfWork.CommitAsync(ct);   
                }
                else
                {
                    await _unitOfWork.RollbackAsync(ct);
                    _logger.LogError("Weekly schedule insert reported no affected rows for course {ClassId}", command.ClassId);
                }
                return result ? new(true, "新增成功") : new(false, "新增失敗");

            }
            catch
            {
                await _unitOfWork.RollbackAsync(ct);
                throw;
            }
            
        }
    }
}
