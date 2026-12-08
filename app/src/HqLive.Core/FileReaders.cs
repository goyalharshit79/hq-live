using System.Text.Json;

namespace HqLive.Core;

public static class LocalJson
{
    public static async Task<T?> ReadAsync<T>(string path, CancellationToken cancellation = default)
    {
        for (int retry = 0; ; retry++)
        {
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
                return await JsonSerializer.DeserializeAsync<T>(stream, LiveJson.Options, cancellation);
            }
            catch (IOException) when (retry < 3)
            {
                await Task.Delay(40 * (retry + 1), cancellation);
            }
            catch (FileNotFoundException) { return default; }
            catch (DirectoryNotFoundException) { return default; }
        }
    }
}

public sealed class SnapshotReader
{
    public Task<Snapshot?> ReadAsync(string folder, CancellationToken cancellation = default) =>
        LocalJson.ReadAsync<Snapshot>(Path.Combine(folder, "agents.json"), cancellation);
}
