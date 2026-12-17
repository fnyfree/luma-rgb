using System.Text;
using System.Text.Json;
using Luma.Core.Hardware;

namespace Luma.Windows.Services;

// Optional migration evidence. Only the current user's standard OpenRGB 1.1
// configuration is considered. Never select a profile, run a server, follow a
// path from JSON, or infer successful delivery from a saved layout.
internal static class SavedControllerLayout
{
    internal const int MaxBytes = 2 * 1024 * 1024;

    internal static string Read() => Read(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData,
        Environment.SpecialFolderOption.DoNotVerify));

    internal static string Read(string appData)
    {
        var layout = ReadLocal(appData, "Configuration.json", Describe);
        var settings = ReadLocal(appData, "OpenRGB.json", DescribeSettings);
        return layout.Length == 0 ? settings : settings.Length == 0 ? layout : layout + Environment.NewLine + settings;
    }

    private static string ReadLocal(string appData, string file, Func<JsonElement, string> describe)
    {
        try
        {
            if (!Path.IsPathFullyQualified(appData) || appData.StartsWith(@"\\", StringComparison.Ordinal) ||
                new DriveInfo(Path.GetPathRoot(appData)!).DriveType != DriveType.Fixed) return "";
            string path = Path.Combine(appData, "OpenRGB", file);
            var parents = new Stack<DirectoryInfo>();
            for (var parent = Directory.GetParent(path); parent != null; parent = parent.Parent)
                parents.Push(parent);
            foreach (var folder in parents)
                if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0) return "";
            if (!File.Exists(path) || (File.GetAttributes(path) &
                (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0) return "";
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > MaxBytes) return "";
            var data = new byte[(int)stream.Length];
            try
            {
                stream.ReadExactly(data);
                using var json = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 32 });
                return describe(json.RootElement);
            }
            finally { Array.Clear(data); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or JsonException or System.Security.SecurityException) { return ""; }
    }

    private static int Number(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var field) &&
        field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out int value) ? value : -1;

    // The configuration may contain unrelated private data such as bridge
    // credentials. Accept a few typed values only. Never echo user keys,
    // device names, plugin data, URLs, arbitrary numbers or strings.
    private static string DescribeSettings(JsonElement file)
    {
        if (file.ValueKind != JsonValueKind.Object) return "";
        var text = new StringBuilder();
        if (file.TryGetProperty("Drivers", out var drivers) && drivers.ValueKind == JsonValueKind.Object)
        {
            string? wait = Number(drivers, "smbus_sleep_mode") switch
            {
                0 => "0（忙等）", 1 => "1（短等待时忙等）", 2 => "2（休眠）", _ => null
            };
            if (wait != null) text.AppendLine($"  SMBus 等待方式  {wait}");
            if (drivers.TryGetProperty("shared_smbus_access", out var shared) &&
                shared.ValueKind is JsonValueKind.True or JsonValueKind.False)
                text.AppendLine("  共享 SMBus  " + (shared.GetBoolean() ? "开" : "关"));
        }
        if (file.TryGetProperty("Detectors", out var group) && group.ValueKind == JsonValueKind.Object &&
            group.TryGetProperty("detectors", out var detectors) && detectors.ValueKind == JsonValueKind.Object)
        {
            string[] keys = ["ENE SMBus DRAM", "ASUS Aura Motherboard", "ASUS Aura Addressable",
                "MSI Mystic Light Common", "MSI Mystic Light X870", "Gigabyte RGB Fusion 2 USB",
                "ASRock Polychrome USB", "SteelSeries Aerox 3 Wireless", "SteelSeries Aerox 3 Wireless Gen 2",
                "SteelSeries Aerox 5 Wireless"];
            var disabled = keys.Where(k => detectors.TryGetProperty(k, out var state) &&
                state.ValueKind == JsonValueKind.False).ToArray();
            if (disabled.Length > 0) text.AppendLine("  已关闭的检测项  " + string.Join("、", disabled));
        }
        return text.Length == 0 ? "" : "OpenRGB 保存的设置  ·  当前用户" + Environment.NewLine + text.ToString().TrimEnd();
    }

    private static string Describe(JsonElement file)
    {
        if (Number(file, "profile_version") != 6 || !file.TryGetProperty("profile_name", out var name) ||
            name.ValueKind != JsonValueKind.String || !name.ValueEquals("Controller Configuration") ||
            !file.TryGetProperty("controllers", out var controllers) || controllers.ValueKind != JsonValueKind.Array ||
            controllers.GetArrayLength() is 0 or > 64) return "";
        var text = new StringBuilder();
        foreach (var item in controllers.EnumerateArray())
        {
            int type = Number(item, "type");
            if (type < 0 || !item.TryGetProperty("zones", out var zones) || zones.ValueKind != JsonValueKind.Array ||
                zones.GetArrayLength() is 0 or > 64) continue;
            var category = OpenRgbController.Category((uint)type);
            if (category is DeviceClass.Other or DeviceClass.Virtual) continue;
            var sizes = zones.EnumerateArray().Select(z => Number(z, "leds_count")).ToArray();
            if (sizes.Any(n => n is < 0 or > 16384) || sizes.Sum() > 65536) continue;
            if (text.Length == 0) text.AppendLine("OpenRGB 保存的布局  ·  按原顺序列出各分区灯珠数");
            text.AppendLine($"  {HardwareSummary.Category(category)}  ·  {string.Join(" / ", sizes)}");
        }
        return text.ToString().TrimEnd();
    }
}
