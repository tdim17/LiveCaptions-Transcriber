using System.Diagnostics;
using System.Windows;

using LiveCaptionsTranscriber.utils;

namespace LiveCaptionsTranscriber
{
    public partial class App : Application
    {
        private static int cleanupStarted;
        private const string InstanceMutexName = @"Local\LiveCaptionsTranscriber";
        private const string MainWindowTitle = "LiveCaptions Transcriber";
        private Mutex? instanceMutex;

        protected override void OnStartup(StartupEventArgs e)
        {
            var mutex = new Mutex(initiallyOwned: true, InstanceMutexName, out bool created);
            nint existing = WindowsAPI.FindWindow(null, MainWindowTitle);
            if (!created || existing != 0)
            {
                try { ActivateExistingWindow(existing); }
                finally
                {
                    if (created)
                        mutex.ReleaseMutex();
                    mutex.Dispose();
                    Shutdown();
                }
                return;
            }

            instanceMutex = mutex;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            Transcriber.Setting?.Save();

            Task.Run(() => Transcriber.SyncLoop());
            Task.Run(() => Transcriber.TranscribeLoop());
            Task.Run(() => Transcriber.DisplayLoop());
            base.OnStartup(e);
            MainWindow = new MainWindow();
            MainWindow.Show();
        }

        private static void ActivateExistingWindow(nint handle)
        {
            // A second launch can arrive before the first window has been created.
            var wait = Stopwatch.StartNew();
            while (handle == 0 && wait.Elapsed < TimeSpan.FromSeconds(3))
            {
                Thread.Sleep(50);
                handle = WindowsAPI.FindWindow(null, MainWindowTitle);
            }
            if (handle == 0)
                return;

            if (WindowsAPI.IsIconic(handle))
            {
                WindowsAPI.ShowWindowAsync(handle, WindowsAPI.SW_RESTORE);
                while (WindowsAPI.IsIconic(handle) && wait.Elapsed < TimeSpan.FromSeconds(3))
                    Thread.Sleep(25);
            }
            if (!WindowsAPI.SetForegroundWindow(handle))
                WindowsAPI.FlashWindow(handle, true);
        }

        private static void OnProcessExit(object sender, EventArgs e)
        {
            if (Interlocked.Exchange(ref cleanupStarted, 1) != 0)
                return;

            Transcriber.Shutdown();
            RawCaptionRecorder.Shutdown();
            ScrollDiagnosticLog.Shutdown();

            if (Transcriber.Window != null)
            {
                LiveCaptionsHandler.RestoreLiveCaptions(Transcriber.Window);
                LiveCaptionsHandler.KillLiveCaptions(Transcriber.Window);
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                if (instanceMutex != null)
                    OnProcessExit(this, EventArgs.Empty);
            }
            finally
            {
                instanceMutex?.ReleaseMutex();
                instanceMutex?.Dispose();
                base.OnExit(e);
            }
        }
    }
}
