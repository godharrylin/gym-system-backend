using gym_system.Application.InstructorsUseCase.Queries;
using gym_system.Application.CoursesUseCase.Queries;
using gym_system.Application.TicketPlansUseCase.Queries;
using gym_system.Application.TicketsUseCase.Queries;
using gym_system.Application.TicketsUseCase.Services;
using gym_system.Domain.Entities.Members;
using gym_system.Domain.Entities.Orders;
using gym_system.Domain.Entities.Tickets;
using gym_system.Domain.Entities.Users;
using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;
using gym_system.Infrastructures.Connections;
using gym_system.Infrastructures.Dapper;
using gym_system.Infrastructures.Queries.Instructors;
using gym_system.Infrastructures.Queries.Courses;
using gym_system.Infrastructures.Queries.TicketPlans;
using gym_system.Infrastructures.Queries.TicketPasses;
using Microsoft.Extensions.DependencyInjection;
using gym_system.Application.ScheduleRulesUseCase.Queries;
using gym_system.Infrastructures.Queries.ScheduleRules;

namespace gym_system.Infrastructures
{
    public static class DependencyInjection
    {
        //  this IServiceCollection services 是擴充方法
        //  Mock　Data
        public static IServiceCollection AddInfrastructureInMemory(this IServiceCollection services)
        {
            services.AddCommonInfrastructure();

            services.AddSingleton<InMemoryStore>();
            services.AddScoped<MemoryTransaction>();
            services.AddScoped<IUnitOfWork, MemoryUnitOfWork>();
            services.AddScoped<IUserRepository, InMemoryUserRepository>();
            services.AddScoped<IUserRoleRepository, InMemoryUserRoleRepository>();
            services.AddScoped<IStudentProfileRepository, InMemoryStudentProfileRepository>();
            services.AddScoped<ITicketPlanRepository, InMemoryTicketPlanRepository>();
            services.AddScoped<IOrderRepository, InMemoryOrderRepository>();
            services.AddScoped<ITicketPassRepository, InMemoryTicketPassRepository>();
            
            services.AddScoped<ISqlConnectionFactory, SqlConnectionFactory>();
            services.AddScoped<ITicketPlanCatalogQueryService, DapperTicketPlanCatalogQueryService>();
            services.AddScoped<IStudentTicketPassQueryService, DapperStudentTicketPassQueryService>();

            return services;
        }

