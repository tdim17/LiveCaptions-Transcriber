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
        private int dragSelectionAnchor;
        private readonly DispatcherTimer selectionScrollTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };
        private bool rawLogRequested;
        private bool recordingCommandPending;
        private bool? manualCompactControls;
        private bool compactControlsUpdatePending;
        private double minimumExpandedViewport = 350;
        private TranscriptPosition? resizePosition;
        private bool isSearchOpen;
        private bool isSelectionCorrectionOpen;
        private bool replaceMode;
        private int transcriptRefreshPending;
        private readonly WheelLineAccumulator wheelLines = new();
        private double? wheelOffset;
        private int currentSearchMatch = -1;
        private string editOriginalText = string.Empty;
        private TranscriptPosition editOriginalPosition;
        private string selectionAnchorDocument = string.Empty;
        private int correctionSelectionStart = -1;
        private int correctionSelectionLength;
        private readonly List<int> searchMatches = new();
        public static CaptionPage Instance => instance;

        public CaptionPage()
        {
            InitializeComponent();
            RestoreMp3Bitrate();
            Mp3BitrateBox.SelectionChanged += Mp3BitrateChanged;
            DataContext = Transcriber.Caption;
            instance = this;
            FullTranscription.CommandBindings.Add(
                new CommandBinding(
                    ApplicationCommands.Copy,
                    FullTranscription_CopyExecuted,
                    FullTranscription_CopyCanExecute));
            PreviewMouseDown += CaptionPage_PreviewMouseDown;
            PreviewKeyDown += CaptionPage_PreviewKeyDown;
            selectionScrollTimer.Tick += ScrollWhileSelecting;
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
                EndSelectionDrag();
                Transcriber.Caption.PropertyChanged -= TranslatedChanged;
                Transcriber.RecordingStateChanged -= RecordingStateChanged;
                if (ownerWindow != null)
                {
                    ownerWindow.ClearJumpToEnd(this);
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
                {
                    if (IsTranscriptAtBottom() && Transcriber.CurrentRecordingState == RecordingState.Recording)
                        ApplyTranscriptView(latest, scrollToBottom: true);
                    else
                        ApplyTranscriptViewPreservingPosition(latest);
                }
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

            TranscriptPosition position = CaptureTranscriptPosition();
            string visibleText = FullTranscription.Text;
            editOriginalText = Transcriber.Caption?.FullTranscriptionText ?? visibleText;
            position = position.Map(index => TranscriptCorrectionService.MapChangedPosition(visibleText, editOriginalText, index));
            editOriginalPosition = position;
            CloseSearch(releaseView: false);
            transcriptViewBuffer.Reset(editOriginalText);
            ApplyTranscriptView(editOriginalText, scrollToBottom: false);
            FullTranscription.IsReadOnly = false;
            ResetEditHistory();
            isEditing = true;
            FullTranscription.Focus();
            RestoreTranscriptPosition(position);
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
            ownerWindow?.SetJumpToEnd(this);
        }

        private void FullTranscription_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control &&
                transcriptPointerDown && FullTranscription.SelectionLength > 0)
            {
                e.Handled = true;
                ApplicationCommands.Copy.Execute(null, FullTranscription);
                return;
            }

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

            TranscriptPosition position = CaptureTranscriptPosition();
            CloseSearch(releaseView: false);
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
            RestoreTranscriptPosition(position);
        }

        private void CloseSelectionCorrection(bool releaseView)
        {
            if (!isSelectionCorrectionOpen)
                return;

            TranscriptPosition position = CaptureTranscriptPosition();
            isSelectionCorrectionOpen = false;
            SelectionCorrectionPanel.Visibility = Visibility.Collapsed;
            selectionAnchorDocument = string.Empty;
            correctionSelectionStart = -1;
            correctionSelectionLength = 0;
            SelectedCorrectionText.Text = string.Empty;
            SelectionReplacementTextBox.Text = string.Empty;
            RestoreTranscriptPosition(position);
            if (releaseView)
            {
                string latest = Transcriber.Caption?.FullTranscriptionText ?? string.Empty;
                transcriptViewBuffer.Receive(latest);
                ApplyTranscriptViewPreservingPosition(latest);
                TryReleaseTranscriptView();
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
                ownerWindow?.ShowEditorNotice(
                    addToVocabulary
                        ? "Correction added to Vocabulary"
                        : "Selection corrected");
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

            TranscriptPosition position = CaptureTranscriptPosition();
            CloseSelectionCorrection(releaseView: false);
            isSearchOpen = true;
            replaceMode = showReplace;
            SearchPanel.Visibility = Visibility.Visible;
            ReplaceControls.Visibility = showReplace
                ? Visibility.Visible
                : Visibility.Collapsed;
            HoldTranscriptView();
            RefreshSearchResults();
            SearchTextBox.Focus();
            SearchTextBox.SelectAll();
            RestoreTranscriptPosition(position);
        }

        private void CloseSearch(bool releaseView = true)
        {
            if (!isSearchOpen)
                return;

            TranscriptPosition position = CaptureTranscriptPosition();
            isSearchOpen = false;
            replaceMode = false;
            SearchPanel.Visibility = Visibility.Collapsed;
            ReplaceControls.Visibility = Visibility.Collapsed;
            searchMatches.Clear();
            currentSearchMatch = -1;
            if (releaseView)
            {
                FullTranscription.Focus();
                RestoreTranscriptPosition(position);
                TryReleaseTranscriptView();
            }
        }

        private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (isSearchOpen)
                RefreshSearchResults();
        }

        private void RefreshSearchResults()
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
                : $"– / {searchMatches.Count}";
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
                ? (direction < 0 ? searchMatches.Count - 1 : 0)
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

            TranscriptPosition position = CaptureTranscriptPosition();
            replaceMode = !replaceMode;
            ReplaceControls.Visibility = replaceMode
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (replaceMode)
                ReplaceTextBox.Focus();
            RestoreTranscriptPosition(position);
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
                string before = FullTranscription.Text;
                TranscriptPosition position = CaptureTranscriptPosition();
                transcriptViewBuffer.Reset(latest);
                transcriptViewBuffer.Hold();
                ApplyTranscriptView(latest, scrollToBottom: false);
                RestoreTranscriptPosition(position.Map(index =>
                    TranscriptCorrectionService.MapReplacementPosition(before, find, replacement, index)));
                RefreshSearchResults();
                ownerWindow?.ShowEditorNotice($"Replaced {replacements} occurrence(s)");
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
                ownerWindow?.ShowEditorNotice("Added to Vocabulary");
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
            if (e.OriginalSource is not DependencyObject source ||
                !IsDescendantOrSelf(source, FullTranscription))
                return;

            transcriptPointerDown = true;
            ownerWindow?.SetJumpToEnd(this);
            dragSelectionAnchor = Math.Max(0,
                FullTranscription.GetCharacterIndexFromPoint(e.GetPosition(FullTranscription), true));
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                dragSelectionAnchor = FullTranscription.CaretIndex;
            HoldTranscriptView();
        }

        private void TranscriptionScrollViewer_PreviewMouseLeftButtonUp(
            object sender,
            MouseButtonEventArgs e)
        {
            EndSelectionDrag();
            if (!isEditing && FullTranscription.SelectionLength == 0 && IsTranscriptAtBottom())
                TryReleaseTranscriptView();
        }

        private void TranscriptionScrollViewer_LostMouseCapture(
            object sender,
            MouseEventArgs e)
        {
            EndSelectionDrag();
        }

        private void TranscriptionScrollViewer_PreviewMouseMove(
            object sender,
            MouseEventArgs e)
        {
            if (!transcriptPointerDown)
                return;

            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndSelectionDrag();
                return;
            }

            Point position = e.GetPosition(TranscriptionScrollViewer);
            if (position.Y < 0 || position.Y >= TranscriptionScrollViewer.ViewportHeight)
                selectionScrollTimer.Start();
            else
                selectionScrollTimer.Stop();
        }

        private void EndSelectionDrag()
        {
            transcriptPointerDown = false;
            selectionScrollTimer.Stop();
            ownerWindow?.SetJumpToEnd(this);
        }

        private void ScrollWhileSelecting(object? sender, EventArgs e)
        {
            if (!transcriptPointerDown || Mouse.LeftButton != MouseButtonState.Pressed)
            {
                EndSelectionDrag();
                return;
            }

            Point pointer = Mouse.GetPosition(TranscriptionScrollViewer);
            double height = TranscriptionScrollViewer.ViewportHeight;
            if (height <= 0 || (pointer.Y >= 0 && pointer.Y < height))
            {
                selectionScrollTimer.Stop();
                return;
            }

            bool up = pointer.Y < 0;
            TranscriptionScrollViewer.ScrollToVerticalOffset(
                TranscriptionScrollViewer.VerticalOffset + (up ? -18 : 18));
            TranscriptionScrollViewer.UpdateLayout();
            var edge = new Point(Math.Clamp(pointer.X, 1,
                Math.Max(1, TranscriptionScrollViewer.ViewportWidth - 1)), up ? 1 : Math.Max(1, height - 1));
            int index = FullTranscription.GetCharacterIndexFromPoint(
                TranscriptionScrollViewer.TranslatePoint(edge, FullTranscription), true);
            if (index >= 0)
            {
                if (!up && IsTranscriptAtBottom())
                    index = FullTranscription.Text.Length;
                if (up && TranscriptionScrollViewer.VerticalOffset <= 0)
                    index = 0;
                FullTranscription.Select(Math.Min(index, dragSelectionAnchor), Math.Abs(index - dragSelectionAnchor));
            }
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
                TryReleaseTranscriptView();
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

            TryReleaseTranscriptView();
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

            TryReleaseTranscriptView();
        }

        private void CaptionPage_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            ModifierKeys modifiers = Keyboard.Modifiers;
            if (isSearchOpen && e.Key == Key.Enter &&
                e.OriginalSource is DependencyObject focus && IsDescendantOrSelf(focus, SearchPanel))
            {
                e.Handled = true;
                return;
            }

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
                if (!transcriptPointerDown && FullTranscription.SelectionLength > 0 &&
                    FullTranscription.IsKeyboardFocusWithin)
                {
                    TranscriptPosition position = CaptureTranscriptPosition();
                    int caret = FullTranscription.CaretIndex;
                    RestoreTranscriptPosition(position with { Start = caret, End = caret });
                }
                TryReleaseTranscriptView();
                e.Handled = true;
            }
        }

        private void OwnerWindow_Deactivated(object? sender, EventArgs e)
        {
            ResetWheelInput(sender, e);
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

        private void TryReleaseTranscriptView()
        {
            if (isEditing || isSearchOpen || isSelectionCorrectionOpen ||
                transcriptPointerDown || FullTranscription.SelectionLength > 0 ||
                !transcriptViewBuffer.IsHeld)
                return;

            transcriptViewBuffer.Receive(
                Transcriber.Caption?.FullTranscriptionText ?? string.Empty);
            string text = transcriptViewBuffer.Release();
            if (IsTranscriptAtBottom() && Transcriber.CurrentRecordingState == RecordingState.Recording)
                ApplyTranscriptView(text, scrollToBottom: true);
            else
                ApplyTranscriptViewPreservingPosition(text);
        }

        internal bool CanJumpToEnd => IsLoaded && !isEditing && !transcriptPointerDown &&
            FullTranscription.SelectionLength == 0 && FullTranscription.Text.Length > 0;

        internal void JumpToEnd()
        {
            if (!CanJumpToEnd)
                return;

            if (isSearchOpen || isSelectionCorrectionOpen)
                TranscriptionScrollViewer.ScrollToBottom();
            else
            {
                transcriptViewBuffer.Receive(Transcriber.Caption?.FullTranscriptionText ?? string.Empty);
                ApplyTranscriptView(transcriptViewBuffer.Release(), scrollToBottom: true);
            }
        }

        private readonly record struct TranscriptPosition(int Start, int End, int TopCharacter, double TopInset, double Offset)
        {
            public TranscriptPosition Map(Func<int, int> map) =>
                this with { Start = map(Start), End = map(End), TopCharacter = map(TopCharacter) };
        }

        private TranscriptPosition CaptureTranscriptPosition()
        {
            Point top = TranscriptionScrollViewer.TranslatePoint(new Point(1, 1), FullTranscription);
            int character = Math.Max(0, FullTranscription.GetCharacterIndexFromPoint(top, true));
            Rect bounds = FullTranscription.GetRectFromCharacterIndex(character);
            return new TranscriptPosition(FullTranscription.SelectionStart,
                FullTranscription.SelectionStart + FullTranscription.SelectionLength,
                character, bounds.IsEmpty ? 0 : top.Y - bounds.Y, TranscriptionScrollViewer.VerticalOffset);
        }

        private void RestoreTranscriptPosition(TranscriptPosition position)
        {
            int length = FullTranscription.Text.Length;
            int start = Math.Clamp(position.Start, 0, length);
            int end = Math.Clamp(position.End, start, length);
            if (FullTranscription.SelectionStart != start || FullTranscription.SelectionLength != end - start)
                FullTranscription.Select(start, end - start);

            UpdateLayout();
            Rect top = FullTranscription.GetRectFromCharacterIndex(Math.Clamp(position.TopCharacter, 0, length));
            double offset = top.IsEmpty ? position.Offset :
                TranscriptionScrollViewer.VerticalOffset +
                FullTranscription.TranslatePoint(top.TopLeft, TranscriptionScrollViewer).Y + position.TopInset - 1;
            TranscriptionScrollViewer.ScrollToVerticalOffset(Math.Max(0, offset));
        }

        private void ApplyTranscriptViewPreservingPosition(string text)
        {
            if (isEditing || FullTranscription.Text == text)
                return;

            string before = FullTranscription.Text;
            TranscriptPosition position = CaptureTranscriptPosition();
            ApplyTranscriptView(text, scrollToBottom: false);
            RestoreTranscriptPosition(position.Map(index => TranscriptCorrectionService.MapChangedPosition(before, text, index)));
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
                    if (!isEditing && !transcriptViewBuffer.IsHeld && !transcriptPointerDown &&
                        FullTranscription.SelectionLength == 0)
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
            EndSelectionDrag();
            FullTranscription.ReleaseMouseCapture();
            TranscriptionScrollViewer.ReleaseMouseCapture();
            if (Mouse.Captured is DependencyObject captured &&
                IsDescendantOrSelf(captured, TranscriptionScrollViewer))
                Mouse.Capture(null);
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
                ownerWindow?.ShowEditorNotice("Edits saved");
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
            string before = FullTranscription.Text;
            TranscriptPosition position = restoreOriginal ? editOriginalPosition : CaptureTranscriptPosition();
            isEditing = false;
            FullTranscription.IsReadOnly = true;
            string displayedText = restoreOriginal
                ? editOriginalText
                : Transcriber.Caption?.FullTranscriptionText ?? string.Empty;
            transcriptViewBuffer.Reset(displayedText);
            isApplyingTranscriptView = true;
            if (before != displayedText)
                FullTranscription.SetCurrentValue(TextBox.TextProperty, displayedText);
            isApplyingTranscriptView = false;
            ResetEditHistory();
            editOriginalText = string.Empty;
            FullTranscription.Focus();
            RestoreTranscriptPosition(restoreOriginal ? position :
                position.Map(index => TranscriptCorrectionService.MapChangedPosition(before, displayedText, index)));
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
            int? bitrate = RecordMp3CheckBox.IsChecked == true &&
                Mp3BitrateBox.SelectedItem is ComboBoxItem item &&
                int.TryParse(item.Tag as string, out int selectedBitrate)
                    ? selectedBitrate
                    : null;
            await RunRecordingCommand(
                () => Transcriber.StartRecording(rawLogRequested, bitrate),
                "Unable to start recording");
        }

        private void Mp3OptionChanged(object sender, RoutedEventArgs e) => RefreshMp3Option();

        private void RestoreMp3Bitrate()
        {
            int bitrate = Transcriber.Setting?.Mp3BitrateKbps ?? 128;
            Mp3BitrateBox.SelectedItem = Mp3BitrateBox.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => int.TryParse(item.Tag as string, out int value) && value == bitrate)
                ?? Mp3BitrateBox.Items[2];
        }

        private void Mp3BitrateChanged(object sender, SelectionChangedEventArgs e)
        {
            if (Transcriber.Setting is not { } settings ||
                Mp3BitrateBox.SelectedItem is not ComboBoxItem item ||
                !int.TryParse(item.Tag as string, out int bitrate) || settings.Mp3BitrateKbps == bitrate)
                return;

            int previous = settings.Mp3BitrateKbps;
            settings.Mp3BitrateKbps = bitrate;
            try
            {
                settings.Save();
            }
            catch (Exception error)
            {
                settings.Mp3BitrateKbps = previous;
                RestoreMp3Bitrate();
                ownerWindow?.ShowSnackbar("Unable to save MP3 bitrate", error.Message, true);
            }
        }

        private void RefreshMp3Option()
        {
            if (Mp3BitrateBox != null)
                Mp3BitrateBox.IsEnabled = RecordMp3CheckBox.IsEnabled && RecordMp3CheckBox.IsChecked == true;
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
            if (recordingCommandPending)
                return;

            recordingCommandPending = true;
            RefreshRecordingControls();
            try
            {
                await Task.Run(command);
            }
            catch (Exception exception)
            {
                ownerWindow?.ShowSnackbar(errorPrefix, exception.Message, true);
            }
            finally
            {
                recordingCommandPending = false;
                RefreshRecordingControls();
            }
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
            {
                bool compact = CompactRecordingControls.Visibility == Visibility.Visible;
                if (IsLoaded && ActualHeight > 0 && DesiredCompactControls(viewportHeight, compact) != compact)
                    resizePosition ??= CaptureTranscriptPosition();
                Height = viewportHeight;
                UpdateCompactControls();
            }
        }

        internal void ToggleCompactControls()
        {
            if (Transcriber.CurrentRecordingState != RecordingState.Recording)
                return;

            manualCompactControls = CompactRecordingControls.Visibility != Visibility.Visible;
            UpdateCompactControls();
        }

        internal void UpdateCompactControls()
        {
            if (compactControlsUpdatePending || !IsLoaded)
                return;

            compactControlsUpdatePending = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                compactControlsUpdatePending = false;
                if (IsLoaded)
                    ApplyCompactControls();
            }));
        }

        private void ApplyCompactControls()
        {
            bool recording = Transcriber.CurrentRecordingState == RecordingState.Recording;
            bool compact = CompactRecordingControls.Visibility == Visibility.Visible;
            if (!recording)
                manualCompactControls = null;

            if (!compact && ExpandedRecordingControls.ActualHeight > 0)
            {
                // Leave room for Current, card margins and several transcript lines.
                minimumExpandedViewport = ExpandedRecordingControls.ActualHeight + 200;
            }

            bool shouldCompact = DesiredCompactControls(ActualHeight, compact);
            ownerWindow?.SetCompactControlsButton(recording, shouldCompact);
            TranscriptPosition? positionBeforeResize = resizePosition;
            resizePosition = null;
            if (shouldCompact == compact)
                return;

            bool followEnd = !transcriptViewBuffer.IsHeld && !transcriptPointerDown &&
                FullTranscription.SelectionLength == 0 && IsTranscriptAtBottom();
            TranscriptPosition position = positionBeforeResize ?? CaptureTranscriptPosition();
            bool wasApplying = isApplyingTranscriptView;
            isApplyingTranscriptView = true;
            try
            {
                ExpandedRecordingControls.Visibility = shouldCompact ? Visibility.Collapsed : Visibility.Visible;
                CompactRecordingControls.Visibility = shouldCompact ? Visibility.Visible : Visibility.Collapsed;
                if (followEnd)
                    TranscriptionScrollViewer.ScrollToBottom();
                else
                    RestoreTranscriptPosition(position);
            }
            finally
            {
                isApplyingTranscriptView = wasApplying;
            }
        }

        private bool DesiredCompactControls(double viewportHeight, bool compact) =>
            Transcriber.CurrentRecordingState == RecordingState.Recording &&
            (manualCompactControls ?? (Transcriber.Setting?.AutoCompactRecordingControls == true &&
                viewportHeight < minimumExpandedViewport + (compact ? 24 : 0)));

        private void RefreshRecordingControls()
        {
            ownerWindow?.SetJumpToEnd(this);
            RecordingState state = Transcriber.CurrentRecordingState;
            bool isStarting = state == RecordingState.Starting;

            StartButton.IsEnabled = !recordingCommandPending && !isEditing &&
                state is (RecordingState.Ready or RecordingState.Stopped);
            PauseButton.IsEnabled = !recordingCommandPending && !isEditing && state == RecordingState.Recording;
            CompactPauseButton.IsEnabled = PauseButton.IsEnabled;
            ResumeButton.IsEnabled = !recordingCommandPending && !isEditing && state == RecordingState.Paused;
            StopButton.IsEnabled = !recordingCommandPending && !isEditing &&
                state is (RecordingState.Recording or RecordingState.Paused);
            bool canToggleRawLog = !recordingCommandPending && !isEditing &&
                state is (RecordingState.Ready or RecordingState.Stopped);
            RecordMp3CheckBox.IsEnabled = canToggleRawLog;
            RefreshMp3Option();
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
            SaveAsButton.IsEnabled = !recordingCommandPending && !isEditing &&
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
                RecordingState.Finishing => "SAVING",
                RecordingState.Stopped => "FILE SAVED",
                _ => state.ToString()
            };
            RecordingStatusBanner.ToolTip = state == RecordingState.Paused
                ? "Live Captions remain active; the recording is paused"
                : null;
            RecordingStatusBanner.MinWidth = state == RecordingState.Paused ? 196 : 0;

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
            UpdateCompactControls();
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
