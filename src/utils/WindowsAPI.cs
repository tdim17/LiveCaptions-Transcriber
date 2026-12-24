using System.Runtime.InteropServices;

namespace LiveCaptionsTranscriber.utils
{
    public static class WindowsAPI
    {
        public const int GWL_EXSTYLE = -20;

        public const int WS_EX_TRANSPARENT = 0x00000020;
        public const int WS_EX_TOOLWINDOW = 0x00000080;

        public const int SW_MINIMIZE = 6;
        public const int SW_RESTORE = 9;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool ShowWindow(nint hWnd, int nCmdShow);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool ShowWindowAsync(nint hWnd, int nCmdShow);

        public delegate bool EnumWindowsCallback(nint hWnd, nint parameter);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsCallback callback, nint parameter);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(nint hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(nint hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindow(nint hWnd);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate nint WindowSubclass(nint hWnd, uint message, nint wParam, nint lParam, nuint id, nuint data);

        [DllImport("comctl32.dll")]
        public static extern bool SetWindowSubclass(nint hWnd, WindowSubclass callback, nuint id, nuint data);

        [DllImport("comctl32.dll")]
        public static extern bool RemoveWindowSubclass(nint hWnd, WindowSubclass callback, nuint id);

        [DllImport("comctl32.dll")]
        public static extern nint DefSubclassProc(nint hWnd, uint message, nint wParam, nint lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetWindowLong(nint hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int SetWindowLong(nint hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetWindowThreadProcessId(nint hWnd, out int lpdwProcessId);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetForegroundWindow(nint hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern nint FindWindow(string? className, string windowName);

        [DllImport("user32.dll")]
        public static extern bool FlashWindow(nint hWnd, bool invert);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool MoveWindow(
            nint hWnd,
            int X,
            int Y,
            int nWidth,
            int nHeight,
            bool bRepaint
        );

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
