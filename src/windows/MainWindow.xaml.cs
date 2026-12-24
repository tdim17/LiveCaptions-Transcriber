using System.Windows;
using System.Windows.Automation;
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
        private readonly CancellationTokenSource windowClosing = new();
        private CaptionPage? jumpToEndPage;
        private readonly DispatcherTimer editorNoticeTimer = new() { Interval = TimeSpan.FromSeconds(4) };
        private WindowsAPI.WindowSubclass? resizeSubclass;

        public MainWindow()
        {
            InitializeComponent();
            ApplicationThemeManager.ApplySystemTheme();
            SaveDiagnosticLogMenuItem.IsChecked = Transcriber.Setting?.SaveDiagnosticLog == true;
            AutoCompactMenuItem.IsChecked = Transcriber.Setting?.AutoCompactRecordingControls == true;
            ScrollDiagnosticLog.SetEnabled(SaveDiagnosticLogMenuItem.IsChecked);
            AddHandler(Mouse.PreviewMouseDownEvent,
                new MouseButtonEventHandler(LogWindowMouseDown), handledEventsToo: true);
            editorNoticeTimer.Tick += (_, _) =>
            {
                editorNoticeTimer.Stop();
                EditorNotice.Text = string.Empty;
            };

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
                Transcriber.AudioRecordingWarning += AudioRecordingWarning;
                RefreshLiveCaptionsOptions();
                microphoneStateTimer.Start();
            };

            Closed += (s, e) =>
            {
                Transcriber.LiveCaptionsOptionsChanged -= LiveCaptionsOptionsChanged;
                Transcriber.RecordingStateChanged -= LiveCaptionsOptionsChanged;
                Transcriber.AudioRecordingWarning -= AudioRecordingWarning;
                microphoneStateTimer.Stop();
                editorNoticeTimer.Stop();
                windowClosing.Cancel();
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
            {
                source.AddHook(LogNativeWheel);
                resizeSubclass = TopResizeHitTest;
                if (!WindowsAPI.SetWindowSubclass(source.Handle, resizeSubclass, 1, 0))
                    resizeSubclass = null;
            }
        }

        protected override void OnActivated(EventArgs e)
        {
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

        private nint TopResizeHitTest(nint hwnd, uint message, nint wParam, nint lParam, nuint id, nuint data)
        {
            const uint nonClientHitTest = 0x0084;
            const uint nonClientDestroy = 0x0082;
            if (message == nonClientDestroy && resizeSubclass != null)
                WindowsAPI.RemoveWindowSubclass(hwnd, resizeSubclass, id);

            if (message == nonClientHitTest && WindowState == WindowState.Normal &&
                ResizeMode is (ResizeMode.CanResize or ResizeMode.CanResizeWithGrip) &&
                WindowsAPI.GetWindowRect(hwnd, out RECT rect))
            {
                int packedPoint = unchecked((int)lParam.ToInt64());
                int x = unchecked((short)packedPoint);
                int y = (short)(packedPoint >> 16);
                double scale = System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleY;
                int edge = Math.Max(1, (int)Math.Ceiling(6 * scale));
                if (y >= rect.Top && y < rect.Top + edge && x >= rect.Left && x < rect.Right)
                    return x < rect.Left + edge ? 13 : x >= rect.Right - edge ? 14 : 12;
            }

            return WindowsAPI.DefSubclassProc(hwnd, message, wParam, lParam);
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
                await Task.Run(() =>
                {
                    nint handle = Transcriber.OpenNativeSettings();
                    LiveCaptionsHandler.HideAfterSettingsClose(handle, windowClosing.Token);
                });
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

        internal void SetJumpToEnd(CaptionPage page)
        {
            if (page.IsLoaded)
            {
                jumpToEndPage = page;
                JumpToEndButton.Visibility = Visibility.Visible;
                JumpToEndButton.IsEnabled = page.CanJumpToEnd;
            }
        }

        internal void ClearJumpToEnd(CaptionPage page)
        {
            if (jumpToEndPage != page)
                return;
            jumpToEndPage = null;
            JumpToEndButton.Visibility = Visibility.Collapsed;
            CompactControlsButton.Visibility = Visibility.Collapsed;
        }

        internal void SetCompactControlsButton(bool available, bool compact)
        {
            CompactControlsButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            string label = compact ? "Expand recording controls" : "Collapse recording controls";
            CompactControlsButton.ToolTip = label;
            AutomationProperties.SetName(CompactControlsButton, label);
        }

        private void CompactControlsButton_Click(object sender, RoutedEventArgs e) =>
            jumpToEndPage?.ToggleCompactControls();

        private void AutoCompactMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (Transcriber.Setting is not { } settings)
                return;

            bool previous = settings.AutoCompactRecordingControls;
            settings.AutoCompactRecordingControls = AutoCompactMenuItem.IsChecked;
            try
            {
                settings.Save();
                jumpToEndPage?.UpdateCompactControls();
            }
            catch (Exception error)
            {
                settings.AutoCompactRecordingControls = previous;
                AutoCompactMenuItem.IsChecked = previous;
                ShowSnackbar("Unable to save panel preference", error.Message, true);
            }
        }

        private void JumpToEndButton_Click(object sender, RoutedEventArgs e) => jumpToEndPage?.JumpToEnd();

        internal void ShowEditorNotice(string message)
        {
            editorNoticeTimer.Stop();
            EditorNotice.Text = message;
            editorNoticeTimer.Start();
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

        private void AudioRecordingWarning(string message) =>
            Dispatcher.BeginInvoke(new Action(() => ShowSnackbar("MP3 recording", message, true)));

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