        //  MS SQL
        public static IServiceCollection AddInfrastructureSql(this IServiceCollection services)
        {
            services.AddSingleton(new gym_system.Application.ClassAttendanceProcessing.ClassProcessingSettings());
            services.AddScoped<gym_system.Domain.ClassAttendanceProcessing.IClassProcessingRepository,
                ClassAttendanceProcessing.SqlClassProcessingRepository>();
            services.AddScoped<gym_system.Application.ClassAttendanceProcessing.AttendanceConfirmationService>();
            services.AddScoped<gym_system.Application.ClassAttendanceProcessing.AdjacentSettlementService>();
            services.AddScoped<gym_system.Application.ClassAttendanceProcessing.ClassSettlementService>();
            services.AddScoped<gym_system.Domain.ClassAttendanceProcessing.IClassSettlementRepository,
                ClassAttendanceProcessing.SqlClassSettlementRepository>();
            services.AddScoped<gym_system.Application.ClassAttendanceProcessing.ClassProcessingCoordinator>();
            services.AddSingleton<gym_system.Application.ClassAttendanceProcessing.IClassProcessingErrorPolicy,
                ClassAttendanceProcessing.SqlClassProcessingErrorPolicy>();
            services.AddScoped<ClassAttendanceProcessing.ClassProcessingWorker>();
            services.AddScoped<gym_system.Domain.ClassAttendanceProcessing.IClassAttendanceRepository,
                ClassAttendanceProcessing.SqlClassAttendanceRepository>();
            services.AddScoped<gym_system.Application.ClassAttendanceProcessing.IClassAdmissionService,
                gym_system.Application.ClassAttendanceProcessing.ClassAdmissionService>();
            services.AddScoped<gym_system.Application.ClassAttendanceProcessing.IScheduleAttendanceSynchronizer,
                ClassAttendanceProcessing.SqlScheduleAttendanceSynchronizer>();
            services.AddScoped<gym_system.Domain.ClassAttendanceProcessing.ICreditReservationRepository,
                ClassAttendanceProcessing.SqlCreditReservationRepository>();
            services.AddScoped<gym_system.Application.ClassAttendanceProcessing.CreditReservationService>();
            services.AddScoped<gym_system.Application.ClassAttendanceProcessing.ManualPresenceCorrectionService>();
            services.AddScoped<gym_system.Application.ClassAttendanceProcessing.IManualPresenceCorrectionRepository,
                ClassAttendanceProcessing.SqlManualPresenceCorrectionRepository>();
            services.AddScoped<IGateDeviceRepository, Devices.SqlGateDeviceRepository>();
            services.AddScoped<gym_system.Application.DevicesUseCase.IAttendanceLogQuery, Devices.SqlAttendanceLog>();
            services.AddScoped<gym_system.Application.Dashboard.IDashboardRevenueQuery, Queries.Dashboard.DapperDashboardRevenueQuery>();
            services.AddScoped<gym_system.Application.DevicesUseCase.IDeviceTestLog, Devices.SqlAttendanceLog>();
            services.AddScoped<IGatePassageRepository, Devices.SqlGatePassageRepository>();
            services.AddScoped<gym_system.Application.MembersUseCase.Queries.GetStudentMemberList.IStudentMemberListQueryService,
                gym_system.Infrastructures.Queries.Students.DapperStudentMemberListQueryService>();
            services.AddScoped<gym_system.Application.MembersUseCase.Queries.IStudentAttendanceHistoryQuery,
                gym_system.Infrastructures.Queries.Students.DapperStudentAttendanceHistoryQuery>();
            services.AddScoped<gym_system.Application.ScheduleSessionsUseCase.Queries.ISessionAttendeesQuery,
                Queries.ScheduleSessions.DapperSessionAttendeesQuery>();
            services.AddCommonInfrastructure();
            services.AddScoped<IUnitOfWork, SqlUnitOfWork>();

            services.AddScoped<ISqlConnectionFactory, SqlConnectionFactory>();
            services.AddScoped<ITicketPlanCatalogQueryService, DapperTicketPlanCatalogQueryService>();
            services.AddScoped<IStudentTicketPassQueryService, DapperStudentTicketPassQueryService>();
            services.AddScoped<IStudentProfileRepository, SqlStudentProfileRepository>();
            services.AddScoped<ITicketPlanRepository, SqlTicketPlanRepository>();
            services.AddScoped<IOrderRepository, SqlOrderRepository>();
            services.AddScoped<ITicketPassRepository, SqlTicketPassRepository>();

            return services;
        }

        //  Common Need
        private static IServiceCollection AddCommonInfrastructure(this IServiceCollection services)
        {
            services.AddScoped<ICurrentTicketService, CurrentTicketService>();
            services.AddScoped<IClock, TaipeiClock>();
            services.AddScoped<IUserRepository, SqlUserRepository>();
            services.AddScoped<IUserRoleRepository, SqlUserRoleRepository>();
            services.AddScoped<ICourseRepository, SqlCourseRepository>();
            services.AddScoped<IInstructorQueryService, DapperGetInstructorsQueryService>();
            services.AddScoped<IInstructorHistoryQuery, DapperInstructorHistoryQuery>();
            services.AddScoped<ISqlSession, SqlSession>();
            services.AddScoped<IScheduleRuleRepository, SqlScheduleRuleRepository>();
            services.AddScoped<IScheduleSessionRepository, SqlScheduleSessionRepository>();
            services.AddScoped<IScheduleSessionLogRepository, SqlScheduleSessionLogRepository>();
            DapperConfig.Register();
            services.AddScoped<ICourseCatalogQueryService, DapperCourseCatalogQueryService>();
            services.AddScoped<IScheduleRulesQueryService, DapperGetScheduleRulesQueryService>();
            services.AddScoped<IStudentTicketPurchaseHistoryQueryService, DapperStudentTicketPurchaseHistoryQueryService>();
            return services;
        }
    }

