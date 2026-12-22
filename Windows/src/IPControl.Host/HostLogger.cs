using System.Text.Json;
using System.Threading.Channels;

namespace IPControl.Host;

/// <summary>
/// Simple structured logger that writes JSON lines to a file.
/// Thread-safe and non-blocking (writes are fire-and-forget on a background writer).
/// </summary>
internal static class HostLogger
{
    private static readonly string LogPath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "IPControl",
        "host.log");

    private static readonly Channel<Entry> Queue = Channel.CreateBounded<Entry>(
        new BoundedChannelOptions(512) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private static readonly Task Writer = Task.Run(WriteLoopAsync);
    private sealed record Entry(DateTime Timestamp, string Level, string Message, Exception? Error = null);

    public static void Info(string message) => Queue.Writer.TryWrite(new(DateTime.UtcNow, "info", message));

    public static void Warn(string message) => Queue.Writer.TryWrite(new(DateTime.UtcNow, "warn", message));

    public static void Error(string message, Exception? ex = null) =>
        Queue.Writer.TryWrite(new(DateTime.UtcNow, "error", message, ex));

    public static void Finish()
    {
        Queue.Writer.TryComplete();
        Writer.Wait(TimeSpan.FromMilliseconds(250));
    }

    private static async Task WriteLoopAsync()
    {
        while (await Queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                using var output = new StreamWriter(LogPath, append: true);
                while (Queue.Reader.TryRead(out var entry))
                {
                    output.WriteLine(JsonSerializer.Serialize(new
                    {
                        ts = entry.Timestamp, level = entry.Level, msg = entry.Message, exception = entry.Error?.ToString()
                    }));
                }
            }
            catch (Exception)
            {
                await Task.Delay(1000).ConfigureAwait(false);
            }
        }
    }
}
