using System.Runtime.InteropServices;

namespace Luma.Windows.Hardware;

/// <summary>
/// Read only the embedded cabinet of the pinned MSI, without running MSI actions,
/// registering a product or requesting elevation. Only known file IDs get a target.
/// </summary>
internal static class EngineArchive
{
    internal static void Extract(FileStream lockedPackage, string folder,
        IReadOnlyDictionary<string, ComponentFile> files, CancellationToken token)
    {
        var cabinet = Path.Combine(folder, "payload.cab");
        try
        {
            CopyCabinet(lockedPackage.Name, cabinet, token);
            var pending = new HashSet<string>(files.Keys, StringComparer.Ordinal);
            Exception? failure = null;
            uint Visit(nint context, uint notification, nint first, nint second)
            {
                const uint abort = 0, copy = 1, skip = 2;
                try
                {
                    switch (notification)
                    {
                        case 0x10: return 0; // cabinet information
                        case 0x12: throw new InvalidDataException("不允许读取其他压缩包。");
                        case 0x13: // file extracted
                            int error = Marshal.ReadInt32(first, IntPtr.Size * 2);
                            if (error != 0) throw new IOException($"解压失败（{error}）。");
                            return 0;
                        case 0x11: // FILE_IN_CABINET_INFO_W
                            token.ThrowIfCancellationRequested();
                            var key = Marshal.PtrToStringUni(Marshal.ReadIntPtr(first)) ?? "";
                            if (key == "OpenRGB00_SVC") return skip; // duplicate service executable
                            if (!pending.Remove(key) || !files.TryGetValue(key, out var item) ||
                                Marshal.ReadInt32(first, IntPtr.Size) != item.Size)
                                throw new InvalidDataException("引擎文件清单不匹配。");
                            var path = Path.Combine(folder, item.Path.Replace('/', '\\'));
                            if (path.Length >= 260) throw new PathTooLongException("请把 Luma 放在较短的目录下。");
                            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                            // The WCHAR buffer follows one pointer, two DWORDs and three WORDs.
                            var target = (path + '\0').ToCharArray();
                            Marshal.Copy(target, 0, first + IntPtr.Size + 14, target.Length);
                            return copy;
                        default: return abort;
                    }
                }
                catch (Exception e)
                {
                    failure = e;
                    return notification == 0x11 ? abort : 13u;
                }
            }
            var ok = SetupIterateCabinetW(cabinet, 0, Visit, 0);
            if (failure != null) throw failure;
            if (!ok || pending.Count != 0) throw new IOException("无法完整解压引擎。可使用官方安装包或外部 SDK。");
        }
        finally { File.Delete(cabinet); }
    }

    private static void CopyCabinet(string file, string cabinet, CancellationToken token)
    {
        static void Check(uint code)
        {
            if (code != 0) throw new IOException($"无法只读访问 Windows 安装包（{code}）。");
        }
        uint db = 0, view = 0, row = 0;
        try
        {
            Check(MsiOpenDatabaseW(file, 0, out db)); // MSIDBOPEN_READONLY
            Check(MsiDatabaseOpenViewW(db, "SELECT `Data` FROM `_Streams` WHERE `Name`='openrgb.cab'", out view));
            Check(MsiViewExecute(view, 0));
            Check(MsiViewFetch(view, out row));
            using var output = new FileStream(cabinet, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var bytes = new byte[65536];
            while (true)
            {
                token.ThrowIfCancellationRequested();
                uint read = (uint)bytes.Length;
                Check(MsiRecordReadStream(row, 1, bytes, ref read));
                if (read == 0) break;
                if (output.Position + read > 32 * 1024 * 1024) throw new InvalidDataException("引擎资源过大。");
                output.Write(bytes, 0, (int)read);
            }
        }
        finally
        {
            if (row != 0) MsiCloseHandle(row);
            if (view != 0) MsiCloseHandle(view);
            if (db != 0) MsiCloseHandle(db);
        }
    }

    private delegate uint CabinetCallback(nint context, uint notification, nint first, nint second);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetupIterateCabinetW(string path, uint reserved, CabinetCallback callback, nint context);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiOpenDatabaseW(string path, nint mode, out uint db);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiDatabaseOpenViewW(uint db, string sql, out uint view);
    [DllImport("msi.dll")] private static extern uint MsiViewExecute(uint view, uint row);
    [DllImport("msi.dll")] private static extern uint MsiViewFetch(uint view, out uint row);
    [DllImport("msi.dll")] private static extern uint MsiRecordReadStream(uint row, uint field,
        [Out] byte[] buffer, ref uint length);
    [DllImport("msi.dll")] private static extern uint MsiCloseHandle(uint handle);
}
