using System.Globalization;
using System.Text;
using System.Text.Json;
using Luma.Core.Hardware;

namespace Luma.Windows.Services;

// A bounded summary for diagnosis, never an input to the router. No identifiers,
// times, strings, colors, exception text or per-frame journal are persisted.
internal sealed class OutputHistory
{
    internal const string FileName = "last-outputs.json";
    private readonly record struct Route(OutputKind Output, DeviceClass Group, int Zones, int Leds);
    private readonly Dictionary<(DeviceClass, OutputKind), Route> _last = [];
    private const int Limit = 64;
    private const int MaxBytes = 8192;

    internal void Observe(DeviceReport report)
    {
        if (report.State != ConnectionState.Ready) return;
        int start = 0;
        HashSet<DeviceClass>? seen = null;
        foreach (var source in report.Sources)
        {
            if (source.State != ConnectionState.Ready || source.Devices <= 0) continue;
            if (source.Devices > report.Devices.Count - start) break;
            int end = start + source.Devices;
            if (source is { Activity.Writes: > 0 } && source.Kind is not (OutputKind.Preview or OutputKind.Auto))
            {
                seen ??= [];
                for (int i = start; i < end; i++)
                {
                    var device = report.Devices[i];
                    if (device.LedCount is < 1 or > 16384 || device.Delivery is { Writes: 0 }) continue;
                    if (seen.Add(device.Category))
                    {
                        foreach (var key in _last.Keys.Where(k => k.Item1 == device.Category).ToArray()) _last.Remove(key);
                    }
                    var id = (device.Category, source.Kind);
                    if (_last.TryGetValue(id, out var row))
                        _last[id] = row with { Zones = row.Zones + 1, Leds = row.Leds + device.LedCount };
                    else if (_last.Count < Limit) _last.Add(id, new(source.Kind, device.Category, 1, device.LedCount));
                }
            }
            start = end;
        }
    }

