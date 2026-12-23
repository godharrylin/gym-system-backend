using System.Reflection;
using gym_system.Application.ClassAttendanceProcessing;
using gym_system.Domain.ClassAttendanceProcessing;
using gym_system.Domain.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace gym_system.Aplication.Tests;

public sealed class ClassProcessingIntegrityTests
{
    [Fact]
    public void AttendanceRejectsBackdatingEvenWithinOneMillisecondAndIdentifiesBadTickets()
    {
        var at = new DateTime(2099, 9, 6, 12, 0, 0).AddTicks(9996000);
        Assert.Equal(at.AddTicks(-6000), ClassProcessingTime.ToMilliseconds(at));
        var row = new StudentClassAttendance(1, "student", 1, "CheckIn", "Eligible", "pass", at, at);
        row.Validate();
        Assert.Equal(nameof(row.UpdatedAt), Assert.Throws<ArgumentException>(
            () => (row with { UpdatedAt = at.AddTicks(-1) }).Validate()).ParamName);
        Assert.Equal(nameof(row.PassId), Assert.Throws<ArgumentException>(
            () => (row with { PassId = null }).Validate()).ParamName);
    }

    [Fact]
    public async Task TransientInitializationFailureDefersOnlyItsJob()
    {
        var now = new DateTime(2099, 9, 6, 12, 0, 0);
        var deferredJobs = new List<long>();
        var reviewedJobs = new List<long>();
        var attendance = DispatchProxy.Create<IClassAttendanceRepository, TestProxy>();
        ((TestProxy)attendance).Handler = (method, _) => method.Name switch
        {
            nameof(IClassAttendanceRepository.LockCalendarAsync) => Task.CompletedTask,
            nameof(IClassAttendanceRepository.LockSessionAsync) => Task.FromResult<CourseSessionWindow?>(null),
            _ => throw new InvalidOperationException($"Unexpected attendance call: {method.Name}")
        };
        var work = DispatchProxy.Create<IClassProcessingRepository, TestProxy>();
        ((TestProxy)work).Handler = (method, args) => method.Name switch
        {
            nameof(IClassProcessingRepository.DiscoverJobsAsync) => Task.CompletedTask,
            nameof(IClassProcessingRepository.GetDueJobsAsync) => Task.FromResult<IReadOnlyList<long>>([1, 2]),
            nameof(IClassProcessingRepository.TryLeaseAsync) => Lease(args),
            nameof(IClassProcessingRepository.DeferTransientJobAsync) => Defer(args),
            nameof(IClassProcessingRepository.MarkJobNeedsReviewAsync) => Review(args),
            _ => throw new InvalidOperationException($"Unexpected work call: {method.Name}")
        };
        Task<ClassWorkJob?> Lease(object?[] args)
        {
            var id = (long)args[0]!;
            if (id == 1) throw new TimeoutException("Temporary database failure");
            return Task.FromResult<ClassWorkJob?>(new ClassWorkJob(id, 102, "A", "Running",
                now.AddHours(-2), now.AddHours(-1), now.AddHours(-2).AddMinutes(10), null, null));
        }
        Task<bool> Defer(object?[] args) { deferredJobs.Add((long)args[0]!); return Task.FromResult(true); }
        Task Review(object?[] args) { reviewedJobs.Add((long)args[0]!); return Task.CompletedTask; }
        var unitOfWork = new TestUnitOfWork();
        var coordinator = new ClassProcessingCoordinator(attendance, work, null!, null!, unitOfWork,
            new TestClock(now), new ClassProcessingSettings { Enabled = true, StartDate = DateOnly.FromDateTime(now) },
            new TimeoutPolicy(), NullLogger<ClassProcessingCoordinator>.Instance);

        Assert.Equal(0, await coordinator.RunOnceAsync(default));
        Assert.Equal([1L], deferredJobs);
        Assert.Equal([2L], reviewedJobs);
        Assert.Equal(3, unitOfWork.Commits);
        Assert.Equal(1, unitOfWork.Rollbacks);
    }

