using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Luma.Windows.Services;

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput
    {
        public uint Size;
        public uint Tick;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInput input);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    internal static void Decorate(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        int corners = 2, dark = Theme.Dark ? 1 : 0;
        DwmSetWindowAttribute(handle, 33, ref corners, 4);
        DwmSetWindowAttribute(handle, 20, ref dark, 4);
    }

    // TickCount and LASTINPUTINFO are both modulo 2^32. Unsigned subtraction handles wraparound.
    internal static TimeSpan GetIdle()
    {
        var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        if (!GetLastInputInfo(ref input)) return TimeSpan.Zero;
        var elapsed = unchecked((uint)Environment.TickCount - input.Tick);
        return elapsed > int.MaxValue ? TimeSpan.Zero : TimeSpan.FromMilliseconds(elapsed);
    }
}
