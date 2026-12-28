using System.Globalization;
using System.Text;

namespace gym_system.Api.Logging;

// Owned by one queue reader. Use the event's Taiwan date even when processing a backlog.
internal sealed class DailyLogFile(string root)
{
    internal const int MaxBytes = 100_000_000;
    private string? currentDay;
    private long sequence;

    public async Task AppendAsync(string day, string line)
    {
        if (Encoding.UTF8.GetByteCount(line) >= MaxBytes)
            throw new InvalidDataException("Log event exceeds the file limit.");
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        var folder = Directory.CreateDirectory(Path.Combine(root, day));
        if (currentDay != day)
        {
            sequence = LatestSequence(folder);
            currentDay = day;
        }

        while (true)
        {
            var path = Path.Combine(folder.FullName, FileName(sequence));
            await using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.Read, 4096, FileOptions.Asynchronous);
            var length = stream.Length;
            if (length > 0)
            {
                stream.Position = length - 1;
                // Never append to a partial record from an interrupted write.
                if (length > MaxBytes - bytes.Length || stream.ReadByte() != '\n')
                {
                    sequence = checked(sequence + 1);
                    continue;
                }
            }
            stream.Position = length;
            await stream.WriteAsync(bytes);
            return;
        }
    }

    private static string FileName(long number) => FormattableString.Invariant($"errorLog_{number:D3}.log");

    private static long LatestSequence(DirectoryInfo folder)
    {
        long latest = 1;
        foreach (var file in folder.EnumerateFiles("errorLog_*.log"))
        {
            var stem = Path.GetFileNameWithoutExtension(file.Name);
            if (long.TryParse(stem.AsSpan("errorLog_".Length), NumberStyles.None, CultureInfo.InvariantCulture,
                    out var number) && number > latest && file.Name == FileName(number))
                latest = number;
        }
        return latest;
    }
}
