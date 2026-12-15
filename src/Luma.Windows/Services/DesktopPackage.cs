using System.Runtime.InteropServices;

namespace Luma.Windows.Services;

/// <summary>The Store package contains the same self-contained executable as the portable ZIP.</summary>
internal static class DesktopPackage
{
    internal static bool Installed { get; } = Detect();

    private static bool Detect()
    {
        // A launcher may itself have package identity. Use package-specific behavior
        // only when the running desktop binary is actually installed at the package root.
        uint length = 0;
        if (GetCurrentPackagePath(ref length, null) != 122 || length is < 2 or > 32768) return false;
        var path = new char[length];
        return GetCurrentPackagePath(ref length, path) == 0 && length > 1 &&
            InPackage(new string(path, 0, (int)length - 1), AppContext.BaseDirectory);
    }

    internal static bool InPackage(string path, string app) =>
        Path.IsPathFullyQualified(path) && Path.IsPathFullyQualified(app) &&
        string.Equals(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(app),
            StringComparison.OrdinalIgnoreCase);

    internal static SettingsStore OpenSettings()
    {
        if (!Installed) return SettingsStore.ForUser();
        // KF_FLAG_FORCE_PACKAGE_REDIRECTION resolves to ApplicationData.LocalFolder.
        // The package installation directory is read-only and must never be used for Data.
        var id = new Guid("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");
        var status = SHGetKnownFolderPath(in id, 0x20000, 0, out var path);
        try
        {
            var local = status == 0 ? Marshal.PtrToStringUni(path) : null;
            if (!string.IsNullOrEmpty(local) && Path.IsPathFullyQualified(local))
                return new SettingsStore(Path.Combine(local, "LumaRGB"));
            return new SettingsStore(Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData), "LumaRGB.Store"));
        }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackagePath(ref uint length, [Out] char[]? path);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);
}
