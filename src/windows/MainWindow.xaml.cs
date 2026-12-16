using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using System.Diagnostics;
using System.Reflection;

using LiveCaptionsTranscriber.utils;

using Button = Wpf.Ui.Controls.Button;

namespace LiveCaptionsTranscriber
{
    public partial class MainWindow : FluentWindow
    {
        public OverlayWindow? OverlayWindow { get; set; } = null;
        public bool IsAutoHeight { get; set; } = true;
        private WindowState lastWindowState;
        private readonly DispatcherTimer microphoneStateTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
        private bool? displayedMicrophoneState;
        private bool microphoneCommandPending;
        private bool nativeSettingsPending;
        private nint nativeSettingsWindow;

        public MainWindow()
        {
            InitializeComponent();
            ApplicationThemeManager.ApplySystemTheme();
            SaveDiagnosticLogMenuItem.IsChecked = Transcriber.Setting?.SaveDiagnosticLog == true;
            ScrollDiagnosticLog.SetEnabled(SaveDiagnosticLogMenuItem.IsChecked);
            AddHandler(Mouse.PreviewMouseDownEvent,
                new MouseButtonEventHandler(LogWindowMouseDown), handledEventsToo: true);

            Loaded += (s, e) =>
            {
                SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, true);
                RootNavigation.Navigate(typeof(CaptionPage));
                IsAutoHeight = true;
                CheckForFirstUse();
                CheckForUpdates();
                
                // Keep the optional overlay disabled at startup. It can still be
                // opened explicitly with the CC button in the title bar.
                if (Transcriber.Setting.OverlayWindow.ShowOnStartup)
                    Transcriber.Setting.OverlayWindow.ShowOnStartup = false;

                Transcriber.LiveCaptionsOptionsChanged += LiveCaptionsOptionsChanged;
                Transcriber.RecordingStateChanged += LiveCaptionsOptionsChanged;
                RefreshLiveCaptionsOptions();
                microphoneStateTimer.Start();
            };

            Closed += (s, e) =>
            {
                Transcriber.LiveCaptionsOptionsChanged -= LiveCaptionsOptionsChanged;
                Transcriber.RecordingStateChanged -= LiveCaptionsOptionsChanged;
                microphoneStateTimer.Stop();
            };

            microphoneStateTimer.Tick += (_, _) =>
            {
                bool? state = Transcriber.MicrophoneAudioEnabled;
                if (state != displayedMicrophoneState)
                    RefreshLiveCaptionsOptions(state);
            };

            double screenWidth = SystemParameters.PrimaryScreenWidth;
            double screenHeight = SystemParameters.PrimaryScreenHeight;
            
            var windowState = WindowHandler.LoadState(this, Transcriber.Setting);
            if (windowState.Left <= 0 || windowState.Left >= screenWidth || 
                windowState.Top <= 0 || windowState.Top >= screenHeight)
            {
                WindowHandler.RestoreState(this, new Rect(
                    (screenWidth - 800) / 2, screenHeight / 2 - 200, 800, 400));
            }
            else
                WindowHandler.RestoreState(this, windowState);

            ToggleTopmost(Transcriber.Setting.MainWindow.Topmost);
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            if (PresentationSource.FromVisual(this) is HwndSource source)
                source.AddHook(LogNativeWheel);
        }

        protected override void OnActivated(EventArgs e)
        {
            CloseNativeSettings();
            if (ScrollDiagnosticLog.Enabled)
                ScrollDiagnosticLog.Record($"window-activated state={WindowState}");
            base.OnActivated(e);
        }

        protected override void OnDeactivated(EventArgs e)
        {
            if (ScrollDiagnosticLog.Enabled)
                ScrollDiagnosticLog.Record($"window-deactivated state={WindowState}");
            base.OnDeactivated(e);
        }

        protected override void OnStateChanged(EventArgs e)
        {
            WindowState previous = lastWindowState;
            lastWindowState = WindowState;
            if (ScrollDiagnosticLog.Enabled)
                ScrollDiagnosticLog.Record($"window-state previous={previous} current={WindowState} active={IsActive}");
            base.OnStateChanged(e);
        }