    [Fact]
    public async Task MissingAndMismatchedSessionsAreBothReviewedWithoutStoppingTheTick()
    {
        var now = new DateTime(2099, 9, 6, 12, 0, 0);
        var jobs = new[]
        {
            new ClassWorkJob(1, 101, "A", "Running", now.AddHours(-2), now.AddHours(-1),
                now.AddHours(-2).AddMinutes(10), null, null),
            new ClassWorkJob(2, 102, "B", "Running", now.AddHours(-2), now.AddHours(-1),
                now.AddHours(-1).AddMinutes(10), null, null)
        };
        var reviews = new List<(long JobSn, string Code, string Message)>();
        var attendance = DispatchProxy.Create<IClassAttendanceRepository, TestProxy>();
        ((TestProxy)attendance).Handler = (method, args) => method.Name switch
        {
            nameof(IClassAttendanceRepository.LockCalendarAsync) => Task.CompletedTask,
            nameof(IClassAttendanceRepository.LockSessionAsync) => Task.FromResult(
                (int)args[0]! == 101 ? (CourseSessionWindow?)null
                    : new CourseSessionWindow(102, "S102", now.AddHours(-2).AddMinutes(5),
                        now.AddHours(-1), "instructor")),
            _ => throw new InvalidOperationException($"Unexpected attendance call: {method.Name}")
        };
        var work = DispatchProxy.Create<IClassProcessingRepository, TestProxy>();
        ((TestProxy)work).Handler = (method, args) => method.Name switch
        {
            nameof(IClassProcessingRepository.DiscoverJobsAsync) => Task.CompletedTask,
            nameof(IClassProcessingRepository.GetDueJobsAsync) => Task.FromResult<IReadOnlyList<long>>([1, 2]),
            nameof(IClassProcessingRepository.TryLeaseAsync) => Task.FromResult<ClassWorkJob?>(jobs.Single(j => j.JobSn == (long)args[0]!)),
            nameof(IClassProcessingRepository.MarkJobNeedsReviewAsync) => SaveReview(args),
            _ => throw new InvalidOperationException($"Unexpected work call: {method.Name}")
        };
        Task SaveReview(object?[] args)
        {
            reviews.Add(((long)args[0]!, (string)args[2]!, (string)args[3]!));
            return Task.CompletedTask;
        }
        var unitOfWork = new TestUnitOfWork();
        var coordinator = new ClassProcessingCoordinator(attendance, work, null!, null!, unitOfWork,
            new TestClock(now), new ClassProcessingSettings { Enabled = true, StartDate = DateOnly.FromDateTime(now) },
            null!, NullLogger<ClassProcessingCoordinator>.Instance);

        Assert.Equal(0, await coordinator.RunOnceAsync(default));
        Assert.Equal(3, unitOfWork.Commits);
        Assert.Equal(0, unitOfWork.Rollbacks);
        Assert.Equal(2, reviews.Count);
        Assert.Equal((1L, "SESSION_MISSING"), (reviews[0].JobSn, reviews[0].Code));
        Assert.Equal((2L, "SESSION_SNAPSHOT_MISMATCH"), (reviews[1].JobSn, reviews[1].Code));
        Assert.Contains("SessionSn=101", reviews[0].Message);
        Assert.Contains("SessionStart=", reviews[1].Message);
    }

    public class TestProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> Handler { get; set; } = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler(targetMethod!, args ?? []);
    }

    private sealed class TestClock(DateTime now) : IClock
    {
        public DateTime Now() => now;
        public DateOnly Today() => DateOnly.FromDateTime(now);
    }

    private sealed class TimeoutPolicy : IClassProcessingErrorPolicy
    {
        public bool IsTransient(Exception exception) => exception is TimeoutException;
    }

    private sealed class TestUnitOfWork : IUnitOfWork
    {
        public int Commits { get; private set; }
        public int Rollbacks { get; private set; }
        public Task BeginAsync(CancellationToken ct) => Task.CompletedTask;
        public Task CommitAsync(CancellationToken ct) { Commits++; return Task.CompletedTask; }
        public Task RollbackAsync(CancellationToken ct) { Rollbacks++; return Task.CompletedTask; }
    }
}
