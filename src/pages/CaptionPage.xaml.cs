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
        private bool isSearchOpen;
        private bool isSelectionCorrectionOpen;
        private bool replaceMode;
        private int transcriptRefreshPending;
        private readonly WheelLineAccumulator wheelLines = new();
        private double? wheelOffset;
        private int currentSearchMatch = -1;
        private string editOriginalText = string.Empty;
        private string selectionAnchorDocument = string.Empty;
        private int correctionSelectionStart = -1;
        private int correctionSelectionLength;
        private readonly List<int> searchMatches = new();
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
            TranscriptionScrollViewer.AddHandler(Mouse.MouseWheelEvent,
                new MouseWheelEventHandler(LogTranscriptMouseWheel), handledEventsToo: true);
            TranscriptionScrollViewer.AddHandler(ScrollViewer.ScrollChangedEvent,
                new ScrollChangedEventHandler(LogTranscriptScroll), handledEventsToo: true);

            Loaded += (s, e) =>
            {
                Transcriber.Caption.PropertyChanged += TranslatedChanged;
                Transcriber.RecordingStateChanged += RecordingStateChanged;
                ownerWindow = Window.GetWindow(this) as MainWindow;
                if (ownerWindow != null)
                {
                    ownerWindow.RootNavigation.SizeChanged += RootNavigation_SizeChanged;
                    ownerWindow.Deactivated += OwnerWindow_Deactivated;
                    ownerWindow.Activated += ResetWheelInput;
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
                    ownerWindow.Activated -= ResetWheelInput;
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
            if (isEditing)
                return;

            if (Transcriber.CurrentRecordingState == RecordingState.Recording)
            {
                OpenSelectionCorrection();
                return;
            }

            if (Transcriber.CurrentRecordingState is not
                (RecordingState.Paused or RecordingState.Stopped))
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

        private void SearchButton_Click(object sender, RoutedEventArgs e)
        {
            OpenSearch(showReplace: true);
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

        private void OpenSelectionCorrection()
        {
            if (Transcriber.CurrentRecordingState != RecordingState.Recording ||
                FullTranscription.SelectionLength <= 0)
                return;

            CloseSearch();
            selectionAnchorDocument = FullTranscription.Text;
            correctionSelectionStart = FullTranscription.SelectionStart;
            correctionSelectionLength = FullTranscription.SelectionLength;
            SelectedCorrectionText.Text = FullTranscription.SelectedText;
            SelectionReplacementTextBox.Text = FullTranscription.SelectedText;
            isSelectionCorrectionOpen = true;
            SelectionCorrectionPanel.Visibility = Visibility.Visible;
            HoldTranscriptView();
            SelectionReplacementTextBox.Focus();
            SelectionReplacementTextBox.SelectAll();
        }

        private void CloseSelectionCorrection(bool releaseView)
        {
            if (!isSelectionCorrectionOpen)
                return;

            isSelectionCorrectionOpen = false;
            SelectionCorrectionPanel.Visibility = Visibility.Collapsed;
            selectionAnchorDocument = string.Empty;
            correctionSelectionStart = -1;
            correctionSelectionLength = 0;
            SelectedCorrectionText.Text = string.Empty;
            SelectionReplacementTextBox.Text = string.Empty;
            if (releaseView)
            {
                FullTranscription.Select(0, 0);
                ReleaseTranscriptView();
            }
            RefreshRecordingControls();
        }

        private async Task ApplySelectionCorrection(bool addToVocabulary)
        {
            if (!isSelectionCorrectionOpen || correctionSelectionStart < 0 ||
                correctionSelectionLength <= 0)
                return;

            try
            {
                string replacement = SelectionReplacementTextBox.Text;
                await Task.Run(() => Transcriber.CorrectSelectedText(
                    selectionAnchorDocument,
                    correctionSelectionStart,
                    correctionSelectionLength,
                    replacement,
                    addToVocabulary));
                CloseSelectionCorrection(releaseView: true);
                ownerWindow?.ShowSnackbar(
                    addToVocabulary
                        ? "Correction added to Vocabulary"
                        : "Selection corrected",
                    addToVocabulary
                        ? "This occurrence was corrected; future captions will use the rule."
                        : "Only the selected occurrence was changed.");
            }
            catch (Exception exception)
            {
                ownerWindow?.ShowSnackbar(
                    "Unable to correct selection",
                    exception.Message,
                    true);
            }
        }

        private async void ReplaceSelectionButton_Click(
            object sender,
            RoutedEventArgs e) =>
            await ApplySelectionCorrection(addToVocabulary: false);

        private async void ReplaceSelectionAndAddVocabularyButton_Click(
            object sender,
            RoutedEventArgs e) =>
            await ApplySelectionCorrection(addToVocabulary: true);

        private void CloseSelectionCorrectionButton_Click(
            object sender,
            RoutedEventArgs e) =>
            CloseSelectionCorrection(releaseView: true);

        private async void SelectionReplacementTextBox_KeyDown(
            object sender,
            KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await ApplySelectionCorrection(addToVocabulary: false);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseSelectionCorrection(releaseView: true);
            }
        }

        private void OpenSearch(bool showReplace)
        {
            if (isEditing ||
                Transcriber.CurrentRecordingState is not
                    (RecordingState.Paused or RecordingState.Stopped))
                return;

            CloseSelectionCorrection(releaseView: false);
            isSearchOpen = true;
            replaceMode = showReplace;
            SearchPanel.Visibility = Visibility.Visible;
            ReplaceControls.Visibility = showReplace
                ? Visibility.Visible
                : Visibility.Collapsed;
            HoldTranscriptView();
            RefreshSearchResults(selectFirst: SearchTextBox.Text.Length > 0);
            SearchTextBox.Focus();
            SearchTextBox.SelectAll();
        }

        private void CloseSearch()
        {
            if (!isSearchOpen)
                return;

            isSearchOpen = false;
            replaceMode = false;
            SearchPanel.Visibility = Visibility.Collapsed;
            ReplaceControls.Visibility = Visibility.Collapsed;
            FullTranscription.Select(0, 0);
            searchMatches.Clear();
            currentSearchMatch = -1;
            ReleaseTranscriptView();
        }

        private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (isSearchOpen)
                RefreshSearchResults(selectFirst: true);
        }

        private void RefreshSearchResults(bool selectFirst)
        {
            searchMatches.Clear();
            currentSearchMatch = -1;
            string query = SearchTextBox.Text;
            if (!string.IsNullOrEmpty(query))
            {
                int position = 0;
                while (position <= FullTranscription.Text.Length - query.Length)
                {
                    int match = FullTranscription.Text.IndexOf(
                        query,
                        position,
                        StringComparison.OrdinalIgnoreCase);
                    if (match < 0)
                        break;
                    searchMatches.Add(match);
                    position = match + Math.Max(1, query.Length);
                }
            }

            SearchResultText.Text = searchMatches.Count == 0
                ? "0 / 0"
                : $"1 / {searchMatches.Count}";
            if (selectFirst && searchMatches.Count > 0)
            {
                currentSearchMatch = 0;
                SelectCurrentSearchMatch();
            }
        }

        private void SelectCurrentSearchMatch()
        {
            if (currentSearchMatch < 0 || currentSearchMatch >= searchMatches.Count)
                return;

            int start = searchMatches[currentSearchMatch];
            FullTranscription.Select(start, SearchTextBox.Text.Length);
            Rect matchBounds = FullTranscription.GetRectFromCharacterIndex(start);
            if (!matchBounds.IsEmpty)
                FullTranscription.BringIntoView(matchBounds);
            SearchResultText.Text =
                $"{currentSearchMatch + 1} / {searchMatches.Count}";
        }

        private void MoveToSearchMatch(int direction)
        {
            if (searchMatches.Count == 0)
                return;

            currentSearchMatch = currentSearchMatch < 0
                ? 0
                : (currentSearchMatch + direction + searchMatches.Count) %
                    searchMatches.Count;
            SelectCurrentSearchMatch();
        }

        private void PreviousMatchButton_Click(object sender, RoutedEventArgs e) =>
            MoveToSearchMatch(-1);

        private void NextMatchButton_Click(object sender, RoutedEventArgs e) =>
            MoveToSearchMatch(1);

        private void CloseSearchButton_Click(object sender, RoutedEventArgs e) =>
            CloseSearch();

        private void ToggleReplaceControlsButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (!isSearchOpen)
                return;

            replaceMode = !replaceMode;
            ReplaceControls.Visibility = replaceMode
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (replaceMode)
                ReplaceTextBox.Focus();
        }

        private async void ReplaceAllButton_Click(object sender, RoutedEventArgs e)
        {
            if (!replaceMode || isEditing ||
                Transcriber.CurrentRecordingState is not
                    (RecordingState.Paused or RecordingState.Stopped))
                return;

            string find = SearchTextBox.Text;
            if (string.IsNullOrWhiteSpace(find))
                return;
            string replacement = ReplaceTextBox.Text;

            try
            {
                int replacements = await Task.Run(() => Transcriber.ReplaceAllWhilePaused(
                    find,
                    replacement));
                if (replacements == 0)
                {
                    SearchResultText.Text = "0 / 0";
                    return;
                }

                string latest = Transcriber.Caption?.FullTranscriptionText ?? string.Empty;
                transcriptViewBuffer.Reset(latest);
                transcriptViewBuffer.Hold();
                ApplyTranscriptView(latest, scrollToBottom: false);
                RefreshSearchResults(selectFirst: true);
                ownerWindow?.ShowSnackbar(
                    "Replacement applied",
                    $"Replaced {replacements} occurrence(s)." );
            }
            catch (Exception exception)
            {
                ownerWindow?.ShowSnackbar(
                    "Unable to apply replacement",
                    exception.Message,
                    true);
            }
        }

        private async void AddVocabularyButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (!replaceMode || isEditing ||
                Transcriber.CurrentRecordingState is not
                    (RecordingState.Paused or RecordingState.Stopped))
                return;

            string find = SearchTextBox.Text;
            if (string.IsNullOrWhiteSpace(find))
                return;
            string replacement = ReplaceTextBox.Text;

            try
            {
                await Task.Run(() => Transcriber.AddVocabularyRule(
                    find,
                    replacement));
                ownerWindow?.ShowSnackbar(
                    "Added to Vocabulary",
                    "Future captions and future sessions will use this correction.");
            }
            catch (Exception exception)
            {
                ownerWindow?.ShowSnackbar(
                    "Unable to update Vocabulary",
                    exception.Message,
                    true);
            }
        }

        private void FullTranscription_SelectionChanged(
            object sender,
            RoutedEventArgs e)
        {
            if (!isEditing && !isApplyingTranscriptView &&
                FullTranscription.SelectionLength > 0)
                HoldTranscriptView();
            RefreshRecordingControls();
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

        private void TranscriptionScrollViewer_LostMouseCapture(
            object sender,
            MouseEventArgs e)
        {
            transcriptPointerDown = false;
        }

        private void TranscriptionScrollViewer_PreviewMouseMove(
            object sender,
            MouseEventArgs e)
        {
            if (isEditing || !transcriptPointerDown ||
                e.LeftButton != MouseButtonState.Pressed)
                return;

            Point position = e.GetPosition(TranscriptionScrollViewer);
            bool outside = position.X < 0 || position.Y < 0 ||
                position.X > TranscriptionScrollViewer.ActualWidth ||
                position.Y > TranscriptionScrollViewer.ActualHeight;
            if (!outside)
                return;

            transcriptPointerDown = false;
            FullTranscription.ReleaseMouseCapture();
            TranscriptionScrollViewer.ReleaseMouseCapture();
            Mouse.Capture(null);
            e.Handled = true;
        }

        private void TranscriptionScrollViewer_PreviewMouseWheel(
            object sender,
            MouseWheelEventArgs e)
        {
            if (ScrollDiagnosticLog.Enabled)
                ScrollDiagnosticLog.Record($"transcript-wheel-preview delta={e.Delta} inputTime={e.Timestamp} active={ownerWindow?.IsActive} textFocus={FullTranscription.IsKeyboardFocusWithin} editing={isEditing} recording={Transcriber.CurrentRecordingState} held={transcriptViewBuffer.IsHeld} selected={FullTranscription.SelectionLength > 0} offset={TranscriptionScrollViewer.VerticalOffset:F2} viewport={TranscriptionScrollViewer.ViewportHeight:F2} source={e.OriginalSource?.GetType().Name}");
            if (!isEditing)
                HoldTranscriptView();

            // WPF's default wheel handler can advance a full step for a fractional delta.
            e.Handled = true;
            int lines = wheelLines.Add(e.Delta);
            if (lines == 0)
                return;

            Rect firstCharacter = FullTranscription.GetRectFromCharacterIndex(0);
            double lineHeight = firstCharacter.IsEmpty || firstCharacter.Height <= 0
                ? FullTranscription.FontFamily.LineSpacing * FullTranscription.FontSize
                : firstCharacter.Height;
            wheelOffset = Math.Clamp(
                (wheelOffset ?? TranscriptionScrollViewer.VerticalOffset) - lines * lineHeight,
                0, TranscriptionScrollViewer.ScrollableHeight);
            TranscriptionScrollViewer.ScrollToVerticalOffset(wheelOffset.Value);
        }

        private void LogTranscriptMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (ScrollDiagnosticLog.Enabled)
                ScrollDiagnosticLog.Record($"transcript-wheel-route delta={e.Delta} inputTime={e.Timestamp} handled={e.Handled}");
        }

        private void LogTranscriptScroll(object sender, ScrollChangedEventArgs e)
        {
            if (!ScrollDiagnosticLog.Enabled || e.VerticalChange == 0)
                return;

            string source = ReferenceEquals(e.OriginalSource, TranscriptionScrollViewer)
                ? "transcript-scrollviewer"
                : "nested-scrollviewer";
            ScrollDiagnosticLog.Record($"transcript-scroll source={source} offset={e.VerticalOffset:F2} change={e.VerticalChange:F2} viewport={e.ViewportHeight:F2} extent={e.ExtentHeight:F2} viewportChange={e.ViewportHeightChange:F2} extentChange={e.ExtentHeightChange:F2}");
        }

        private void TranscriptionScrollViewer_ScrollChanged(
            object sender,
            ScrollChangedEventArgs e)
        {
            if (ReferenceEquals(e.OriginalSource, TranscriptionScrollViewer) &&
                wheelOffset is double requestedOffset &&
                (Math.Abs(requestedOffset - e.VerticalOffset) < 0.5 ||
                 e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0))
                wheelOffset = null;

            if (!isEditing && !isApplyingTranscriptView &&
                transcriptViewBuffer.IsHeld && !transcriptPointerDown &&
                FullTranscription.SelectionLength == 0 && IsTranscriptAtBottom())
                ReleaseTranscriptView();
        }

        private void TranscriptionScrollViewer_LostKeyboardFocus(
            object sender,
            KeyboardFocusChangedEventArgs e)
        {
            if (isEditing || transcriptPointerDown ||
                FullTranscription.SelectionLength > 0 ||
                e.NewFocus is DependencyObject nextFocus &&
                IsDescendantOrSelf(nextFocus, TranscriptionScrollViewer))
                return;

            ReleaseTranscriptView();
        }

        private void CaptionPage_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            ResetWheelInput(sender, e);
            if (isEditing || e.OriginalSource is not DependencyObject source ||
                IsDescendantOrSelf(source, TranscriptionScrollViewer) ||
                isSearchOpen && IsDescendantOrSelf(source, SearchPanel) ||
                isSelectionCorrectionOpen &&
                    IsDescendantOrSelf(source, SelectionCorrectionPanel) ||
                Transcriber.CurrentRecordingState == RecordingState.Recording &&
                    FullTranscription.SelectionLength > 0 &&
                    IsDescendantOrSelf(source, EditButton))
                return;

            ReleaseTranscriptView();
        }

        private void CaptionPage_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            ModifierKeys modifiers = Keyboard.Modifiers;
            if (e.Key == Key.F && modifiers == ModifierKeys.Control)
            {
                if (Transcriber.CurrentRecordingState is
                    RecordingState.Paused or RecordingState.Stopped)
                {
                    OpenSearch(showReplace: false);
                    e.Handled = true;
                }
                return;
            }
            if (e.Key == Key.H && modifiers == ModifierKeys.Control)
            {
                if (Transcriber.CurrentRecordingState is
                    RecordingState.Paused or RecordingState.Stopped)
                {
                    OpenSearch(showReplace: true);
                    e.Handled = true;
                }
                return;
            }
            if (isSearchOpen && e.Key == Key.Enter)
            {
                MoveToSearchMatch(
                    modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
                e.Handled = true;
                return;
            }
            if (isSearchOpen && e.Key == Key.Escape)
            {
                CloseSearch();
                e.Handled = true;
                return;
            }
            if (isSelectionCorrectionOpen && e.Key == Key.Escape)
            {
                CloseSelectionCorrection(releaseView: true);
                e.Handled = true;
                return;
            }
            if (!isEditing && e.Key == Key.Escape && transcriptViewBuffer.IsHeld)
            {
                ReleaseTranscriptView();
                e.Handled = true;
            }
        }

        private void OwnerWindow_Deactivated(object? sender, EventArgs e)
        {
            ResetWheelInput(sender, e);
            if (!isEditing && !isSearchOpen && !isSelectionCorrectionOpen)
                ReleaseTranscriptView();
        }

        private void ResetWheelInput(object? sender, EventArgs e)
        {
            wheelLines.Reset();
            wheelOffset = null;
        }

        private void HoldTranscriptView()
        {
            if (!isEditing)
                transcriptViewBuffer.Hold();
        }

        private void ReleaseTranscriptView()
        {
            if (isEditing || isSearchOpen || isSelectionCorrectionOpen ||
                !transcriptViewBuffer.IsHeld)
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

        public void PrepareForWindowDrag()
        {
            transcriptPointerDown = false;
            FullTranscription.ReleaseMouseCapture();
            TranscriptionScrollViewer.ReleaseMouseCapture();
            if (Mouse.Captured is DependencyObject captured &&
                IsDescendantOrSelf(captured, TranscriptionScrollViewer))
                Mouse.Capture(null);
        }

        public bool HasTranscriptMouseCapture()
        {
            return Mouse.Captured is DependencyObject captured &&
                IsDescendantOrSelf(captured, TranscriptionScrollViewer);
        }

        public bool IsPointerInsideTranscript()
        {
            Point position = Mouse.GetPosition(TranscriptionScrollViewer);
            return position.X >= 0 && position.Y >= 0 &&
                position.X <= TranscriptionScrollViewer.ActualWidth &&
                position.Y <= TranscriptionScrollViewer.ActualHeight;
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
                new Action(() =>
                {
                    RecordingState state = Transcriber.CurrentRecordingState;
                    if (isSelectionCorrectionOpen &&
                        state != RecordingState.Recording)
                        CloseSelectionCorrection(releaseView: true);
                    if (isSearchOpen && state is not
                        (RecordingState.Paused or RecordingState.Stopped))
                        CloseSearch();
                    RefreshRecordingControls();
                }),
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
            bool canToggleRawLog = !isEditing &&
                state is (RecordingState.Ready or RecordingState.Stopped);
            RawLogButton.IsEnabled = canToggleRawLog;
            RawLogButton.Content = rawLogRequested ? "Raw Log: ON" : "Raw Log: OFF";
            string rawLogStyleKey = rawLogRequested
                ? "RawLogOnButtonStyle"
                : "NeutralActionButtonStyle";
            if (RawLogButton.TryFindResource(rawLogStyleKey) is Style rawLogStyle)
                RawLogButton.Style = rawLogStyle;
            CopyButton.IsEnabled = !isStarting;
            ClearButton.IsEnabled = isEditing;
            EditButton.IsEnabled = !isEditing &&
                (state is RecordingState.Paused or RecordingState.Stopped ||
                 state == RecordingState.Recording &&
                    FullTranscription.SelectionLength > 0);
            EditButton.ToolTip = state == RecordingState.Recording
                ? "Correct selected text"
                : "Edit saved transcript";
            SearchButton.IsEnabled = !isEditing &&
                state is RecordingState.Paused or RecordingState.Stopped;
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
            ReplaceAllButton.IsEnabled = !isEditing &&
                state is RecordingState.Paused or RecordingState.Stopped;
            AddVocabularyButton.IsEnabled = !isEditing &&
                state is RecordingState.Paused or RecordingState.Stopped;

            RecordingStatusText.Text = state switch
            {
                RecordingState.Ready => "READY — press Start Recording",
                RecordingState.Starting => "STARTING",
                RecordingState.Recording => "●  RECORDING",
                RecordingState.Paused => "PAUSED",
                RecordingState.Stopped => "FILE SAVED",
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
