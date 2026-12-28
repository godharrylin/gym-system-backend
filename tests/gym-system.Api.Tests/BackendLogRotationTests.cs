using System.Text;
using gym_system.Api.Logging;
using Serilog.Events;
using Serilog.Parsing;
using Xunit;

namespace gym_system.Api.Tests;

public sealed class BackendLogRotationTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("GymLogRotation-");
    private const string Day = "2026-12-25";
    private string FileAt(string day, string number) => Path.Combine(temp.FullName, day, $"errorLog_{number}.log");

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task CountsUtf8BytesIncludingNewlineAtRealLimit(int shortage)
    {
        const string line = "{\"text\":\"跨日\"}";
        int size = Encoding.UTF8.GetByteCount(line) + 1;
        var originalLength = 100_000_000L - size + shortage;
        temp.CreateSubdirectory(Day);
        var path = FileAt(Day, "001");
        using (var seed = File.Create(path))
        {
            seed.Position = originalLength - 1;
            seed.WriteByte((byte)'\n');
        }
        var file = new DailyLogFile(temp.FullName);
        await file.AppendAsync(Day, line);
        await file.AppendAsync(Day, "{}");
        Assert.Equal(shortage == 0 ? 100_000_000L : originalLength, new FileInfo(path).Length);
        Assert.Equal(shortage == 0 ? "{}\n" : line + "\n{}\n", await File.ReadAllTextAsync(FileAt(Day, "002")));
    }

    [Fact]
    public async Task RestartResumesHighestNumberAndSkipsPartialTail()
    {
        temp.CreateSubdirectory(Day);
        await File.WriteAllTextAsync(FileAt(Day, "999"), "{\"partial\":");
        await new DailyLogFile(temp.FullName).AppendAsync(Day, "1");
        await new DailyLogFile(temp.FullName).AppendAsync(Day, "2");
        Assert.Equal("{\"partial\":", await File.ReadAllTextAsync(FileAt(Day, "999")));
        Assert.Equal("1\n2\n", await File.ReadAllTextAsync(FileAt(Day, "1000")));
    }

    [Fact]
    public void UsesTaiwanEventDateIncludingLateEventsAcrossMidnight()
    {
        var midnight = new DateTimeOffset(2026, 12, 25, 16, 0, 0, TimeSpan.Zero);
        var template = new MessageTemplateParser().Parse("event");
        using (var sink = new BackendLogSink(temp.FullName, "Test", TextWriter.Null))
        {
            foreach (var at in new[] { midnight.AddTicks(-1), midnight, midnight.AddSeconds(-1) })
                sink.Emit(new LogEvent(at, LogEventLevel.Error, null, template, Array.Empty<LogEventProperty>()));
        }
        Assert.Equal(2, File.ReadAllLines(FileAt(Day, "001")).Length);
        Assert.Single(File.ReadAllLines(FileAt("2026-12-26", "001")));
    }

    [Fact]
    public async Task FullQueueKeepsEarlierEventsAndReportsDroppedCount()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var written = new List<string>();
        using var warnings = new StringWriter();
        using (var writer = new AsyncLogWriter(async (_, line) =>
        {
            started.TrySetResult();
            await resume.Task;
            written.Add(line);
        }, TextWriter.Synchronized(warnings), capacity: 1))
        {
            writer.Enqueue(Day, "first");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            writer.Enqueue(Day, "second");
            writer.Enqueue(Day, "third");
            writer.Enqueue(Day, "fourth");
            resume.SetResult();
        }
        Assert.Equal(new[] { "first", "second" }, written);
        Assert.Contains("dropped 2 file events", warnings.ToString());
    }

    [Fact]
    public async Task ShutdownReportsTimeoutWithoutWaitingIndefinitely()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var warnings = new StringWriter();
        using var writer = new AsyncLogWriter((_, _) =>
        {
            started.SetResult();
            return resume.Task;
        }, warnings, shutdownTimeout: TimeSpan.Zero);
        writer.Enqueue(Day, "pending");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        writer.Dispose();
        resume.SetResult();
        Assert.Contains("drain timed out", warnings.ToString());
    }

    [Fact]
    public async Task SlowFailedWritesKeepConsoleResponsiveAndResumeFileOutput()
    {
        await VerifyFaultAsync(new UnauthorizedAccessException("Injected permissions failure"));
        await VerifyFaultAsync(new IOException("Injected disk full", unchecked((int)0x80070070)));
    }

    private async Task VerifyFaultAsync(Exception failure)
    {
        using var console = new StringWriter();
        using var warnings = new StringWriter();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var file = new DailyLogFile(temp.FullName);
        var writes = 0;
        var writer = new AsyncLogWriter(async (day, line) =>
        {
            if (++writes == 1)
            {
                started.TrySetResult();
                await resume.Task;
                throw failure;
            }
            await file.AppendAsync(day, line);
        }, TextWriter.Synchronized(warnings), capacity: 1);
        using var sink = new BackendLogSink("Test", console, writer);
        var at = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.FromHours(8));
        var parser = new MessageTemplateParser();
        void Emit(string text) => sink.Emit(new LogEvent(at, LogEventLevel.Error, null,
            parser.Parse(text), Array.Empty<LogEventProperty>()));
        try
        {
            Emit($"First-{failure.GetType().Name}");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Run(() =>
            {
                Emit($"Queued-{failure.GetType().Name}");
                Emit($"Overflow-{failure.GetType().Name}");
            }).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Contains($"Overflow-{failure.GetType().Name}", console.ToString());
            Assert.Contains("queue full", warnings.ToString());
        }
        finally { resume.TrySetResult(); }
        writer.Dispose();
        Assert.Contains($"HResult=0x{failure.HResult:X8}", warnings.ToString());
        Assert.Contains("writes resumed after 1 failed writes", warnings.ToString());
        var content = await File.ReadAllTextAsync(FileAt(Day, "001"));
        Assert.Contains($"Queued-{failure.GetType().Name}", content);
        Assert.DoesNotContain($"Overflow-{failure.GetType().Name}", content);
    }

    [Fact]
    public void FileWriteFailureDoesNotStopNextEvent()
    {
        using var warnings = new StringWriter();
        var file = new DailyLogFile(temp.FullName);
        File.WriteAllText(Path.Combine(temp.FullName, Day), "conflicting file");
        using (var writer = new AsyncLogWriter(file.AppendAsync, warnings))
        {
            writer.Enqueue(Day, "1");
            writer.Enqueue("2026-12-26", "2");
        }
        Assert.Contains("write failed", warnings.ToString());
        Assert.Contains("writes resumed", warnings.ToString());
        Assert.Equal("2\n", File.ReadAllText(FileAt("2026-12-26", "001")));
    }

    public void Dispose() => temp.Delete(recursive: true);
}