    internal sealed class InMemoryStore
    {
        public System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> OwnerLocks { get; } = new();
        public List<StudentProfile> Profiles { get; } = [];
        public List<User> Users { get; } = [];
        public List<UserRole> UserRoles { get; } = [];
        public List<Order> Orders { get; } = [];
        public List<TicketPass> Passes { get; } = [];
        public List<TicketPlanKind> TicketPlans { get; } =
        [
            new TicketPlanKind
            {
                Id = "SINGLE",
                Name = "Single",
                FamilyCode = "SINGLE",
                Type = TicketPlanType.Pack,
                Price = 250,
                DefaultCredit = 1,
                DefaultExpireDays = null,
                IsActive = true
            },
            new TicketPlanKind
            {
                Id = "T_002",
                Name = "Pack 10",
                FamilyCode = "PACK_10",
                Type = TicketPlanType.Pack,
                Price = 2300,
                DefaultCredit = 10,
                DefaultExpireDays = 90,
                IsActive = true
            },
            new TicketPlanKind
            {
                Id = "T_003",
                Name = "Monthly",
                FamilyCode = "MONTHLY",
                Type = TicketPlanType.MPass,
                Price = 1960,
                DefaultCredit = 999,
                DefaultExpireDays = 30,
                IsActive = true
            }
        ];
    }

    internal sealed class InMemoryUserRepository : IUserRepository
    {
        private readonly InMemoryStore _store;

        public InMemoryUserRepository(InMemoryStore store)
        {
            _store = store;
        }

        public Task<IReadOnlyList<string>> GetExistingPhonesAsync(IReadOnlyList<string> phones, CancellationToken ct)
        {
            IReadOnlyList<string> result = _store.Users
                .Where(user => phones.Contains(user.Phone, StringComparer.Ordinal))
                .Select(user => user.Phone)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            return Task.FromResult(result);
        }

        public Task<string> AddAsync(User user, CancellationToken ct)
        {
            var userId = $"U{_store.Users.Count + 1:0000000000}";
            _store.Users.Add(User.Rehydrate(
                userId,
                user.Name,
                user.Phone,
                user.Password,
                user.IsActive));
            return Task.FromResult(userId);
        }

        public Task<User?> FindUserByIdAsync(string userId, CancellationToken ct)
        {
            return Task.FromResult(_store.Users.FirstOrDefault(user => user.Id == userId));
        }

        public Task<User?> FindUserByPhoneAsync(string phone, CancellationToken ct)
        {
            return Task.FromResult(_store.Users.FirstOrDefault(user => user.Phone == phone));
        }

        public Task<bool> ExistsPhoneForOtherUserAsync(string userId, string phone, CancellationToken ct)
        {
            return Task.FromResult(_store.Users.Any(user => user.Id != userId && user.Phone == phone));
        }

        public Task<bool> UpdateBasicProfileAsync(string userId, string name, string phone, CancellationToken ct)
        {
            var index = _store.Users.FindIndex(user => user.Id == userId);
            if (index < 0)
            {
                return Task.FromResult(false);
            }

            var current = _store.Users[index];
            _store.Users[index] = User.Rehydrate(
                current.Id,
                string.IsNullOrWhiteSpace(name) ? current.Name : name,
                string.IsNullOrWhiteSpace(phone) ? current.Phone : phone,
                current.Password,
                current.IsActive);
            return Task.FromResult(true);
        }
    }

    internal sealed class InMemoryUserRoleRepository : IUserRoleRepository
    {
        private readonly InMemoryStore _store;

        public InMemoryUserRoleRepository(InMemoryStore store)
        {
            _store = store;
        }

        public Task<UserRole?> GetUserRoleAsync(string userId, UserRoleCode roleType, CancellationToken ct)
        {
            return Task.FromResult(_store.UserRoles.FirstOrDefault(
                role => role.UserId == userId && role.RoleCode == roleType));
        }

        public Task<IReadOnlyList<UserRole>> GetActiveRolesAsync(string userId, CancellationToken ct)
        {
            IReadOnlyList<UserRole> result = _store.UserRoles
                .Where(role => role.UserId == userId && role.IsActive)
                .ToList();
            return Task.FromResult(result);
        }

        public Task<bool> AddRoleAsync(UserRole userRole, CancellationToken ct)
        {
            var exists = _store.UserRoles.Any(role =>
                role.UserId == userRole.UserId && role.RoleCode == userRole.RoleCode);
            if (!exists)
            {
                _store.UserRoles.Add(userRole);
            }

            return Task.FromResult(true);
        }

        public Task<bool> ReactivateRoleAsync(string userId, UserRoleCode roleType, CancellationToken ct)
        {
            return SetRoleActiveAsync(userId, roleType, true, ct);
        }

