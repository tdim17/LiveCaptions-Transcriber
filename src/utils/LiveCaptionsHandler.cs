using System.Diagnostics;
using System.Windows.Automation;
using Microsoft.Win32;

namespace LiveCaptionsTranscriber.utils
{
    public static class LiveCaptionsHandler
    {
        public static readonly string PROCESS_NAME = "LiveCaptions";

        private const int MenuElementTimeoutMilliseconds = 1500;

        private static AutomationElement? captionsTextBlock = null;

        public static AutomationElement LaunchLiveCaptions()
        {
            // Init
            captionsTextBlock = null;
            KillAllProcessesByPName(PROCESS_NAME);
            var process = Process.Start(PROCESS_NAME);

            // Search for window
            AutomationElement? window = null;
            for (int attemptCount = 0;
                 window == null || window.Current.ClassName.CompareTo("LiveCaptionsDesktopWindow") != 0;
                 attemptCount++)
            {
                window = FindWindowByPId(process.Id);
                if (attemptCount > 10000)
                    throw new Exception("Failed to launch LiveCaptions!");
            }

            return window;
        }

        public static void KillLiveCaptions(AutomationElement window)
        {
            captionsTextBlock = null;
            // Search for process
            nint hWnd = new nint((long)window.Current.NativeWindowHandle);
            WindowsAPI.GetWindowThreadProcessId(hWnd, out int processId);
            var process = Process.GetProcessById(processId);

            // Kill process
            process.Kill();
            process.WaitForExit();
        }

        public static void HideLiveCaptions(AutomationElement window)
        {
            nint hWnd = new nint((long)window.Current.NativeWindowHandle);
            int exStyle = WindowsAPI.GetWindowLong(hWnd, WindowsAPI.GWL_EXSTYLE);

            WindowsAPI.ShowWindow(hWnd, WindowsAPI.SW_MINIMIZE);
            WindowsAPI.SetWindowLong(hWnd, WindowsAPI.GWL_EXSTYLE, exStyle | WindowsAPI.WS_EX_TOOLWINDOW);
        }

        public static void RestoreLiveCaptions(AutomationElement window)
        {
            nint hWnd = new nint((long)window.Current.NativeWindowHandle);
            int exStyle = WindowsAPI.GetWindowLong(hWnd, WindowsAPI.GWL_EXSTYLE);

            WindowsAPI.SetWindowLong(hWnd, WindowsAPI.GWL_EXSTYLE, exStyle & ~WindowsAPI.WS_EX_TOOLWINDOW);
            WindowsAPI.ShowWindow(hWnd, WindowsAPI.SW_RESTORE);
            WindowsAPI.SetForegroundWindow(hWnd);
        }

        public static void FixLiveCaptions(AutomationElement window)
        {
            nint hWnd = new nint((long)window.Current.NativeWindowHandle);

            RECT rect;
            if (!WindowsAPI.GetWindowRect(hWnd, out rect))
                throw new Exception("Unable to get the window rectangle of LiveCaptions!");
            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;
            int x = rect.Left;
            int y = rect.Top;

            bool isSuccess = true;
            if (x < 0 || y < 0 || width < 100 || height < 100)
                isSuccess = WindowsAPI.MoveWindow(hWnd, 800, 600, 600, 200, true);
            if (!isSuccess)
                throw new Exception("Failed to fix LiveCaptions!");
        }

        public static string GetCaptions(AutomationElement window)
        {
            if (captionsTextBlock == null)
                captionsTextBlock = FindElementByAId(window, "CaptionsTextBlock");
            try
            {
                return captionsTextBlock?.Current.Name ?? string.Empty;
            }
            catch (ElementNotAvailableException)
            {
                captionsTextBlock = null;
                throw;
            }
        }

        private static AutomationElement FindWindowByPId(int processId)
        {
            var condition = new PropertyCondition(AutomationElement.ProcessIdProperty, processId);
            return AutomationElement.RootElement.FindFirst(TreeScope.Children, condition);
        }

