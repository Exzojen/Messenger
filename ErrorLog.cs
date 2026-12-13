using System.Diagnostics;
using System.IO;

namespace Messenger;

internal static class ErrorLog
{
    private static readonly object Gate = new();
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Messenger");

    internal static string FilePath { get; } = Path.Combine(Folder, $"errors-{Environment.ProcessId}.log");

    internal static void Record(string operation, Exception error)
    {
        lock (Gate)
        {
            var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} | {operation} | {error}{Environment.NewLine}";
            try
            {
                Directory.CreateDirectory(Folder);
                File.AppendAllText(FilePath, line);
            }
            catch (Exception logError) when (logError is IOException or UnauthorizedAccessException)
            {
                Trace.TraceError($"{line}Не удалось записать журнал: {logError.Message}");
            }
        }
    }
}