        public Task<bool> SetRoleActiveAsync(
            string userId,
            UserRoleCode roleType,
            bool isActive,
            CancellationToken ct)
        {
            var index = _store.UserRoles.FindIndex(role =>
                role.UserId == userId && role.RoleCode == roleType);
            if (index < 0)
            {
                return Task.FromResult(false);
            }

            var current = _store.UserRoles[index];
            _store.UserRoles[index] = UserRole.Assign(
                current.UserId,
                current.RoleCode,
                current.AssignedAt,
                isActive);
            return Task.FromResult(true);
        }
    }

    internal sealed class InMemoryStudentProfileRepository : IStudentProfileRepository
    {
        private readonly InMemoryStore _store;

        private readonly MemoryTransaction _transaction;

        public InMemoryStudentProfileRepository(InMemoryStore store, MemoryTransaction transaction)
        {
            _transaction = transaction;
            _store = store;
        }

        public Task AddAsync(StudentProfile profile, CancellationToken ct)
        {
            _store.Profiles.Add(profile);
            return Task.CompletedTask;
        }

        public Task AddRangeAsync(IReadOnlyList<StudentProfile> profiles, CancellationToken ct)
        {
            _store.Profiles.AddRange(profiles);
            return Task.CompletedTask;
        }

        public Task<StudentProfile?> FindByUserIdAsync(string userId, CancellationToken ct)
        {
            var profile = _store.Profiles.FirstOrDefault(x => x.UserId == userId);
            if (_transaction.PendingProfile is { } pending && pending.UserId == userId)
                return Task.FromResult<StudentProfile?>(pending);
            return Task.FromResult(profile);
        }

        public Task<bool> UpdateLastVisitAsync(string userId, DateTime lastVisitAt, CancellationToken ct)
        {
            var profile = _store.Profiles.FirstOrDefault(x => x.UserId == userId);
            if (profile is null)
            {
                return Task.FromResult(false);
            }

            profile.RecordVisit(lastVisitAt);
            return Task.FromResult(true);
        }

        public Task<bool> UpdateCurrentTicketAsync(string userId, CurrentTicketSnapshot snapshot, CancellationToken ct)
        {
            var profile = _store.Profiles.FirstOrDefault(x => x.UserId == userId);
            if (profile is null)
            {
                return Task.FromResult(false);
            }

            profile.UpdateCurrentTicket(snapshot);
            return Task.FromResult(true);
        }
        public Task<bool> ClearCurrentTicketAsync(string userId, DateTime updatedAt, CancellationToken ct)
        {
            var profile = _store.Profiles.FirstOrDefault(x => x.UserId == userId);
            if (profile is null)
            {
                return Task.FromResult(false);
            }

            profile.ClearCurrentTicket();
            return Task.FromResult(true);
        }
    }

    internal sealed class InMemoryTicketPlanRepository : ITicketPlanRepository
    {
        private readonly InMemoryStore _store;

        public InMemoryTicketPlanRepository(InMemoryStore store)
        {
            _store = store;
        }

        public Task<TicketPlanKind?> GetActiveByIdAsync(string ticketPlanKindId, CancellationToken ct)
        {
            var plan = _store.TicketPlans.FirstOrDefault(x => x.Id == ticketPlanKindId && x.IsActive);
            return Task.FromResult(plan);
        }
    }

    internal sealed class InMemoryOrderRepository : IOrderRepository
    {
        private readonly InMemoryStore _store;

        private readonly MemoryTransaction _transaction;

        public InMemoryOrderRepository(InMemoryStore store, MemoryTransaction transaction)
        {
            _transaction = transaction;
            _store = store;
        }

        public Task<OrderPersistenceResult> AddAsync(Order order, CancellationToken ct)
        {
            _store.Orders.Add(order);
            var orderSn = _store.Orders.Count;
            return Task.FromResult(new OrderPersistenceResult
            {
                OrderSn = orderSn,
                OrderId = order.Id,
                Items = order.Items.Select((item, index) => new OrderItemPersistenceResult
                {
                    ClientItemId = item.Id,
                    OrderItemSn = index + 1,
                    OrderItemId = item.Id
                }).ToList()
            });
        }

        private int FindIndex(string orderId) =>
            _store.Orders.FindIndex(o => o.Id.Equals(orderId, StringComparison.OrdinalIgnoreCase));

