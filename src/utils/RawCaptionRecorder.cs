using System.IO;
using System.Text;
using System.Text.Json;

namespace LiveCaptionsTranscriber.utils
{
    public static class RawCaptionRecorder
    {
        private static readonly object SyncRoot = new();
        private static StreamWriter? writer;
        private static string? lastText;

        public static string? LogPath { get; private set; }
        public static bool IsActive
        {
            get
            {
                lock (SyncRoot)
                    return writer != null;
            }
        }

        public static void StartSession()
        {
            lock (SyncRoot)
            {
                CloseWriterLocked();
                try
                {
                    Directory.CreateDirectory(AppPaths.DiagnosticsDirectory);
                    LogPath = Path.Combine(
                        AppPaths.DiagnosticsDirectory,
                        $"raw-captions-{DateTimeOffset.Now:yyyyMMdd-HHmmss-fff}.jsonl");
                    writer = new StreamWriter(LogPath, false, new UTF8Encoding(false))
                    {
                        AutoFlush = true
                    };
                    lastText = null;
                }
                catch (Exception ex)
                {
                    CloseWriterLocked();
                    throw new InvalidOperationException(
                        "Unable to start the raw caption log.", ex);
                }
            }
        }

        public static void Record(string text)
        {
            lock (SyncRoot)
            {
                if (writer == null || string.Equals(lastText, text, StringComparison.Ordinal))
                    return;

                var snapshot = new RawCaptionSnapshot(
                    DateTimeOffset.UtcNow,
                    Environment.TickCount64,
                    text);
                try
                {
                    writer.WriteLine(JsonSerializer.Serialize(snapshot));
                    lastText = text;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[WARNING] Raw caption logging stopped: {ex.Message}");
                    CloseWriterLocked();
                }
            }
        }

        public static void StopSession()
        {
            lock (SyncRoot)
                CloseWriterLocked();
        }

        public static void Shutdown() => StopSession();

        private static void CloseWriterLocked()
        {
            try
            {
                writer?.Flush();
            }
            catch
            {
            }
            try
            {
                writer?.Dispose();
            }
            catch
            {
            }
            writer = null;
            lastText = null;
        }

        private sealed record RawCaptionSnapshot(
            DateTimeOffset CapturedAtUtc,
            long MonotonicMilliseconds,
            string Text);
    }
}
