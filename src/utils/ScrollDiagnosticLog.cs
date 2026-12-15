using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Channels;

namespace LiveCaptionsTranscriber.utils
{
    internal static class ScrollDiagnosticLog
    {
        public static string FilePath { get; } =
            Path.Combine(AppPaths.DiagnosticsDirectory, "scroll-diagnostics.log");

        private static readonly Channel<Entry> entries = Channel.CreateBounded<Entry>(
            new BoundedChannelOptions(2048) { SingleReader = true });
        private static readonly Task writer = Task.Run(WriteEntriesAsync);
        private static int droppedEntries;
        private static int enabled;
        private static string? writeError;

        public static bool Enabled => Volatile.Read(ref enabled) != 0;
        public static string? WriteError => Volatile.Read(ref writeError);

        public static void SetEnabled(bool value)
        {
            if (Enabled == value)
                return;

            Volatile.Write(ref enabled, value ? 1 : 0);
            Enqueue(value ? "logging-enabled" : "logging-disabled");
        }

        public static void Record(FormattableString message)
        {
            if (Enabled)
                Enqueue(FormattableString.Invariant(message));
        }

        private static void Enqueue(string message)
        {
            string line = $"{DateTimeOffset.Now:O} {message}";
            if (!entries.Writer.TryWrite(new Entry(line)))
                Interlocked.Increment(ref droppedEntries);
        }

        public static async Task FlushAsync(bool clear = false)
        {
            var completion = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            await entries.Writer.WriteAsync(new Entry(null, completion, clear));
            await completion.Task;
        }

        public static void Shutdown()
        {
            entries.Writer.TryComplete();
            writer.Wait(TimeSpan.FromSeconds(1));
        }

        private static async Task WriteEntriesAsync()
        {
            var batch = new StringBuilder();
            while (await entries.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                for (int i = 0; i < 256 && entries.Reader.TryRead(out Entry entry); i++)
                {
                    if (entry.Line != null)
                    {
                        batch.AppendLine(entry.Line);
                        continue;
                    }

                    WriteBatch(batch);
                    try
                    {
                        if (entry.Clear)
                        {
                            if (Directory.Exists(AppPaths.DiagnosticsDirectory))
                                File.Delete(FilePath);
                            Volatile.Write(ref writeError, null);
                        }
                        else if (WriteError is string error)
                        {
                            throw new IOException(error);
                        }

                        entry.Completion!.SetResult(true);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        entry.Completion!.SetException(exception);
                    }
                }

                WriteBatch(batch);
            }
        }

        private static void WriteBatch(StringBuilder batch)
        {
            int dropped = Interlocked.Exchange(ref droppedEntries, 0);
            if (dropped > 0)
                batch.AppendLine($"{DateTimeOffset.Now:O} entries-dropped count={dropped}");
            if (batch.Length == 0)
                return;

            try
            {
                Directory.CreateDirectory(AppPaths.DiagnosticsDirectory);
                File.AppendAllText(FilePath, batch.ToString());
                Volatile.Write(ref writeError, null);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Volatile.Write(ref writeError, exception.Message);
                Debug.WriteLine(exception);
            }
            finally
            {
                batch.Clear();
            }
        }

        private readonly record struct Entry(
            string? Line, TaskCompletionSource<bool>? Completion = null, bool Clear = false);
    }
}