        public Task<OrderBuyer?> FindBuyerAsync(string orderId, CancellationToken ct)
        {
            var index = FindIndex(orderId);
            return Task.FromResult(index < 0 ? null : new OrderBuyer(_store.Orders[index].BuyerId));
        }

        public Task<OrderHeader?> LockOrderAsync(string orderId, CancellationToken ct)
        {
            var index = FindIndex(orderId);
            if (index < 0) return Task.FromResult<OrderHeader?>(null);
            var o = _store.Orders[index];
            return Task.FromResult<OrderHeader?>(new(index + 1, o.Id, o.BuyerId, o.PaymentState.ToString(), o.ActualAmount));
        }

        public Task<IReadOnlyList<OrderLine>> LockItemsAsync(int orderSn, CancellationToken ct)
        {
            var order = _store.Orders[orderSn - 1];
            return Task.FromResult<IReadOnlyList<OrderLine>>(order.Items.Select((i, index) =>
                new OrderLine(i.OrderId == order.Id ? orderSn : 0, index + 1, i.Type.ToString(),
                    i.PaymentState.ToString(), i.PaidAt, i.Quantity, i.UnitPrice, i.TotalAmount, i.ActualAmount)).ToList());
        }

        public Task<IReadOnlyList<OrderPass>> ReadPassesAsync(int orderSn, CancellationToken ct)
        {
            var order = _store.Orders[orderSn - 1];
            var keys = order.Items.Select((item, index) => (item.Id, Sn: index + 1)).ToDictionary(x => x.Id, x => x.Sn);
            return Task.FromResult<IReadOnlyList<OrderPass>>(_store.Passes
                .Where(p => p.OrderId == order.Id)
                .Select(p => new OrderPass(orderSn, keys.GetValueOrDefault(p.OrderItemId), p.OwnerId)).ToList());
        }

        public Task MarkPaidAsync(LockedOrder order, DateTime paidAt, string operatorId, CancellationToken ct)
        {
            var target = _store.Orders[order.Header.OrderSn - 1];
            var profile = _store.Profiles.FirstOrDefault(p => p.UserId == target.BuyerId)
                ?? throw new InvalidOperationException("學生沒有 Profile");
            var current = profile.CurrentTicket;
            if (current != null && _store.Passes.Any(p => p.Id == current.TicketId &&
                p.OwnerId == target.BuyerId && p.OrderId == target.Id && target.Items.Any(i => i.Id == p.OrderItemId)))
            {
                var updated = new CurrentTicketSnapshot
                {
                    TicketId = current.TicketId, PlanCode = current.PlanCode, TicketStartDate = current.TicketStartDate,
                    TicketType = current.TicketType, TicketValidState = current.TicketValidState,
                    TicketRemainCount = current.TicketRemainCount, TicketExpireDate = current.TicketExpireDate,
                    UpdatedAt = current.UpdatedAt, TicketPaymentState = "Paid"
                };
                _transaction.PendingProfile = StudentProfile.Rehydrate(profile.UserId, profile.LastVisitAt, updated);
            }

            // Publish only after the commit hook succeeds, while the owner lock is still held.
            _transaction.Publish = () =>
            {
                if (target.PaymentState != OrderOverallPaymentState.UnPaid || target.Items.Count != order.Items.Count ||
                    target.Items.Any(i => i.PaymentState != OrderItemPaymentState.UnPaid || i.PaidAt != null))
                    throw new InvalidOperationException("訂單或明細付款狀態已變更");
                target.MarkPaid(paidAt, operatorId);
                foreach (var item in target.Items) item.MarkPaid(paidAt, operatorId);
                if (_transaction.PendingProfile?.CurrentTicket is { } snapshot)
                    profile.UpdateCurrentTicket(snapshot);
            };
            return Task.CompletedTask;
        }
    }

    internal sealed class InMemoryTicketPassRepository : ITicketPassRepository
    {
        private readonly InMemoryStore _store;

        private readonly MemoryTransaction _transaction;

        public InMemoryTicketPassRepository(InMemoryStore store, MemoryTransaction transaction)
        {
            _transaction = transaction;
            _store = store;
        }

