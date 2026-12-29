using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace Luma.Core;

public static class JsonFormat
{
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        MaxDepth = 24,
        WriteIndented = true,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public const int MaxFileSize = 1_048_576;

    public static byte[] ReadLimited(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > MaxFileSize) throw new InvalidDataException("文件不能超过 1 MB。");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    internal delegate void ReplaceFile(string source, string destination, string backup);

    public static void WriteAtomic(string path, byte[] bytes, string? backup = null) =>
        WriteAtomic(path, bytes, backup, static (source, destination, saved) =>
            File.Replace(source, destination, saved, ignoreMetadataErrors: true));

    // The replace hook exists only so desktop-free checks can drive the removable-volume
    // fallback; production always passes File.Replace.
    internal static void WriteAtomic(string path, byte[] bytes, string? backup, ReplaceFile replace)
    {
        var full = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, $".luma-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(full) && backup != null)
            {
                try { replace(temp, full, backup); }
                catch (IOException error) when ((error.HResult & 0xffff) is 1 or 50 or 120)
                {
                    // Removable volumes may support rename but not ReplaceFile. The backup
                    // keeps the replaced file's timestamp: recovery picks the newest valid
                    // copy by write time, so it must never outrank the fresh main file.
                    // Stage and stamp the backup first; only when it is safely in place is
                    // the fresh main file published. A crash in between leaves the previous
                    // ranking intact instead of promoting the old backup.
                    var replaced = File.GetLastWriteTimeUtc(full);
                    var stale = Path.Combine(folder, $".luma-{Guid.NewGuid():N}.tmp");
                    try
                    {
                        using (var copy = new FileStream(stale, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            copy.Write(ReadLimited(full));
                        File.SetLastWriteTimeUtc(stale, replaced);
                        File.Move(stale, backup, overwrite: true);
                    }
                    finally
                    {
                        try { File.Delete(stale); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    }
                    File.Move(temp, full, overwrite: true);
                }
            }
            else
                File.Move(temp, full, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}

public readonly record struct LoadResult(Preferences Settings, string? Notice);

public sealed class SettingsStore
{
    private readonly string[] _folders;
    private readonly HashSet<string> _invalid = new(StringComparer.OrdinalIgnoreCase);
    public string Folder { get; private set; }
    public string FilePath => Path.Combine(Folder, "settings.json");
    public bool IsFallback => Folder != _folders[0];
    public bool HasData { get; private set; }
    // A migration hint from the selected file only, never used to start a process.
    internal bool LegacyEngineRequested { get; private set; }

    public SettingsStore(string folder, params string[] alternatives)
    {
        _folders = alternatives.Prepend(folder).Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (_folders.Length == 0) throw new ArgumentException("缺少配置路径。", nameof(folder));
        Folder = _folders[0];
    }

    public static SettingsStore ForUser()
    {
        static string Profile(Environment.SpecialFolder kind) =>
            Environment.GetFolderPath(kind, Environment.SpecialFolderOption.DoNotVerify) is { Length: > 0 } parent
                ? Path.Combine(parent, "LumaRGB") : "";
        return new(Profile(Environment.SpecialFolder.LocalApplicationData),
            Profile(Environment.SpecialFolder.ApplicationData), Path.Combine(AppContext.BaseDirectory, "Data"));
    }

    private readonly record struct Candidate(string Folder, string Path, bool Backup, DateTime Written, bool LegacyEngine);

    // Reads one file. An absent file returns no candidate and stays silent; a damaged
    // or unreadable one marks its directory, records its write time and lets the caller
    // try the next copy. Only a provably absent file counts as missing: a directory we
    // cannot see may still hold a real configuration, so an access failure is never a
    // first launch.
    private (Candidate? Found, Preferences? Settings) Resolve(string folder, string path, bool backup,
        List<DateTime> damaged)
    {
        DateTime written;
        try { written = File.GetLastWriteTimeUtc(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { written = DateTime.MinValue; }
        byte[] bytes;
        try { bytes = JsonFormat.ReadLimited(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (null, null); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException
            or InvalidDataException)
        {
            HasData = true;
            _invalid.Add(folder);
            damaged.Add(written);
            return (null, null);
        }
        HasData = true;
        try
        {
            var saved = JsonSerializer.Deserialize<Preferences>(bytes, JsonFormat.Options)
                ?? throw new InvalidDataException();
            return (new(folder, path, backup, written, saved.StartHardwareEngine), saved.Validate());
        }
        catch (Exception e) when (e is JsonException or InvalidDataException)
        {
            _invalid.Add(folder);
            damaged.Add(written);
            return (null, null);
        }
    }

    public LoadResult Load()
    {
        HasData = false;
        LegacyEngineRequested = false;
        _invalid.Clear();
        // A directory speaks through its main file first: only when the main cannot be
        // read or parsed does the same directory's backup step in. A 1.2.5 upgrade can
        // leave a freshly stamped backup of an older state beside a healthy main file,
        // so ranking the whole field by write time alone would resurrect that state.
        // Between directories the surviving candidates still compete by their own times.
        Candidate? best = null;
        Preferences? loaded = null;
        var damaged = new List<DateTime>();
        foreach (var folder in _folders)
        {
            var main = Path.Combine(folder, "settings.json");
            var (found, settings) = Resolve(folder, main, false, damaged);
            if (found == null) (found, settings) = Resolve(folder, main + ".bak", true, damaged);
            if (found is not { } candidate || best is { } prior && candidate.Written <= prior.Written) continue;
            best = candidate;
            loaded = settings;
        }
        if (best is { } winner && loaded is { } restored)
        {
            Folder = winner.Folder;
            LegacyEngineRequested = winner.LegacyEngine;
            if (winner.Backup) _invalid.Add(winner.Folder);
            // A damaged file may carry a later revocation. An unreadable timestamp
            // or a tie on a coarse filesystem cannot establish that it is older.
            // A demonstrably stale broken copy does not invalidate a healthy main.
            var recovery = winner.Backup ? "设置文件不可用，已从上一次备份恢复。" :
                damaged.Any(time => time == DateTime.MinValue || time >= winner.Written)
                    ? "已从另一配置目录恢复设置。原文件仍保留。" : null;
            if (recovery != null)
            {
                // Retain wiring, scenes and the effective MSI reservation. A stale
                // opt-in must not change which new interfaces are opened at login.
                if (restored.DirectUsb != UsbLighting.None)
                {
                    // On the legacy manual route, clearing SteelExtra alone would
                    // implicitly select a different family of receivers.
                    bool extraOnly = restored.Output == OutputKind.SteelSeries && !restored.DirectSteelSeries &&
                        (restored.DirectUsb & UsbLighting.SteelExtra) != 0;
                    restored = restored with
                    {
                        Output = extraOnly ? OutputKind.Preview : restored.Output,
                        DirectUsb = UsbLighting.None,
                        PreserveMsiBoard = restored.ReserveMsiForSdk
                    };
                    recovery += extraOnly ? "已切换到仅预览。请在「自动连接」中重新确认赛睿鼠标和 USB 直连。" :
                        "请重新确认 USB 直连。";
                }
                if (restored.Screen.DirectCpu)
                {
                    restored = restored with { Screen = restored.Screen with { DirectCpu = false } };
                    recovery += "请重新确认 CPU 测温直读。";
                }
                if (restored.WledAddress != null)
                {
                    restored = restored with { WledAddress = null };
                    recovery += "请重新确认 WLED 地址。";
                }
            }
            return new(restored, recovery);
        }
        return new(HasData ? new Preferences { Output = OutputKind.Preview } : new Preferences(),
            HasData ? "未能读取设置，已安全切换到仅预览。原文件会保留。" : null);
    }

    // The first write after recovery must not replace a healthy backup with damaged JSON.
    public void Save(Preferences settings)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(settings.Validate(), JsonFormat.Options);
        if (bytes.Length > JsonFormat.MaxFileSize) throw new InvalidDataException("设置超过了 1 MB。");
        var targets = _folders.OrderByDescending(p => p == Folder).ToArray();
        for (int i = 0; i < targets.Length; i++)
        {
            var folder = targets[i];
            var path = Path.Combine(folder, "settings.json");
            var backup = _invalid.Contains(folder) ? path + $".invalid-{Guid.NewGuid():N}" : path + ".bak";
            try { JsonFormat.WriteAtomic(path, bytes, backup); }
            catch (Exception e) when (i + 1 < targets.Length && e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            Folder = folder;
            HasData = true;
            _invalid.Remove(folder);
            return;
        }
    }
}
