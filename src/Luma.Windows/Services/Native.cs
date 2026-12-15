using System.Runtime.InteropServices;
using System.Windows.Interop;
using Microsoft.Win32;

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

internal static class Startup
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "LumaRGB";
    internal static string Command(string path) => $"\"{path}\" --tray";

    public static bool Enabled
    {
        get
        {
            if (DesktopPackage.Installed) return false;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(Key);
                return string.Equals(key?.GetValue(Name) as string, Command(Environment.ProcessPath!),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { return false; }
        }
        set
        {
            if (DesktopPackage.Installed) throw new IOException("请在 Windows 启动应用中管理商店版。");
            var path = Environment.ProcessPath ?? throw new IOException("找不到启动程序。");
            if (Path.GetFileName(path).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
                throw new IOException("请使用 Luma.exe 设置开机自启。");
            using var key = Registry.CurrentUser.CreateSubKey(Key, writable: true);
            if (value) key.SetValue(Name, Command(path));
            else key.DeleteValue(Name, throwOnMissingValue: false);
        }
    }
}
