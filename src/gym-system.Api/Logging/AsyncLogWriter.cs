using System.Threading.Channels;

namespace gym_system.Api.Logging;

internal sealed class AsyncLogWriter : IDisposable
{
    private readonly Channel<(string Day, string Line)> queue;
    private readonly Task worker;
    private readonly TextWriter diagnostics;
    private readonly TimeSpan shutdownTimeout;
    private long dropped;

    public AsyncLogWriter(Func<string, string, Task> append, TextWriter diagnostics,
        int capacity = 4096, TimeSpan? shutdownTimeout = null)
    {
        this.diagnostics = diagnostics;
        this.shutdownTimeout = shutdownTimeout ?? TimeSpan.FromSeconds(5);
        // Wait mode lets TryWrite report a full queue without waiting or evicting older events.
        queue = Channel.CreateBounded<(string, string)>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.Wait
        });
        worker = Task.Run(() => DrainAsync(append));
    }

    public void Enqueue(string day, string line)
    {
        if (!queue.Writer.TryWrite((day, line)) && Interlocked.Increment(ref dropped) == 1)
            Warn("Backend log queue full or closed. New file events are being dropped.");
    }

    private async Task DrainAsync(Func<string, string, Task> append)
    {
        long failures = 0;
        await foreach (var (day, line) in queue.Reader.ReadAllAsync())
        {
            try
            {
                await append(day, line);
                if (failures != 0)
                {
                    Warn($"Backend log file writes resumed after {failures} failed writes.");
                    failures = 0;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A partial write may already exist. Do not blindly replay it.
                if (++failures == 1)
                    Warn($"Backend log file write failed ({ex.GetType().Name}, HResult=0x{ex.HResult:X8}). File events may be lost.");
            }
            ReportDropped();
        }
        ReportDropped();
        if (failures != 0) Warn($"Backend log shutdown with {failures} failed writes.");
    }

    private void ReportDropped()
    {
        var count = Interlocked.Exchange(ref dropped, 0);
        if (count > 0) Warn($"Backend log queue dropped {count} file events.");
    }

    private void Warn(string message)
    {
        // Never send sink failures back through ILogger.
        try { diagnostics.WriteLine(message); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (!queue.Writer.TryComplete()) return;
        if (!worker.Wait(shutdownTimeout))
            Warn("Backend log drain timed out. Pending events may be lost.");
    }
}
