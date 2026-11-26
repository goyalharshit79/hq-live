using System.Diagnostics;
using System.Text;

namespace HqLive.App;

internal static class CrashLog
{
    private const long MaxBytes = 1024 * 1024;
    private const int Archives = 3;

    public static void Write(string source, object? error = null, string? message = null)
    {
        try
        {
            var entry = new StringBuilder().AppendLine($"{DateTimeOffset.Now:O} [pid {Environment.ProcessId}] {source}");
            if (!string.IsNullOrWhiteSpace(message)) entry.AppendLine(message);
            if (error is Exception exception) AppendException(entry, exception);
            else if (error is not null) entry.AppendLine(error.ToString());
            byte[] bytes = Encoding.UTF8.GetBytes(entry.ToString());

            string? localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!Path.IsPathFullyQualified(localAppData)) localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (localAppData is null || !Path.IsPathFullyQualified(localAppData))
                throw new IOException("The LocalAppData folder is unavailable.");
            string folder = Path.Combine(localAppData, "HQLive", "logs");
            string path = Path.Combine(folder, "app.log");
            Directory.CreateDirectory(folder);
            using var mutex = new Mutex(false, @"Local\HQLive.CrashLog");
            bool locked;
            try { locked = mutex.WaitOne(TimeSpan.FromMilliseconds(250)); }
            catch (AbandonedMutexException) { locked = true; }
            try
            {
                if (locked) TryRotate(path, bytes.Length);
                using var file = new FileStream(path, FileMode.Append, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                file.Write(bytes);
            }
            finally { if (locked) mutex.ReleaseMutex(); }
        }
        catch (Exception loggingError)
        {
            Debug.WriteLine(loggingError);
        }
    }

    private static void TryRotate(string path, int entryLength)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length + entryLength <= MaxBytes) return;
            for (int index = Archives - 1; index >= 1; index--)
                if (File.Exists($"{path}.{index}"))
                    File.Move($"{path}.{index}", $"{path}.{index + 1}", overwrite: true);
            File.Move(path, $"{path}.1", overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine(error);
        }
    }

    private static void AppendException(StringBuilder entry, Exception error)
    {
        entry.AppendLine($"{error.GetType().FullName} (HResult 0x{error.HResult:X8}): {error.Message}");
        entry.AppendLine(error.StackTrace);
        if (error is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                entry.AppendLine("Inner exception:");
                AppendException(entry, inner);
            }
        }
        else if (error.InnerException is { } inner)
        {
            entry.AppendLine("Inner exception:");
            AppendException(entry, inner);
        }
    }
}
