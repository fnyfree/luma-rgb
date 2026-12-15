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

    public static void WriteAtomic(string path, byte[] bytes, string? backup = null)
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
                try { File.Replace(temp, full, backup, ignoreMetadataErrors: true); }
                catch (IOException error) when ((error.HResult & 0xffff) is 1 or 50 or 120)
                {
                    // Removable volumes may support rename but not ReplaceFile.
                    WriteAtomic(backup, ReadLimited(full));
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

    private static DateTime SavedAt(string folder)
    {
        var path = Path.Combine(folder, "settings.json");
        try
        {
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : File.GetLastWriteTimeUtc(path + ".bak");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return DateTime.MinValue; }
    }

    public LoadResult Load()
    {
        HasData = false;
        _invalid.Clear();
        // A previous save may have switched locations. Never let an older copy silently win
        // just because access to the preferred directory was restored between launches.
        foreach (var folder in _folders.OrderByDescending(SavedAt))
        {
            var main = Path.Combine(folder, "settings.json");
            foreach (var path in new[] { main, main + ".bak" })
            {
                if (!File.Exists(path)) continue;
                HasData = true;
                try
                {
                    var saved = JsonSerializer.Deserialize<Preferences>(JsonFormat.ReadLimited(path), JsonFormat.Options)
                        ?? throw new InvalidDataException();
                    var valid = saved.Validate();
                    Folder = folder;
                    if (path != main) _invalid.Add(folder);
                    return new(valid, path != main ? "设置文件不可用，已从上一次备份恢复。" :
                        _invalid.Count != 0 ? "已从另一配置目录恢复设置。原文件仍保留。" : null);
                }
                catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException
                    or UnauthorizedAccessException or NotSupportedException)
                {
                    _invalid.Add(folder);
                }
            }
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
