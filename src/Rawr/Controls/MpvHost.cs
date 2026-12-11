using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;

namespace Rawr.Controls;

public sealed class MpvHost : HwndHost
{
    private const string WindowClassName = "RawrVideoHost";
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPCHILDREN = 0x02000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const uint CS_DBLCLKS = 0x0008;
    private const int WM_DROPFILES = 0x0233;
    private const int BLACK_BRUSH = 4;
    private const int IDC_ARROW = 32512;
    private const int ERROR_CLASS_ALREADY_EXISTS = 1410;

    private static readonly object ClassLock = new();
    private static bool _classRegistered;

    public IntPtr VideoHandle { get; private set; }

    public event EventHandler? HandleCreated;

    public event EventHandler? VideoClicked;

    public event EventHandler? VideoDoubleClicked;

    public event EventHandler<string[]>? FilesDropped;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureWindowClass();
        var hwnd = CreateWindowExW(
            0, WindowClassName, string.Empty,
            WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
            0, 0, 16, 16, hwndParent.Handle, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
        if (hwnd == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());

        DragAcceptFiles(hwnd, true);
        VideoHandle = hwnd;
        Dispatcher.InvokeAsync(() => HandleCreated?.Invoke(this, EventArgs.Empty));
        return new HandleRef(this, hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        DestroyWindow(hwnd.Handle);
        VideoHandle = IntPtr.Zero;
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_LBUTTONDOWN:
                VideoClicked?.Invoke(this, EventArgs.Empty);
                handled = true;
                return IntPtr.Zero;
            case WM_LBUTTONDBLCLK:
                VideoDoubleClicked?.Invoke(this, EventArgs.Empty);
                handled = true;
                return IntPtr.Zero;
            case WM_DROPFILES:
                var files = ReadDroppedFiles(wParam);
                if (files.Length > 0) FilesDropped?.Invoke(this, files);
                handled = true;
                return IntPtr.Zero;
        }

        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    private static string[] ReadDroppedFiles(IntPtr hDrop)
    {
        try
        {
            var count = DragQueryFileW(hDrop, 0xFFFFFFFF, null, 0);
            var files = new string[count];
            for (uint i = 0; i < count; i++)
            {
                var length = DragQueryFileW(hDrop, i, null, 0);
                var sb = new StringBuilder((int)length + 1);
                DragQueryFileW(hDrop, i, sb, length + 1);
                files[i] = sb.ToString();
            }

            return files;
        }
        finally
        {
            DragFinish(hDrop);
        }
    }

    private static void EnsureWindowClass()
    {
        lock (ClassLock)
        {
            if (_classRegistered) return;

            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                style = CS_DBLCLKS,
                lpfnWndProc = GetProcAddress(GetModuleHandleW("user32.dll"), "DefWindowProcW"),
                hInstance = GetModuleHandleW(null),
                hCursor = LoadCursorW(IntPtr.Zero, IDC_ARROW),
                hbrBackground = GetStockObject(BLACK_BRUSH),
                lpszClassName = WindowClassName,
            };

            if (RegisterClassExW(ref wc) == 0)
            {
                var error = Marshal.GetLastWin32Error();
                if (error != ERROR_CLASS_ALREADY_EXISTS) throw new Win32Exception(error);
            }

            _classRegistered = true;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadCursorW(IntPtr instance, int cursorName);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int obj);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, BestFitMapping = false)]
    private static extern IntPtr GetProcAddress(IntPtr module, string procName);

    [DllImport("shell32.dll")]
    private static extern void DragAcceptFiles(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool accept);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(IntPtr hDrop, uint index, StringBuilder? file, uint length);

    [DllImport("shell32.dll")]
    private static extern void DragFinish(IntPtr hDrop);
}
