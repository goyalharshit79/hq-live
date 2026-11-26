using System.Diagnostics;
using System.Text;

namespace HqLive.App;

internal static class CrashLog
{
    private const long MaxBytes = 1024 * 1024;
    private const int Archives = 3;

    public static void Write(string source, object? error = null)
    {
        try
        {
            var entry = new StringBuilder().AppendLine($"{DateTimeOffset.Now:O} [pid {Environment.ProcessId}] {source}");
            if (error is Exception exception) AppendException(entry, exception);
            else if (error is not null) entry.AppendLine(error.ToString());
            byte[] bytes = Encoding.UTF8.GetBytes(entry.ToString());

            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HQLive", "logs");
            string path = Path.Combine(folder, "app.log");
            using var mutex = new Mutex(false, @"Local\HQLive.CrashLog");
            try { if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) return; }
            catch (AbandonedMutexException) { }
            try
            {
                Directory.CreateDirectory(folder);
                var info = new FileInfo(path);
                if (info.Exists && info.Length + bytes.Length > MaxBytes)
                {
                    for (int index = Archives - 1; index >= 1; index--)
                        if (File.Exists($"{path}.{index}"))
                            File.Move($"{path}.{index}", $"{path}.{index + 1}", overwrite: true);
                    File.Move(path, $"{path}.1", overwrite: true);
                }
                using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                file.Write(bytes);
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception loggingError)
        {
            Debug.WriteLine(loggingError);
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
