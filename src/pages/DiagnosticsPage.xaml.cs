using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using LiveCaptionsTranscriber.utils;

namespace LiveCaptionsTranscriber
{
    public partial class DiagnosticsPage : Page
    {
        public DiagnosticsPage()
        {
            InitializeComponent();
            Loaded += (_, _) => RefreshStatus();
        }

        private void RefreshStatus()
        {
            string status = ScrollDiagnosticLog.Enabled
                ? "Diagnostic logging is on."
                : "Diagnostic logging is off. To enable it, use Settings → Save diagnostic log.";
            LogStatus.Text = ScrollDiagnosticLog.WriteError is string error
                ? $"{status}\nUnable to write the log: {error}"
                : status;
        }

        private async void OpenLog_Click(object sender, RoutedEventArgs e)
        {
            await RunLogAction(async () =>
            {
                await ScrollDiagnosticLog.FlushAsync();
                if (!File.Exists(ScrollDiagnosticLog.FilePath))
                {
                    LogStatus.Text += "\nNo diagnostic log has been saved yet.";
                    return;
                }

                Process.Start(new ProcessStartInfo(ScrollDiagnosticLog.FilePath)
                {
                    UseShellExecute = true
                });
            });
        }

        private async void ClearLog_Click(object sender, RoutedEventArgs e)
        {
            if (Window.GetWindow(this) is not Window owner ||
                MessageBox.Show(owner, "Clear the scroll and window diagnostic log?",
                    "Clear diagnostic log", MessageBoxButton.YesNo, MessageBoxImage.Question,
                    MessageBoxResult.No) != MessageBoxResult.Yes)
                return;

            await RunLogAction(async () =>
            {
                await ScrollDiagnosticLog.FlushAsync(clear: true);
                RefreshStatus();
                LogStatus.Text += "\nDiagnostic log cleared.";
            });
        }

        private async Task RunLogAction(Func<Task> action)
        {
            RefreshStatus();
            OpenLogButton.IsEnabled = ClearLogButton.IsEnabled = false;
            try
            {
                await action();
            }
            catch (Exception exception)
            {
                LogStatus.Text += $"\n{exception.Message}";
            }
            finally
            {
                OpenLogButton.IsEnabled = ClearLogButton.IsEnabled = true;
            }
        }
    }
}