        public Task<IReadOnlyList<TicketPassPersistenceResult>> AddRangeAsync(
            IReadOnlyList<TicketPass> passes,
            OrderPersistenceResult orderPersistence,
            CancellationToken ct)
        {
            var firstPassSn = _store.Passes.Count + 1;
            _store.Passes.AddRange(passes);
            IReadOnlyList<TicketPassPersistenceResult> result = passes.Select((pass, index) => new TicketPassPersistenceResult
            {
                ClientPassId = pass.Id,
                OwnerId = pass.OwnerId,
                PassSn = firstPassSn + index,
                PassId = pass.Id
            }).ToList();
            return Task.FromResult(result);
        }

        public Task<RenewalSourcePass?> FindLatestRenewalSourceAsync(
            string ownerId,
            string familyCode,
            bool acquireLock,
            CancellationToken ct)
        {
            var candidates = GetOwnerPasses(ownerId)
                .Where(x => x.Pass.ValidStatus is TicketValidStatus.Active
                        or TicketValidStatus.Expire
                        or TicketValidStatus.Depleted
                    && x.Pass.ValidStartDate is not null
                    && !string.IsNullOrWhiteSpace(x.Pass.Plan.FamilyCode)
                    && x.Pass.Plan.FamilyCode.Equals(familyCode, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(x => x.Pass.ValidStartDate)
                .ThenByDescending(x => x.PassSn)
                .ToList();
            var candidate = candidates.FirstOrDefault();
            if (candidate is null)
            {
                return Task.FromResult<RenewalSourcePass?>(null);
            }

            var children = _store.Passes
                .Where(x => x.RenewedFromPassSn == candidate.PassSn)
                .ToList();
            var cancelledChildren = children
                .Where(x => x.ValidStatus == TicketValidStatus.Cancelled)
                .ToList();
            return Task.FromResult<RenewalSourcePass?>(new RenewalSourcePass
            {
                PassSn = candidate.PassSn,
                FamilyCode = candidate.Pass.Plan.FamilyCode!,
                ValidStatus = candidate.Pass.ValidStatus,
                ValidStartDate = candidate.Pass.ValidStartDate,
                ValidEndDate = candidate.Pass.ValidEndDate,
                EndedAt = candidate.Pass.EndedAt,
                EndReason = candidate.Pass.EndReason,
                HasNonCancelledRenewal = children.Any(x => x.ValidStatus != TicketValidStatus.Cancelled),
                HasCancelledRenewal = cancelledChildren.Count > 0,
                LastCancelledRenewalAt = cancelledChildren.Max(x => x.EndedAt)
            });
        }

        public Task<bool> HasQueuedPassAsync(string ownerId, CancellationToken ct)
        {
            return Task.FromResult(GetOwnerPasses(ownerId).Any(x =>
                x.Pass.ValidStatus == TicketValidStatus.UnActive && !IsSingle(x.Pass)));
        }

        public Task LockOwnerAsync(string ownerId, CancellationToken ct) =>
            _transaction.LockOwnerAsync(ownerId, ct);

        public Task<CancelledTicketPassResult?> CancelQueuedRenewalAsync(
            string passId,
            DateTime cancelledAt,
            string operatorId,
            CancellationToken ct)
        {
            var item = _store.Passes
                .Select((pass, index) => new { Pass = pass, PassSn = index + 1 })
                .FirstOrDefault(x => x.Pass.Id.Equals(passId, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                return Task.FromResult<CancelledTicketPassResult?>(null);
            }

            item.Pass.Cancel(cancelledAt);
            return Task.FromResult<CancelledTicketPassResult?>(new CancelledTicketPassResult
            {
                PassId = item.Pass.Id,
                OwnerId = item.Pass.OwnerId,
                SourcePassSn = item.Pass.RenewedFromPassSn!.Value
            });
        }
        public Task<CurrentTicketSnapshot?> ReconcileCurrentAsync(
            string ownerId,
            DateOnly today,
            DateTime updatedAt,
            string operatorId,
            CancellationToken ct)
        {
            var ownerPasses = GetOwnerPasses(ownerId).Where(x => x.OrderCreatedAt <= updatedAt).ToList();
            var active = ownerPasses
                .Where(x => x.Pass.ValidStatus == TicketValidStatus.Active)
                .ToList();
            if (active.Count > 1)
            {
                throw new InvalidOperationException($"學生 {ownerId} 同時存在多張 Active 票券");
            }

            int? justEndedPassSn = null;
            if (active.Count == 1)
            {
                var current = active[0];
                current.Pass.RefreshStatus(today);
                if (current.Pass.ValidStatus != TicketValidStatus.Active)
                {
                    justEndedPassSn = current.PassSn;
                    active.Clear();
                }
            }

            if (active.Count == 1 && IsSingle(active[0].Pass))
            {
                var nextNonSingle = FindNextActivatable(
                    ownerPasses,
                    today,
                    justEndedPassSn,
                    includeSingle: false);
                if (nextNonSingle is not null)
                {
                    active[0].Pass.YieldSingleToQueue();
                    nextNonSingle.Pass.Activate(nextNonSingle.ActivationDate);
                    nextNonSingle.Pass.RefreshStatus(today);
                    active = ownerPasses
                        .Where(x => x.Pass.ValidStatus == TicketValidStatus.Active)
                        .ToList();
                }
            }

            if (active.Count == 0 && justEndedPassSn is null)
            {
                var projectedId = _store.Profiles.FirstOrDefault(x => x.UserId == ownerId)?.CurrentTicket?.TicketId;
                justEndedPassSn = ownerPasses.FirstOrDefault(x => x.Pass.Id == projectedId
                    && x.Pass.ValidStatus == TicketValidStatus.Depleted)?.PassSn;
            }

            while (active.Count == 0)
            {
                var next = FindNextActivatable(
                    ownerPasses,
                    today,
                    justEndedPassSn,
                    includeSingle: true);
                if (next is not null)
                {
                    next.Pass.Activate(next.ActivationDate);
                    next.Pass.RefreshStatus(today);
                    if (next.Pass.ValidStatus != TicketValidStatus.Active)
                    {
                        continue;
                    }
                }

                active = ownerPasses
                    .Where(x => x.Pass.ValidStatus == TicketValidStatus.Active)
                    .ToList();
                break;
            }

            return Task.FromResult(active.SingleOrDefault()?.ToSnapshot(updatedAt));
        }

        private IEnumerable<InMemoryPassItem> GetOwnerPasses(string ownerId)
        {
            var orders = _store.Orders.ToDictionary(o => o.Id, StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < _store.Passes.Count; index++)
            {
                var pass = _store.Passes[index];
                if (!pass.OwnerId.Equals(ownerId, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Standalone test passes have no backing order.
                if (!orders.TryGetValue(pass.OrderId, out var order))
                {
                    if (pass.PaymentState is PaymentState.Paid or PaymentState.UnPaid)
                        yield return new(pass, index + 1, pass.IssuedAt, pass.PaymentState);
                    continue;
                }

                var item = order.Items.FirstOrDefault(i =>
                    i.Id.Equals(pass.OrderItemId, StringComparison.OrdinalIgnoreCase));
                var payment = (order.PaymentState, item?.PaymentState) switch
                {
                    (OrderOverallPaymentState.Paid, OrderItemPaymentState.Paid) => PaymentState.Paid,
                    (OrderOverallPaymentState.UnPaid, OrderItemPaymentState.UnPaid) => PaymentState.UnPaid,
                    _ => (PaymentState?)null
                };
                if (payment.HasValue)
                    yield return new(pass, index + 1, order.BuyAt, payment.Value);
            }
        }

        private ActivatableInMemoryPass? FindNextActivatable(
            IReadOnlyList<InMemoryPassItem> ownerPasses,
            DateOnly today,
            int? justEndedPassSn,
            bool includeSingle)
        {
            foreach (var item in ownerPasses
                .Where(x => x.Pass.ValidStatus == TicketValidStatus.UnActive)
                .Where(x => includeSingle || !IsSingle(x.Pass))
                .OrderBy(x => IsSingle(x.Pass) ? 1 : 0)
                .ThenBy(x =>
                {
                    if (justEndedPassSn is not null && x.Pass.RenewedFromPassSn == justEndedPassSn)
                    {
                        return 0;
                    }

                    return x.Pass.RenewedFromPassSn is null ? 2 : 1;
                })
                .ThenBy(x => x.OrderCreatedAt)
                .ThenBy(x => x.PassSn))
            {
                var activationDate = today;
                if (item.Pass.RenewedFromPassSn is int sourcePassSn)
                {
                    var sourceIndex = sourcePassSn - 1;
                    if (sourceIndex < 0 || sourceIndex >= _store.Passes.Count)
                    {
                        continue;
                    }

                    var source = _store.Passes[sourceIndex];
                    if (source.ValidStatus is not TicketValidStatus.Expire
                        and not TicketValidStatus.Depleted)
                    {
                        continue;
                    }

                    var sourceEndDate = source.EndReason == TicketEndReason.Depleted
                        ? source.EndedAt is null
                            ? throw new InvalidOperationException("續約來源缺少實際用完時間")
                            : DateOnly.FromDateTime(source.EndedAt.Value)
                        : source.ValidEndDate
                            ?? throw new InvalidOperationException("續約來源缺少到期日");
                    activationDate = TicketActivationSchedule.GetRenewalStartDate(
                        sourceEndDate,
                        DateOnly.FromDateTime(item.OrderCreatedAt),
                        source.EndReason == TicketEndReason.Depleted
                            ? TicketEndReason.Depleted : TicketEndReason.Expire);
                    if (activationDate > today)
                    {
                        continue;
                    }
                }

                // Expired renewal candidates must not make an active SINGLE yield.
                // Like SQL, end the candidate and reconsider its successor first.
                if (!IsSingle(item.Pass))
                {
                    var days = item.Pass.Plan.DefaultExpireDays
                        ?? throw new InvalidOperationException("非單次票方案缺少有效天數");
                    if (TicketActivationSchedule.GetEndDate(activationDate, days) < today)
                    {
                        item.Pass.Activate(activationDate);
                        item.Pass.RefreshStatus(today);
                        return FindNextActivatable(ownerPasses, today, item.PassSn, includeSingle);
                    }
                }

                return new ActivatableInMemoryPass(item.Pass, activationDate);
            }

            return null;
        }

        private static bool IsSingle(TicketPass pass) =>
            pass.Plan.Id.Equals("SINGLE", StringComparison.OrdinalIgnoreCase);

        private sealed record ActivatableInMemoryPass(TicketPass Pass, DateOnly ActivationDate);

        private sealed record InMemoryPassItem(TicketPass Pass, int PassSn, DateTime OrderCreatedAt, PaymentState Payment)
        {
            public CurrentTicketSnapshot ToSnapshot(DateTime updatedAt)
            {
                // The pass retains its issuance state. The order item reflects later payments.
                var snapshot = Pass.ToSnapshot(updatedAt);
                if (Payment == Pass.PaymentState)
                    return snapshot;

                return new CurrentTicketSnapshot
                {
                    TicketId = snapshot.TicketId,
                    PlanCode = snapshot.PlanCode,
                    TicketStartDate = snapshot.TicketStartDate,
                    TicketType = snapshot.TicketType,
                    TicketValidState = snapshot.TicketValidState,
                    TicketPaymentState = Payment.ToString(),
                    TicketRemainCount = snapshot.TicketRemainCount,
                    TicketExpireDate = snapshot.TicketExpireDate,
                    UpdatedAt = snapshot.UpdatedAt
                };
            }
        }
    }

    internal sealed class MemoryTransaction(InMemoryStore store) : IDisposable
    {
        private readonly Dictionary<string, SemaphoreSlim> _held = new();
        public bool Active { get; set; }
        public StudentProfile? PendingProfile { get; set; }
        public Action? Publish { get; set; }

        public async Task LockOwnerAsync(string ownerId, CancellationToken ct)
        {
            if (!Active || _held.ContainsKey(ownerId)) return;
            var gate = store.OwnerLocks.GetOrAdd(ownerId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            _held.Add(ownerId, gate);
        }

        public void End()
        {
            Publish = null;
            PendingProfile = null;
            Active = false;
            foreach (var gate in _held.Values) gate.Release();
            _held.Clear();
        }

        public void Dispose() => End();
    }

    internal sealed class MemoryUnitOfWork(MemoryTransaction transaction) : IUnitOfWork
    {
        public Task BeginAsync(CancellationToken ct)
        {
            transaction.Active = true;
            return Task.CompletedTask;
        }

        public Task CommitAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            transaction.Publish?.Invoke();
            transaction.End();
            return Task.CompletedTask;
        }

        public Task RollbackAsync(CancellationToken ct)
        {
            transaction.End();
            return Task.CompletedTask;
        }
    }

    internal sealed class TaipeiClock : IClock
    {
        //  台北時間
        private static readonly TimeZoneInfo TaipeiTimeZone =
            TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");

        public DateTime Now()
        {
            return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TaipeiTimeZone);
        }

        public DateOnly Today() => DateOnly.FromDateTime(Now());
    }
}
