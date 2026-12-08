using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Input;
using Microsoft.Win32;

using LiveCaptionsTranscriber.utils;
using LiveCaptionsTranscriber.models;

namespace LiveCaptionsTranscriber
{
    public partial class CaptionPage : Page
    {
        public const int CARD_HEIGHT = 110;

        private static CaptionPage instance;
        private MainWindow? ownerWindow;
        private readonly TranscriptViewBuffer transcriptViewBuffer = new();
        private bool isEditing;
        private bool isApplyingTranscriptView;
        private bool transcriptPointerDown;
        private bool rawLogRequested;
        private int transcriptRefreshPending;
        private string editOriginalText = string.Empty;
        public static CaptionPage Instance => instance;

        public CaptionPage()
        {
            InitializeComponent();
            DataContext = Transcriber.Caption;
            instance = this;
            FullTranscription.CommandBindings.Add(
                new CommandBinding(
                    ApplicationCommands.Copy,
                    FullTranscription_CopyExecuted,
                    FullTranscription_CopyCanExecute));
            PreviewMouseDown += CaptionPage_PreviewMouseDown;
            PreviewKeyDown += CaptionPage_PreviewKeyDown;

            Loaded += (s, e) =>
            {
                Transcriber.Caption.PropertyChanged += TranslatedChanged;
                Transcriber.RecordingStateChanged += RecordingStateChanged;
                ownerWindow = Window.GetWindow(this) as MainWindow;
                if (ownerWindow != null)
                {
                    ownerWindow.RootNavigation.SizeChanged += RootNavigation_SizeChanged;
                    ownerWindow.Deactivated += OwnerWindow_Deactivated;
                    ConstrainToNavigationViewport(
                        ownerWindow.RootNavigation.ActualHeight);
                }
                transcriptViewBuffer.Reset(
                    Transcriber.Caption?.FullTranscriptionText ?? string.Empty);
                ApplyTranscriptView(transcriptViewBuffer.LatestText, scrollToBottom: true);
                RefreshRecordingControls();
            };
            Unloaded += (s, e) =>
            {
                Transcriber.Caption.PropertyChanged -= TranslatedChanged;
                Transcriber.RecordingStateChanged -= RecordingStateChanged;
                if (ownerWindow != null)
                {
                    ownerWindow.RootNavigation.SizeChanged -= RootNavigation_SizeChanged;
                    ownerWindow.Deactivated -= OwnerWindow_Deactivated;
                    ownerWindow = null;
                }
            };
        }

