using System.Runtime.InteropServices;

namespace Luma.Windows.Services;

/// <summary>Explorer owns visibility and pinning. Use a private, hidden top-level window
/// so we also hear TaskbarCreated when Explorer restarts. No periodic polling.</summary>
internal sealed class ShellIcon : IDisposable
{
    private const uint Callback = 0x8001, Id = 1;
    private const uint Add = 0, Modify = 1, Remove = 2, SetVersion = 4;
    private const uint Message = 1, Icon = 2, Tip = 4, State = 8, Info = 16, ShowTip = 128;
    private const uint Hidden = 1;
    private readonly uint _taskbar = RegisterWindowMessageW("TaskbarCreated");
    private readonly WindowProc _procedure;
    private nint _window, _icon;
    private bool _modern;
    internal int LastError { get; private set; }

    internal event Action? Selected, Middle, Recreated, SessionEnding;
    internal event Action<int, int>? Menu;

    internal ShellIcon()
    {
        _procedure = Handle;
        _window = CreateWindowExW(0x80, "STATIC", "Luma RGB notification", 0x80000000,
            0, 0, 0, 0, 0, 0, 0, 0);
        if (_window != 0 && !SetWindowSubclass(_window, _procedure, 1, 0))
        {
            DestroyWindow(_window);
            _window = 0;
        }
        if (Environment.ProcessPath is { } path &&
            Path.GetFileName(path).Equals("Luma.exe", StringComparison.OrdinalIgnoreCase))
            ExtractIconExW(path, 0, out _icon, 0, 1);
        if (_icon == 0) _icon = ResourceIcon();
    }

    // Test hosts do not carry Luma's native application icon.
    private static nint ResourceIcon()
    {
        using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Luma;component/Assets/Luma.ico"))!.Stream;
        using var original = new System.Drawing.Icon(stream, 32, 32);
        return CopyIcon(original.Handle);
    }

    private Data Item(uint flags) => new()
    {
        Size = (uint)Marshal.SizeOf<Data>(), Window = _window, Id = Id, Flags = flags,
        Callback = Callback, Icon = _icon, StateMask = Hidden
    };

    internal bool Register(string text)
    {
        LastError = 0;
        if (_window == 0 || _icon == 0) return false;
        var entry = Item(Message | Icon | State | Tip | ShowTip);
        entry.Tip = text;
        // A successful MODIFY confirms ownership without removing/reordering a pinned icon.
        if (!Shell_NotifyIconW(Modify, ref entry) && !Shell_NotifyIconW(Add, ref entry))
        {
            LastError = Marshal.GetLastWin32Error();
            return false;
        }
        entry.Version = 4;
        _modern = Shell_NotifyIconW(SetVersion, ref entry);
        return true;
    }

    internal bool Update(string text)
    {
        var entry = Item(Tip | ShowTip);
        entry.Tip = text;
        return _window != 0 && Shell_NotifyIconW(Modify, ref entry);
    }

    internal bool HasBounds()
    {
        var item = new Identifier { Size = (uint)Marshal.SizeOf<Identifier>(), Window = _window, Id = Id };
        return _window != 0 && Shell_NotifyIconGetRect(ref item, out var bounds) >= 0 &&
            bounds.Right > bounds.Left && bounds.Bottom > bounds.Top;
    }

    internal bool Balloon()
    {
        var entry = Item(Info);
        entry.Title = "Luma RGB 仍在运行";
        entry.Text = "单击托盘图标打开，右键可退出。若找不到，请展开任务栏右下角的隐藏图标，或重新打开 Luma。";
        return _window != 0 && Shell_NotifyIconW(Modify, ref entry);
    }

    private nint Handle(nint hwnd, uint message, nuint w, nint l, nuint id, nuint data)
    {
        // WM_QUERYENDSESSION reaches this hidden top-level window even when
        // no panel is open. Save on the owner's own dispatcher before logoff.
        if (message == 0x0011) SessionEnding?.Invoke();
        if (message == _taskbar && _taskbar != 0) Recreated?.Invoke();
        if (message != Callback) return DefSubclassProc(hwnd, message, w, l);
        var code = (uint)l & 0xffff;
        if (_modern ? code is 0x400 or 0x401 : code == 0x202) Selected?.Invoke();
        else if (code == 0x208) Middle?.Invoke();
        else if (code == (_modern ? 0x7b : 0x205))
        {
            var point = new Point { X = (short)w, Y = (short)(w >> 16) };
            if (!_modern || (point.X == -1 && point.Y == -1)) GetCursorPos(out point);
            SetForegroundWindow(hwnd);
            Menu?.Invoke(point.X, point.Y);
        }
        return 0;
    }

    public void Dispose()
    {
        if (_window != 0)
        {
            var entry = Item(0);
            Shell_NotifyIconW(Remove, ref entry);
            RemoveWindowSubclass(_window, _procedure, 1);
            DestroyWindow(_window);
            _window = 0;
        }
        if (_icon != 0) { DestroyIcon(_icon); _icon = 0; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Data
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? Text;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string? Title;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Identifier { public uint Size; public nint Window; public uint Id; public Guid Guid; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    private delegate nint WindowProc(nint hwnd, uint message, nuint w, nint l, nuint id, nuint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(uint ex, string type, string name, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] private static extern nint CopyIcon(nint icon);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint window, WindowProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint window, WindowProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint window, uint message, nuint w, nint l);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconExW(string file, int index, out nint large, nint small, uint count);
    [DllImport("shell32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool Shell_NotifyIconW(uint op, ref Data item);
    [DllImport("shell32.dll")] private static extern int Shell_NotifyIconGetRect(ref Identifier item, out Bounds bounds);
}