        private IntPtr LogNativeWheel(IntPtr hwnd, int message, IntPtr wParam,
            IntPtr lParam, ref bool handled)
        {
            const int wmMouseWheel = 0x020A;
            if (message == wmMouseWheel && ScrollDiagnosticLog.Enabled)
            {
                short delta = unchecked((short)(wParam.ToInt64() >> 16));
                ScrollDiagnosticLog.Record($"native-wheel delta={delta} active={IsActive} state={WindowState}");
            }

            return IntPtr.Zero;
        }

        private void LogWindowMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (ScrollDiagnosticLog.Enabled && e.ChangedButton == MouseButton.Left)
                ScrollDiagnosticLog.Record($"window-left-click active={IsActive} state={WindowState}");
        }

        private void TopmostButton_Click(object sender, RoutedEventArgs e)
        {
            ToggleTopmost(!this.Topmost);
        }

        private void MainTitleBar_PreviewMouseLeftButtonDown(
            object sender,
            MouseButtonEventArgs e)
        {
            CaptionPage.Instance?.PrepareForWindowDrag();
        }

        private void TopResizeBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (WindowState != WindowState.Normal ||
                ResizeMode is not (ResizeMode.CanResize or ResizeMode.CanResizeWithGrip))
                return;

            const uint nonClientLeftButtonDown = 0x00A1;
            const int topResizeHit = 12;
            Point screenPoint = PointToScreen(e.GetPosition(this));
            int packedPosition = unchecked(((int)screenPoint.X & 0xFFFF) | ((int)screenPoint.Y << 16));
            e.Handled = true;
            CaptionPage.Instance?.PrepareForWindowDrag();
            WindowsAPI.ReleaseCapture();
            WindowsAPI.SendMessage(new WindowInteropHelper(this).Handle,
                nonClientLeftButtonDown, topResizeHit, packedPosition);
        }

        private void MainWindow_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed ||
                CaptionPage.Instance?.HasTranscriptMouseCapture() != true)
                return;

            if (CaptionPage.Instance.IsPointerInsideTranscript())
                return;

            Point position = e.GetPosition(this);
            CaptionPage.Instance.PrepareForWindowDrag();
            if (position.Y < 0 || position.Y > MainTitleBar.ActualHeight)
            {
                e.Handled = true;
                return;
            }

            Mouse.OverrideCursor = Cursors.Arrow;
            try
            {
                DragMove();
                e.Handled = true;
            }
            catch (InvalidOperationException)
            {
                // The mouse button may have been released between events.
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }
        }

        private async void MicrophoneButton_Click(object sender, RoutedEventArgs e)
        {
            await ToggleMicrophoneAudio();
        }

        private async Task ToggleMicrophoneAudio()
        {
            if (microphoneCommandPending || nativeSettingsPending)
                return;

            microphoneCommandPending = true;
            MicrophoneButton.IsEnabled = false;
            try
            {
                await Task.Run(Transcriber.ToggleMicrophoneAudio);
            }
            catch (Exception exception)
            {
                ShowSnackbar(
                    "Unable to change microphone audio",
                    exception.Message,
                    true);
            }
            finally
            {
                microphoneCommandPending = false;
                RefreshLiveCaptionsOptions();
            }
        }

        internal async Task OpenNativeSettings()
        {
            if (nativeSettingsPending || microphoneCommandPending)
                return;

            nativeSettingsPending = true;
            try
            {
                nativeSettingsWindow = await Task.Run(Transcriber.OpenNativeSettings);
            }
            catch (Exception error)
            {
                ShowSnackbar("Unable to open Windows Live Captions settings", error.Message, true);
            }
            finally
            {
                nativeSettingsPending = false;
            }
        }

        private void CloseNativeSettings()
        {
            if (nativeSettingsWindow == 0)
                return;

            LiveCaptionsHandler.HideSettingsWindow(nativeSettingsWindow);
            nativeSettingsWindow = 0;
        }

        private void LiveCaptionsSettingsButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            RefreshLiveCaptionsOptions();
            LiveCaptionsSettingsMenu.PlacementTarget = LiveCaptionsSettingsButton;
            LiveCaptionsSettingsMenu.Placement = PlacementMode.Bottom;
            LiveCaptionsSettingsMenu.IsOpen = true;
        }

        private void CaptionStyleMenuItem_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "ms-settings:easeofaccess-closedcaptioning",
                    UseShellExecute = true
                });
            }
            catch (Exception exception)
            {
                ShowSnackbar(
                    "Unable to open caption style",
                    exception.Message,
                    true);
            }
        }

        private void SaveDiagnosticLogMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (Transcriber.Setting is not { } settings)
            {
                SaveDiagnosticLogMenuItem.IsChecked = ScrollDiagnosticLog.Enabled;
                return;
            }

            bool previous = settings.SaveDiagnosticLog;
            settings.SaveDiagnosticLog = SaveDiagnosticLogMenuItem.IsChecked;
            try
            {
                settings.Save();
                ScrollDiagnosticLog.SetEnabled(settings.SaveDiagnosticLog);
                if (ScrollDiagnosticLog.Enabled)
                    ScrollDiagnosticLog.Record($"window-snapshot active={IsActive} state={WindowState}");
            }
            catch (Exception exception)
            {
                settings.SaveDiagnosticLog = previous;
                SaveDiagnosticLogMenuItem.IsChecked = previous;
                ShowSnackbar("Unable to save diagnostics settings", exception.Message, true);
            }
        }

        private void LiveCaptionsOptionsChanged()
        {
            Dispatcher.BeginInvoke(new Action(RefreshLiveCaptionsOptions));
        }

        private void RefreshLiveCaptionsOptions() =>
            RefreshLiveCaptionsOptions(Transcriber.MicrophoneAudioEnabled);

        private void RefreshLiveCaptionsOptions(bool? microphoneEnabled)
        {
            displayedMicrophoneState = microphoneEnabled;
            bool microphoneRequested = microphoneEnabled == true;
            bool isStarting =
                Transcriber.CurrentRecordingState == models.RecordingState.Starting;

            MicrophoneButton.IsEnabled = !isStarting && !microphoneCommandPending;
            MicrophoneButton.ToolTip = microphoneEnabled switch
            {
                true => "Microphone audio: On",
                false => "Microphone audio: Off",
                _ => "Microphone audio: State unavailable"
            };

            if (MicrophoneButton.Icon is SymbolIcon symbolIcon)
            {
                symbolIcon.Symbol = microphoneRequested
                    ? SymbolRegular.Mic24
                    : SymbolRegular.MicOff24;
                symbolIcon.Filled = microphoneRequested;
            }

            MicrophoneButton.Appearance = microphoneRequested
                ? ControlAppearance.Danger
                : ControlAppearance.Transparent;
        }

        private void OverlayModeButton_Click(object sender, RoutedEventArgs e)
        {
            if (OverlayWindow == null)
            {
                ShowOverlayWindow();
            }
            else
            {
                HideOverlayWindow();
            }
        }

        private void ShowOverlayWindow()
        {
            if (OverlayWindow != null) return;

            // Update button state if it exists
            var button = OverlayModeButton as Button;
            var symbolIcon = button?.Icon as SymbolIcon;
            if (symbolIcon != null)
            {
                symbolIcon.Symbol = SymbolRegular.ClosedCaption24;
                symbolIcon.Filled = true;
            }

            OverlayWindow = new OverlayWindow();
            OverlayWindow.Activated += (_, _) => CloseNativeSettings();
            OverlayWindow.SizeChanged +=
                (s, e) => WindowHandler.SaveState(OverlayWindow, Transcriber.Setting);
            OverlayWindow.LocationChanged +=
                (s, e) => WindowHandler.SaveState(OverlayWindow, Transcriber.Setting);

            double screenWidth = SystemParameters.PrimaryScreenWidth;
            double screenHeight = SystemParameters.PrimaryScreenHeight;
            
            var windowState = WindowHandler.LoadState(OverlayWindow, Transcriber.Setting);
            if (windowState.Left <= 0 || windowState.Left >= screenWidth || 
                windowState.Top <= 0 || windowState.Top >= screenHeight)
            {
                WindowHandler.RestoreState(OverlayWindow, new Rect(
                    (screenWidth - 650) / 2, screenHeight * 5 / 6 - 135, 650, 135));
            }
            else
                WindowHandler.RestoreState(OverlayWindow, windowState);
            
            OverlayWindow.Show();
        }

        private void HideOverlayWindow()
        {
            if (OverlayWindow == null) return;

            // Update button state if it exists
            var button = OverlayModeButton as Button;
            var symbolIcon = button?.Icon as SymbolIcon;
            if (symbolIcon != null)
            {
                symbolIcon.Symbol = SymbolRegular.ClosedCaptionOff24;
                symbolIcon.Filled = false;
            }

            switch (OverlayWindow.OnlyMode)
            {
                case 1:
                    OverlayWindow.OnlyMode = 2;
                    OverlayWindow.OnlyMode = 0;
                    break;
                case 2:
                    OverlayWindow.OnlyMode = 0;
                    break;
            }

            OverlayWindow.Close();
            OverlayWindow = null;
        }





        private void MainWindow_LocationChanged(object sender, EventArgs e)
        {
            var window = sender as Window;
            WindowHandler.SaveState(window, Transcriber.Setting);
        }

        private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            MainWindow_LocationChanged(sender, e);
            IsAutoHeight = false;
        }

        public void ToggleTopmost(bool enabled)
        {
            var button = TopmostButton as Button;
            var symbolIcon = button?.Icon as SymbolIcon;
            symbolIcon.Filled = enabled;
            this.Topmost = enabled;
            Transcriber.Setting.MainWindow.Topmost = enabled;
        }

        private void CheckForFirstUse()
        {
            if (!Transcriber.FirstUseFlag)
                return;

            Dispatcher.InvokeAsync(() =>
            {
                var welcomeWindow = new WelcomeWindow
                {
                    Owner = this
                };
                welcomeWindow.Show();
            }, System.Windows.Threading.DispatcherPriority.Background);
        }

        private async Task CheckForUpdates()
        {
            if (Transcriber.FirstUseFlag)
                return;

            string latestVersion = string.Empty;
            try
            {
                latestVersion = await UpdateUtil.GetLatestVersion();
            }
            catch (Exception ex)
            {
                ShowSnackbar("[ERROR] Update Check Failed.", ex.Message, true);
                return;
            }

            var currentVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString();
            var ignoredVersion = Transcriber.Setting.IgnoredUpdateVersion;
            if (!string.IsNullOrEmpty(ignoredVersion) && ignoredVersion == latestVersion)
                return;
            if (!string.IsNullOrEmpty(latestVersion) && latestVersion != currentVersion)
            {
                var dialog = new Wpf.Ui.Controls.MessageBox
                {
                    Title = "New Version Available",
                    Content = $"A new version has been detected: {latestVersion}\n" +
                              $"Current version: {currentVersion}\n" +
                              $"Please visit GitHub to download the latest release.",
                    PrimaryButtonText = "Update",
                    CloseButtonText = "Ignore this version"
                };
                var result = await dialog.ShowDialogAsync();

                if (result == Wpf.Ui.Controls.MessageBoxResult.Primary)
                {
                    var url = UpdateUtil.GitHubReleasesUrl;
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = url,
                            UseShellExecute = true
                        });
                    }
                    catch (Exception ex)
                    {
                        ShowSnackbar("[ERROR] Open Browser Failed.", ex.Message, true);
                    }
                }
                else
                    Transcriber.Setting.IgnoredUpdateVersion = latestVersion;
            }
        }



        public void AutoHeightAdjust(int minHeight = -1, int maxHeight = -1)
        {
            if (minHeight > 0 && Height < minHeight)
            {
                Height = minHeight;
                IsAutoHeight = true;
            }

            if (IsAutoHeight && maxHeight > 0 && Height > maxHeight)
                Height = maxHeight;
        }

        public void ShowSnackbar(string title, string message, bool isError = false)
        {
            var snackbar = new Snackbar(SnackbarHost)
            {
                Title = title,
                Content = message,
                Appearance = isError ? ControlAppearance.Danger : ControlAppearance.Light,
                Timeout = TimeSpan.FromSeconds(5)
            };
            snackbar.Show();
        }
    }
}