        private void TranslatedChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(Transcriber.Caption.FullTranscriptionText) ||
                Interlocked.Exchange(ref transcriptRefreshPending, 1) != 0)
                return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                Interlocked.Exchange(ref transcriptRefreshPending, 0);
                string latest = Transcriber.Caption?.FullTranscriptionText ?? string.Empty;
                if (transcriptViewBuffer.Receive(latest) && !isEditing)
                    ApplyTranscriptView(latest, scrollToBottom: true);
            }), DispatcherPriority.Background);
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!string.IsNullOrEmpty(Transcriber.Caption.FullTranscriptionText))
                {
                    Clipboard.SetText(Transcriber.Caption.FullTranscriptionText);
                    ShowTemporaryMessage("Copied to clipboard!");
                }
                else
                {
                    ShowTemporaryMessage("No transcription to copy");
                }
            }
            catch
            {
                ShowTemporaryMessage("Failed to copy");
            }
        }

        private void ClearButton_Click(object sender, RoutedEventArgs e)
        {
            if (!isEditing)
                return;

            FullTranscription.Focus();
            FullTranscription.SelectAll();
            FullTranscription.SelectedText = string.Empty;
            FullTranscription.CaretIndex = 0;
            RefreshRecordingControls();
        }

        private void EditButton_Click(object sender, RoutedEventArgs e)
        {
            if (isEditing || Transcriber.CurrentRecordingState != RecordingState.Paused)
                return;

            ReleaseTranscriptView();
            editOriginalText = Transcriber.Caption?.FullTranscriptionText ?? string.Empty;
            transcriptViewBuffer.Reset(editOriginalText);
            FullTranscription.SetCurrentValue(TextBox.TextProperty, editOriginalText);
            FullTranscription.IsReadOnly = false;
            ResetEditHistory();
            isEditing = true;
            FullTranscription.Focus();
            FullTranscription.CaretIndex = FullTranscription.Text.Length;
            RefreshRecordingControls();
        }

        private void UndoButton_Click(object sender, RoutedEventArgs e)
        {
            if (!isEditing || !FullTranscription.CanUndo)
                return;

            FullTranscription.Undo();
            FullTranscription.Focus();
            RefreshEditCommandStates();
        }

        private void RedoButton_Click(object sender, RoutedEventArgs e)
        {
            if (!isEditing || !FullTranscription.CanRedo)
                return;

            FullTranscription.Redo();
            FullTranscription.Focus();
            RefreshEditCommandStates();
        }

        private void FullTranscription_TextChanged(object sender, TextChangedEventArgs e)
        {
            RefreshEditCommandStates();
        }

        private void FullTranscription_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (!isEditing)
                return;

            ModifierKeys modifiers = Keyboard.Modifiers;
            if (e.Key == Key.Z && modifiers == ModifierKeys.Control)
            {
                UndoButton_Click(sender, e);
                e.Handled = true;
            }
            else if ((e.Key == Key.Z &&
                      modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) ||
                     (e.Key == Key.Y && modifiers == ModifierKeys.Control))
            {
                RedoButton_Click(sender, e);
                e.Handled = true;
            }
        }

        private void FullTranscription_SelectionChanged(
            object sender,
            RoutedEventArgs e)
        {
            if (!isEditing && !isApplyingTranscriptView &&
                FullTranscription.SelectionLength > 0)
                HoldTranscriptView();
        }

        private void FullTranscription_CopyCanExecute(
            object sender,
            CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = FullTranscription.SelectionLength > 0;
            e.Handled = true;
        }

        private void FullTranscription_CopyExecuted(
            object sender,
            ExecutedRoutedEventArgs e)
        {
            if (FullTranscription.SelectionLength <= 0)
                return;

            try
            {
                Clipboard.SetText(FullTranscription.SelectedText);
                e.Handled = true;
                if (!isEditing)
                {
                    Dispatcher.BeginInvoke(
                        new Action(ReleaseTranscriptView),
                        DispatcherPriority.Background);
                }
            }
            catch
            {
                ShowTemporaryMessage("Failed to copy selection");
            }
        }

        private void TranscriptionScrollViewer_PreviewMouseLeftButtonDown(
            object sender,
            MouseButtonEventArgs e)
        {
            if (isEditing)
                return;

            transcriptPointerDown = true;
            HoldTranscriptView();
        }

        private void TranscriptionScrollViewer_PreviewMouseLeftButtonUp(
            object sender,
            MouseButtonEventArgs e)
        {
            transcriptPointerDown = false;
            if (!isEditing && FullTranscription.SelectionLength == 0 && IsTranscriptAtBottom())
                ReleaseTranscriptView();
        }

        private void TranscriptionScrollViewer_PreviewMouseWheel(
            object sender,
            MouseWheelEventArgs e)
        {
            if (!isEditing)
                HoldTranscriptView();
        }

        private void TranscriptionScrollViewer_ScrollChanged(
            object sender,
            ScrollChangedEventArgs e)
        {
            if (!isEditing && !isApplyingTranscriptView &&
                transcriptViewBuffer.IsHeld && !transcriptPointerDown &&
                FullTranscription.SelectionLength == 0 && IsTranscriptAtBottom())
                ReleaseTranscriptView();
        }

        private void TranscriptionScrollViewer_LostKeyboardFocus(
            object sender,
            KeyboardFocusChangedEventArgs e)
        {
            if (isEditing ||
                e.NewFocus is DependencyObject nextFocus &&
                IsDescendantOrSelf(nextFocus, TranscriptionScrollViewer))
                return;

            ReleaseTranscriptView();
        }

        private void CaptionPage_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (isEditing || e.OriginalSource is not DependencyObject source ||
                IsDescendantOrSelf(source, TranscriptionScrollViewer))
                return;

            ReleaseTranscriptView();
        }

        private void CaptionPage_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (!isEditing && e.Key == Key.Escape && transcriptViewBuffer.IsHeld)
            {
                ReleaseTranscriptView();
                e.Handled = true;
            }
        }

        private void OwnerWindow_Deactivated(object? sender, EventArgs e)
        {
            if (!isEditing)
                ReleaseTranscriptView();
        }

        private void HoldTranscriptView()
        {
            if (!isEditing)
                transcriptViewBuffer.Hold();
        }

        private void ReleaseTranscriptView()
        {
            if (isEditing || !transcriptViewBuffer.IsHeld)
                return;

            transcriptViewBuffer.Receive(
                Transcriber.Caption?.FullTranscriptionText ?? string.Empty);
            ApplyTranscriptView(transcriptViewBuffer.Release(), scrollToBottom: true);
        }

        private void ApplyTranscriptView(string text, bool scrollToBottom)
        {
            if (isEditing)
                return;

            isApplyingTranscriptView = true;
            try
            {
                if (!string.Equals(FullTranscription.Text, text, StringComparison.Ordinal))
                    FullTranscription.SetCurrentValue(TextBox.TextProperty, text);
            }
            finally
            {
                isApplyingTranscriptView = false;
            }

            if (scrollToBottom)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!isEditing && !transcriptViewBuffer.IsHeld)
                        TranscriptionScrollViewer.ScrollToBottom();
                }), DispatcherPriority.Background);
            }
        }

        private bool IsTranscriptAtBottom()
        {
            return TranscriptionScrollViewer.ScrollableHeight <= 0 ||
                TranscriptionScrollViewer.VerticalOffset >=
                    TranscriptionScrollViewer.ScrollableHeight - 0.5;
        }

        private static bool IsDescendantOrSelf(
            DependencyObject element,
            DependencyObject ancestor)
        {
            DependencyObject? current = element;
            while (current != null)
            {
                if (ReferenceEquals(current, ancestor))
                    return true;
                current = current is FrameworkContentElement contentElement
                    ? contentElement.Parent
                    : VisualTreeHelper.GetParent(current);
            }
            return false;
        }

        private async void ApplyEditButton_Click(object sender, RoutedEventArgs e)
        {
            if (!isEditing)
                return;

            string editedText = FullTranscription.Text;
            try
            {
                await Task.Run(() => Transcriber.ApplyEditedTranscript(editedText));
                ExitEditMode(restoreOriginal: false);
                ShowTemporaryMessage("Edits saved");
            }
            catch (Exception exception)
            {
                RecordingStatusText.Text = $"Unable to apply edits: {exception.Message}";
            }
        }

        private void CancelEditButton_Click(object sender, RoutedEventArgs e)
        {
            if (isEditing)
                ExitEditMode(restoreOriginal: true);
        }

        private async void SaveAsButton_Click(object sender, RoutedEventArgs e)
        {
            if (isEditing ||
                Transcriber.CurrentRecordingState is not
                    (RecordingState.Recording or RecordingState.Paused))
                return;

            string? currentPath = Transcriber.CurrentTranscriptFile;
            var dialog = new SaveFileDialog
            {
                AddExtension = true,
                CheckPathExists = true,
                DefaultExt = ".txt",
                Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*",
                InitialDirectory = AppPaths.TranscriptsDirectory,
                FileName = string.IsNullOrEmpty(currentPath)
                    ? $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_transcript.txt"
                    : Path.GetFileName(currentPath),
                OverwritePrompt = true,
                Title = "Save transcript as"
            };

            if (dialog.ShowDialog() != true)
                return;

            await RunRecordingCommand(
                () => Transcriber.StopRecordingAs(dialog.FileName),
                "Unable to save transcript");
            if (Transcriber.CurrentRecordingState == RecordingState.Stopped)
                rawLogRequested = false;
            RefreshRecordingControls();
        }

        private void OpenResultsButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.TranscriptsDirectory);
                Process.Start(new ProcessStartInfo
                {
                    FileName = AppPaths.TranscriptsDirectory,
                    UseShellExecute = true
                });
            }
            catch (Exception exception)
            {
                RecordingStatusText.Text =
                    $"Unable to open Results_txt: {exception.Message}";
            }
        }

        private void ExitEditMode(bool restoreOriginal)
        {
            isEditing = false;
            FullTranscription.IsReadOnly = true;
            string displayedText = restoreOriginal
                ? editOriginalText
                : Transcriber.Caption?.FullTranscriptionText ?? string.Empty;
            transcriptViewBuffer.Reset(displayedText);
            isApplyingTranscriptView = true;
            FullTranscription.SetCurrentValue(TextBox.TextProperty, displayedText);
            isApplyingTranscriptView = false;
            ResetEditHistory();
            editOriginalText = string.Empty;
            RefreshRecordingControls();
        }

        private void ResetEditHistory()
        {
            int undoLimit = FullTranscription.UndoLimit;
            FullTranscription.UndoLimit = 0;
            FullTranscription.UndoLimit = undoLimit > 0 ? undoLimit : 100;
            RefreshEditCommandStates();
        }

        private void RefreshEditCommandStates()
        {
            if (UndoButton != null)
                UndoButton.IsEnabled = isEditing && FullTranscription.CanUndo;
            if (RedoButton != null)
                RedoButton.IsEnabled = isEditing && FullTranscription.CanRedo;
        }

        private async void StartButton_Click(object sender, RoutedEventArgs e)
        {
            await RunRecordingCommand(
                () => Transcriber.StartRecording(rawLogRequested),
                "Unable to start recording");
        }

        private async void PauseButton_Click(object sender, RoutedEventArgs e)
        {
            await RunRecordingCommand(Transcriber.PauseRecording, "Unable to pause recording");
        }

        private async void ResumeButton_Click(object sender, RoutedEventArgs e)
        {
            await RunRecordingCommand(Transcriber.ResumeRecording, "Unable to resume recording");
        }

        private async void StopButton_Click(object sender, RoutedEventArgs e)
        {
            await RunRecordingCommand(Transcriber.StopRecording, "Unable to stop recording");
            if (Transcriber.CurrentRecordingState == RecordingState.Stopped)
                rawLogRequested = false;
            RefreshRecordingControls();
        }

        private void RawLogButton_Click(object sender, RoutedEventArgs e)
        {
            if (isEditing || Transcriber.CurrentRecordingState is not
                (RecordingState.Ready or RecordingState.Stopped))
                return;

            rawLogRequested = !rawLogRequested;
            RefreshRecordingControls();
        }

        private async Task RunRecordingCommand(Action command, string errorPrefix)
        {
            try
            {
                await Task.Run(command);
            }
            catch (Exception exception)
            {
                RecordingStatusText.Text = $"{errorPrefix}: {exception.Message}";
            }
            RefreshRecordingControls();
        }

        private void RecordingStateChanged()
        {
            Dispatcher.BeginInvoke(
                new Action(RefreshRecordingControls),
                DispatcherPriority.Normal);
        }

        private void RootNavigation_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            ConstrainToNavigationViewport(e.NewSize.Height);
        }

        private void ConstrainToNavigationViewport(double viewportHeight)
        {
            if (viewportHeight > 0)
                Height = viewportHeight;
        }

        private void RefreshRecordingControls()
        {
            RecordingState state = Transcriber.CurrentRecordingState;
            bool isStarting = state == RecordingState.Starting;

            StartButton.IsEnabled = !isEditing &&
                state is (RecordingState.Ready or RecordingState.Stopped);
            PauseButton.IsEnabled = !isEditing && state == RecordingState.Recording;
            ResumeButton.IsEnabled = !isEditing && state == RecordingState.Paused;
            StopButton.IsEnabled = !isEditing &&
                state is (RecordingState.Recording or RecordingState.Paused);
            RawLogButton.IsEnabled = !isEditing &&
                state is (RecordingState.Ready or RecordingState.Stopped);
            RawLogButton.Content = rawLogRequested ? "Raw Log: ON" : "Raw Log: OFF";
            if (rawLogRequested)
            {
                RawLogButton.Background =
                    new SolidColorBrush(Color.FromRgb(255, 193, 7));
                RawLogButton.Foreground = Brushes.Black;
            }
            else
            {
                RawLogButton.ClearValue(Control.BackgroundProperty);
                RawLogButton.ClearValue(Control.ForegroundProperty);
            }
            CopyButton.IsEnabled = !isStarting;
            ClearButton.IsEnabled = isEditing;
            EditButton.IsEnabled = !isEditing && state == RecordingState.Paused;
            UndoButton.IsEnabled = isEditing && FullTranscription.CanUndo;
            RedoButton.IsEnabled = isEditing && FullTranscription.CanRedo;
            SaveAsButton.IsEnabled = !isEditing &&
                state is (RecordingState.Recording or RecordingState.Paused);
            ApplyEditButton.Visibility = isEditing
                ? Visibility.Visible
                : Visibility.Collapsed;
            CancelEditButton.Visibility = isEditing
                ? Visibility.Visible
                : Visibility.Collapsed;
            FullTranscription.IsReadOnly = !isEditing;

            RecordingStatusText.Text = state switch
            {
                RecordingState.Ready => "READY — press Start Recording",
                RecordingState.Starting => "STARTING",
                RecordingState.Recording => "●  RECORDING",
                RecordingState.Paused => "PAUSED",
                RecordingState.Stopped => "RECORDED",
                _ => state.ToString()
            };
            RecordingStatusBanner.ToolTip = state == RecordingState.Paused
                ? "Live Captions remain active; text is not recorded"
                : null;

            if (state == RecordingState.Recording)
            {
                RecordingStatusBanner.Background =
                    new SolidColorBrush(Color.FromRgb(230, 0, 0));
                RecordingStatusText.Foreground = Brushes.White;
            }
            else if (state == RecordingState.Paused)
            {
                RecordingStatusBanner.Background =
                    new SolidColorBrush(Color.FromRgb(255, 193, 7));
                RecordingStatusText.Foreground = Brushes.Black;
            }
            else
            {
                RecordingStatusBanner.Background = Brushes.Transparent;
                RecordingStatusText.ClearValue(TextBlock.ForegroundProperty);
            }

            string? filePath = Transcriber.CurrentTranscriptFile;
            TranscriptFileText.Text = string.IsNullOrEmpty(filePath)
                ? "No transcript file yet"
                : Path.GetFileName(filePath);
            TranscriptFileText.ToolTip = filePath;
            OpenResultsButton.ToolTip = string.IsNullOrEmpty(filePath)
                ? AppPaths.TranscriptsDirectory
                : filePath;
        }

        private async void ShowTemporaryMessage(string message)
        {
            object? originalToolTip = CopyButton.ToolTip;
            CopyButton.ToolTip = message;
            await Task.Delay(1500);
            CopyButton.ToolTip = originalToolTip;
        }

        public void CollapseTranslatedCaption(bool isCollapsed)
        {
            // Not needed in transcription-only mode
        }


    }
}