        public static AutomationElement? FindElementByAId(
            AutomationElement window, string automationId, CancellationToken token = default)
        {
            try
            {
                PropertyCondition condition = new PropertyCondition(
                    AutomationElement.AutomationIdProperty, automationId);
                return window.FindFirst(TreeScope.Descendants, condition);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (NullReferenceException)
            {
                return null;
            }
        }

        public static void PrintAllElementsAId(AutomationElement window)
        {
            var treeWalker = TreeWalker.RawViewWalker;
            var stack = new Stack<AutomationElement>();
            stack.Push(window);

            while (stack.Count > 0)
            {
                var element = stack.Pop();
                if (!string.IsNullOrEmpty(element.Current.AutomationId))
                    Console.WriteLine(element.Current.AutomationId);

                var child = treeWalker.GetFirstChild(element);
                while (child != null)
                {
                    stack.Push(child);
                    child = treeWalker.GetNextSibling(child);
                }
            }
        }

        public static bool ClickSettingsButton(AutomationElement window)
        {
            var settingsButton = FindElementByAId(window, "SettingsButton");
            if (settingsButton != null)
            {
                var invokePattern = settingsButton.GetCurrentPattern(InvokePattern.Pattern) as InvokePattern;
                if (invokePattern != null)
                {
                    invokePattern.Invoke();
                    return true;
                }
            }
            return false;
        }

        public static bool? ReadMicrophoneAudioPreference()
        {
            try
            {
                // Current Windows builds store independent system-audio and microphone flags.
                object? value = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\LiveCaptions\UI",
                    "AudioCaptureMode", null);
                return value is int mode && mode is >= 0 and <= 3 ? (mode & 2) != 0 : null;
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
            {
                return null;
            }
        }

        public static bool ChangeMicrophoneAudio(AutomationElement window, bool? enable = null)
        {
            nint handle = new nint(window.Current.NativeWindowHandle);
            bool reveal = WindowsAPI.IsIconic(handle) || !WindowsAPI.IsWindowVisible(handle);
            try
            {
                window = ShowSettings(window);
                AutomationElement microphoneItem = OpenMicrophoneItem(window);
                bool current = ReadToggleState(microphoneItem);
                bool desired = enable ?? !current;
                if (desired == current)
                    return current;

                bool? previousPreference = ReadMicrophoneAudioPreference();
                SetToggleState(microphoneItem, desired);
                if (previousPreference == current &&
                    SpinWaitFor(() => ReadMicrophoneAudioPreference() == desired))
                    return desired;

                // On older builds, the menu item is the source of truth. It can be recreated by a toggle.
                bool confirmed;
                try { confirmed = ReadToggleState(microphoneItem); }
                catch (ElementNotAvailableException)
                {
                    OpenSettingsMenu(window);
                    confirmed = ReadToggleState(OpenMicrophoneItem(window));
                }

                if (confirmed != desired || ReadMicrophoneAudioPreference() == !desired)
                    throw new InvalidOperationException("Windows Live Captions did not confirm the new microphone state.");
                return confirmed;
            }
            finally
            {
                if (reveal)
                    HideSettingsWindow(handle);
            }
        }

        public static AutomationElement ShowSettings(AutomationElement window)
        {
            nint handle = new nint(window.Current.NativeWindowHandle);
            int style = WindowsAPI.GetWindowLong(handle, WindowsAPI.GWL_EXSTYLE);
            WindowsAPI.SetWindowLong(handle, WindowsAPI.GWL_EXSTYLE, style & ~WindowsAPI.WS_EX_TOOLWINDOW);
            if (WindowsAPI.IsIconic(handle) || !WindowsAPI.IsWindowVisible(handle))
                WindowsAPI.ShowWindowAsync(handle, WindowsAPI.SW_RESTORE);

            if (!SpinWaitFor(() => WindowsAPI.IsWindowVisible(handle) && !WindowsAPI.IsIconic(handle)))
                throw new InvalidOperationException("The Windows Live Captions window did not finish restoring.");

            WindowsAPI.SetForegroundWindow(handle);
            AutomationElement restoredWindow = AutomationElement.FromHandle(handle);
            OpenSettingsMenu(restoredWindow);
            return restoredWindow;
        }

        public static void HideSettingsWindow(nint handle)
        {
            int style = WindowsAPI.GetWindowLong(handle, WindowsAPI.GWL_EXSTYLE);
            WindowsAPI.ShowWindowAsync(handle, WindowsAPI.SW_MINIMIZE);
            WindowsAPI.SetWindowLong(handle, WindowsAPI.GWL_EXSTYLE, style | WindowsAPI.WS_EX_TOOLWINDOW);
        }

        public static void HideAfterSettingsClose(nint handle, CancellationToken token)
        {
            WindowsAPI.GetWindowThreadProcessId(handle, out int processId);
            if (processId == 0)
                return;

            try
            {
                AutomationElement window = AutomationElement.FromHandle(handle);
                bool seenMenu = false;
                var absent = Stopwatch.StartNew();
                while (!token.IsCancellationRequested && WindowsAPI.IsWindow(handle) && !WindowsAPI.IsIconic(handle))
                {
                    if (IsSettingsMenuVisible(window, processId, handle))
                    {
                        seenMenu = true;
                        absent.Restart();
                    }
                    else if (absent.ElapsedMilliseconds >= (seenMenu ? 250 : MenuElementTimeoutMilliseconds))
                    {
                        break;
                    }

                    if (token.WaitHandle.WaitOne(75))
                        break;
                }
            }
            catch (ElementNotAvailableException)
            {
                // Windows closed the captions UI while the menu was open.
            }
            finally
            {
                WindowsAPI.GetWindowThreadProcessId(handle, out int currentProcessId);
                if (currentProcessId == processId && WindowsAPI.IsWindow(handle) && !WindowsAPI.IsIconic(handle))
                    HideSettingsWindow(handle);
            }
        }

        private static bool IsSettingsMenuVisible(AutomationElement window, int processId, nint handle)
        {
            if (FindVisibleMenuElement(window, "SettingsMenuFlyout") != null)
                return true;

            var visibleMenu = new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Menu),
                new PropertyCondition(AutomationElement.IsOffscreenProperty, false));
            if (window.FindFirst(TreeScope.Descendants, visibleMenu) != null)
                return true;

