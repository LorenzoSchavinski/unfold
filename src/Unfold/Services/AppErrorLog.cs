using System;
using System.IO;
using Unfold.Storage;

namespace Unfold.Services;

internal static class AppErrorLog
{
    private static readonly string LogPath = Path.Combine(JsonFileStore.AppDataDirectory, "error.log");
    private static readonly object LogLock = new object();

    // Logging is the last resort for failures; a failure here has nowhere left to go.
    public static void Write(string context, Exception exception)
    {
        try
        {
            string? directory = Path.GetDirectoryName(LogPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string entry = $"[{DateTimeOffset.Now:O}] {context}: {exception}{Environment.NewLine}{Environment.NewLine}";
            lock (LogLock) File.AppendAllText(LogPath, entry);
        }
        catch { }
    }
}
