namespace IPControl.Agent;

internal static class MacProtocolLog
{
    private static readonly object Sync = new();
    private const string LogPath = "/private/tmp/ipcontrol-protocol.log";

    public static void Write(string message)
    {
        try
        {
            string line = $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}";
            lock (Sync)
            {
                File.AppendAllText(LogPath, line);
            }
        }
        catch
        {
        }
    }
}