            foreach (nint popupHandle in GetVisiblePopupHandles(processId, handle))
            {
                try
                {
                    if (AutomationElement.FromHandle(popupHandle)
                        .FindFirst(TreeScope.Element | TreeScope.Descendants, visibleMenu) != null)
                        return true;
                }
                catch (Exception error) when (error is ElementNotAvailableException or ArgumentException)
                {
                    // A submenu may close between enumeration and inspection.
                }
            }
            return false;
        }

        private static bool SpinWaitFor(Func<bool> condition)
        {
            var stopwatch = Stopwatch.StartNew();
            do
            {
                if (condition())
                    return true;
                Thread.Sleep(25);
            } while (stopwatch.ElapsedMilliseconds < MenuElementTimeoutMilliseconds);
            return false;
        }

        private static AutomationElement OpenMicrophoneItem(AutomationElement window)
        {
            AutomationElement microphoneMenu = WaitForElementByAId(
                window, "AudioSourceMenuFlyoutSubItem", "PreferencesButton");
            InvokeOrExpand(microphoneMenu);
            return WaitForElementByAId(window, "MicrophoneMenuFlyoutItem");
        }

        private static void OpenSettingsMenu(AutomationElement window)
        {
            if (FindVisibleMenuElement(window, "SettingsMenuFlyout") != null)
                return;

            AutomationElement? gear = null;
            if (!SpinWaitFor(() => (gear = FindElementByAId(window, "SettingsButton"))?.Current.IsEnabled == true))
                throw new InvalidOperationException("Windows Live Captions did not expose its Settings button.");
            InvokeOrExpand(gear!);
        }

        private static AutomationElement WaitForElementByAId(
            AutomationElement window,
            params string[] automationIds)
        {
            int processId = window.Current.ProcessId;
            nint windowHandle = new nint(window.Current.NativeWindowHandle);
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < MenuElementTimeoutMilliseconds)
            {
                // The flyout can have its own HWND. Filter by PID before making UIA calls.
                var roots = new List<AutomationElement> { window };
                foreach (nint handle in GetVisiblePopupHandles(processId, windowHandle))
                {
                    try
                    {
                        roots.Add(AutomationElement.FromHandle(handle));
                    }
                    catch (Exception error) when (error is ElementNotAvailableException or ArgumentException)
                    {
                        continue; // The popup closed before UI Automation could bind to it.
                    }
                }

                foreach (string automationId in automationIds)
                {
                    foreach (AutomationElement root in roots)
                    {
                        AutomationElement? element = FindVisibleMenuElement(root, automationId);
                        if (element != null)
                            return element;
                    }
                }
                Thread.Sleep(25);
            }