    private static bool Safe(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
    private static bool Optional(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException
        or System.Security.SecurityException or JsonException or NotSupportedException;

    // Read only on explicit diagnostic export or once at clean exit.
    private static Route[] Previous(string? folder)
    {
        if (folder == null) return [];
        try
        {
            var path = Path.Combine(folder, FileName);
            if (!File.Exists(path) || !Safe(folder) || !Safe(path)) return [];
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is <= 0 or > MaxBytes) return [];
            var rows = JsonSerializer.Deserialize<Route[]>(file);
            if (rows == null || rows.Length > Limit || rows.Any(r => !Enum.IsDefined(r.Output) ||
                r.Output is OutputKind.Auto or OutputKind.Preview || !Enum.IsDefined(r.Group) ||
                r.Zones is < 1 or > 1024 || r.Leds < r.Zones || r.Leds > 16384 * r.Zones)) return [];
            return rows;
        }
        catch (Exception error) when (Optional(error)) { return []; }
    }

    internal void Save(string? folder)
    {
        if (folder == null || _last.Count == 0) return;
        try
        {
            var path = Path.Combine(folder, FileName);
            if (!Safe(folder) || File.Exists(path) && !Safe(path)) return;
            var previous = Previous(folder);
            // Retain the last known path of a disconnected category. A later
            // failed probe must not erase the information needed for diagnosis.
            var rows = _last.Values.Concat(previous.Where(p => !_last.Keys.Any(k => k.Item1 == p.Group)))
                .OrderBy(r => r.Group).ThenBy(r => r.Output).Take(Limit).ToArray();
            if (previous.SequenceEqual(rows)) return;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(rows);
            if (bytes.Length > MaxBytes) return;
            var temp = Path.Combine(folder, $"routes-{Guid.NewGuid():N}.tmp");
            bool created = false;
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    stream.Write(bytes);
                }
                File.Move(temp, path, true);
                created = false;
            }
            finally { if (created) File.Delete(temp); }
        }
        catch (Exception error) when (Optional(error)) { }
    }

    internal void Append(StringBuilder text, string? folder)
    {
        static string Label(Route route) => $"{HardwareSummary.Category(route.Group)} → {HardwareSummary.Mode(route.Output)}" +
            $"（{route.Zones} 区、{route.Leds} 颗）";
        var previous = Previous(folder);
        text.AppendLine().AppendLine("灯光控制记录");
        text.AppendLine("此前成功输出  " + (previous.Length == 0 ? "暂无记录" : string.Join("  ·  ", previous.Select(Label))));
        text.AppendLine("本次成功输出  " + (_last.Count == 0 ? "暂无记录" :
            string.Join("  ·  ", _last.Values.OrderBy(r => r.Group).ThenBy(r => r.Output).Select(Label))));
    }

    // Older settings predate the output history. Stale exclusion keys give
    // hints about previous routes but are never treated as successful writes.
    // A disabled zone can outlive its transport. Only classify the shapes we
    // actually emit. Never print the key or use a stale ID to mute a new device.
    internal static OutputKind ExclusionKind(ReadOnlySpan<char> key)
    {
        int dash = key.IndexOf('-');
        if (dash <= 0) return OutputKind.Auto;
        var prefix = key[..dash];
        var value = key[(dash + 1)..];
        if (value.Length == 24 && !value.ContainsAnyExcept("0123456789abcdefABCDEF"))
            return prefix switch
            {
                "sdk" or "zone" => OutputKind.OpenRgb,
                "igame" => OutputKind.Colorful,
                "nv" => OutputKind.Nvidia,
                "lamp" => OutputKind.Windows,
                "wled" => OutputKind.Wled,
                "asus" => OutputKind.AuraSdk,
                _ => OutputKind.Auto
            };
        if (prefix is "ene" && value.Length == 2 &&
            byte.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var address) &&
            EneMemory.IsAddress(address)) return OutputKind.Ene;
        if (value.Length is not (4 or 6) || !ushort.TryParse(value[..4], NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture, out var pid)) return OutputKind.Auto;
        if (value.Length == 4)
            return prefix switch
            {
                "fusion" when pid is 0x5702 or 0x5711 => OutputKind.Fusion,
                "aerox" when SteelSeriesUsb.Direct(pid) => OutputKind.SteelSeries,
                "steel" when SteelSeriesUsb.Extra(pid) => OutputKind.SteelSeries,
                "chroma" when ChromaProtocol.Find(pid) != null => OutputKind.Chroma,
                "woot" when WootingProtocol.Supported(pid) => OutputKind.Wooting,
                "kcvia" when KeychronProtocol.Supported(pid) => OutputKind.Keychron,
                _ => OutputKind.Auto
            };
        if (value[4] != '-') return OutputKind.Auto;
        if (prefix is "unisl" && UniHubProtocol.Supported(pid) && value[5] is >= '1' and <= '4')
            return OutputKind.UniHub;
        if (prefix is "logi" && LogitechProtocol.Supported(pid) && value[5] is >= '0' and <= '7')
            return OutputKind.Logitech;
        if (prefix is "mystic" && pid == MysticProtocol.Product && value[5] is >= '0' and <= '4')
            return OutputKind.Mystic;
        if (prefix is "nzxt" && value[5] is >= '1' and <= '6' && value[5] - '0' <= NzxtProtocol.Channels(pid))
            return NzxtProtocol.Kraken(pid) ? OutputKind.Kraken : OutputKind.Nzxt;
        if (prefix is "poly" && PolychromeProtocol.Supported(pid) && value[5] is >= '0' and <= '7')
            return OutputKind.Polychrome;
        if (prefix is "corsair" && value[5] is '1' or '2' && value[5] - '0' <= CorsairProtocol.Ports(pid))
            return OutputKind.Corsair;
        if (prefix is not "aura" || value[5] is < '0' or > '4') return OutputKind.Auto;
        if (AuraProtocol.Supported(pid)) return OutputKind.Aura;
        return value[5] != '4' && AuraProtocol.Addressable(pid) ? OutputKind.AuraAddressable : OutputKind.Auto;
    }

    internal static void AppendSettings(StringBuilder text, bool legacyEngine, string[] excluded, DeviceReport current)
    {
        if (legacyEngine) text.AppendLine("旧版设置  ·  曾选随 Luma 启动 OpenRGB，当前已停用该选项。");
        if (excluded.Length == 0) return;
        var connected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var light in current.Devices)
        {
            connected.Add(light.Id);
            foreach (var section in light.Sections) connected.Add(section.Id);
            foreach (var header in light.Headers) connected.Add(header.Section);
        }
        var hints = new Dictionary<OutputKind, int>();
        foreach (string key in excluded.Distinct(StringComparer.Ordinal))
        {
            if (connected.Contains(key) || ZoneSelection.MatchesLinkedMemory(key, connected)) continue;
            var source = ExclusionKind(key);
            if (source != OutputKind.Auto) hints[source] = hints.GetValueOrDefault(source) + 1;
        }
        if (hints.Count > 0)
            text.AppendLine("未匹配当前灯区的关闭设置  " + string.Join("、", hints.OrderBy(p => p.Key)
                .Select(p => $"{HardwareSummary.Mode(p.Key)} × {p.Value}")) + "  ·  切换接口后请核对分区开关。");
    }
}