            throw new InvalidOperationException(
                $"Windows Live Captions control '{string.Join("' or '", automationIds)}' was not found.");
        }

        private static List<nint> GetVisiblePopupHandles(int processId, nint ownerHandle)
        {
            var handles = new List<nint>();
            WindowsAPI.EnumWindows((handle, _) =>
            {
                if (handle != ownerHandle && WindowsAPI.IsWindowVisible(handle))
                {
                    WindowsAPI.GetWindowThreadProcessId(handle, out int windowProcessId);
                    if (windowProcessId == processId)
                        handles.Add(handle);
                }

                return true;
            }, 0);
            return handles;
        }

        private static AutomationElement? FindVisibleMenuElement(AutomationElement root, string automationId)
        {
            try
            {
                var match = new AndCondition(
                    new PropertyCondition(AutomationElement.AutomationIdProperty, automationId),
                    new PropertyCondition(AutomationElement.IsOffscreenProperty, false));
                return root.FindFirst(TreeScope.Element | TreeScope.Descendants, match);
            }
            catch (ElementNotAvailableException)
            {
                return null;
            }
        }

        private static void InvokeOrExpand(AutomationElement element)
        {
            if (element.TryGetCurrentPattern(
                    ExpandCollapsePattern.Pattern,
                    out object? expandPatternObject) &&
                expandPatternObject is ExpandCollapsePattern expandPattern)
            {
                if (expandPattern.Current.ExpandCollapseState !=
                    ExpandCollapseState.Expanded)
                    expandPattern.Expand();
                return;
            }

            if (element.TryGetCurrentPattern(
                    InvokePattern.Pattern,
                    out object? invokePatternObject) &&
                invokePatternObject is InvokePattern invokePattern)
            {
                invokePattern.Invoke();
                return;
            }

            throw new InvalidOperationException(
                $"Windows Live Captions control '{element.Current.AutomationId}' cannot be invoked.");
        }

        private static void SetToggleState(AutomationElement element, bool enabled)
        {
            if (element.TryGetCurrentPattern(
                    TogglePattern.Pattern,
                    out object? togglePatternObject) &&
                togglePatternObject is TogglePattern togglePattern)
            {
                bool isEnabled = togglePattern.Current.ToggleState == ToggleState.On;
                if (isEnabled != enabled)
                    togglePattern.Toggle();
                return;
            }

            // Some Windows builds expose toggle menu items through InvokePattern
            // and SelectionItemPattern rather than TogglePattern.
            if (element.TryGetCurrentPattern(
                    SelectionItemPattern.Pattern,
                    out object? selectionPatternObject) &&
                selectionPatternObject is SelectionItemPattern selectionPattern)
            {
                bool isSelected = selectionPattern.Current.IsSelected;
                if (isSelected != enabled)
                    InvokeOrExpand(element);
                return;
            }

            throw new InvalidOperationException(
                $"Windows Live Captions control '{element.Current.AutomationId}' does not expose a toggle state.");
        }

        private static bool ReadToggleState(AutomationElement element)
        {
            if (element.TryGetCurrentPattern(TogglePattern.Pattern, out object? toggle) &&
                toggle is TogglePattern togglePattern)
                return togglePattern.Current.ToggleState == ToggleState.On;
            if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? selection) &&
                selection is SelectionItemPattern selectionPattern)
                return selectionPattern.Current.IsSelected;
            throw new InvalidOperationException("Windows Live Captions did not expose the microphone state.");
        }

        private static void KillAllProcessesByPName(string processName)
        {
            var processes = Process.GetProcessesByName(processName);
            if (processes.Length == 0)
                return;
            foreach (Process process in processes)
            {
                process.Kill();
                process.WaitForExit();
            }
        }
    }
}
