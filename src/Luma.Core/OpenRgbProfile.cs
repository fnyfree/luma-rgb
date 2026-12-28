using System.Text.Json;

namespace Luma.Core;

// OpenRGB 1.1 JSON profile v6 and legacy binary palettes. Neither path
// opens the SDK or copies controller metadata, links or plug-ins.
internal static partial class OpenRgbProfile
{
    private static InvalidDataException Invalid() => new("OpenRGB 配置中的颜色或模式参数无效。");

    private static Rgb Color(JsonElement value)
    {
        if (!value.TryGetUInt32(out uint rgb)) throw Invalid();
        return Color(rgb);
    }

    private static Rgb Color(uint rgb) => rgb > 0xFFFFFF ? throw Invalid() :
        new((byte)(rgb & 255), (byte)((rgb >> 8) & 255), (byte)(rgb >> 16));

    private static int Brightness(JsonElement mode)
    {
        if (!mode.TryGetProperty("flags", out var flags) || (flags.GetUInt32() & 16) == 0) return 100;
        return Brightness(mode.GetProperty("brightness_min").GetUInt32(),
            mode.GetProperty("brightness_max").GetUInt32(), mode.GetProperty("brightness").GetUInt32());
    }

    private static int Brightness(long min, long max, long value)
    {
        if (max == min || value < Math.Min(min, max) || value > Math.Max(min, max)) throw Invalid();
        long range = Math.Abs(max - min);
        return (int)((Math.Abs(value - min) * 100 + range / 2) / range);
    }

    private struct Palette
    {
        private Rgb? _first, _second;
        public readonly Rgb First => _first ?? Rgb.Black;
        public readonly Rgb Second => _second ?? First;

        public void Take(Rgb color, bool perLed)
        {
            // Unlit key gaps should not hide the first two actual colors.
            // An all-black buffer is a valid scene.
            if (perLed && color == Rgb.Black) return;
            if (!_first.HasValue) _first = color;
            else if (_first.Value != color) _second ??= color;
        }
    }

    private sealed class Collection
    {
        private readonly List<Scene> _list = [];
        private readonly HashSet<(Rgb, Rgb, int)> _seen = [];
        public void Add(Rgb first, Rgb second, int level, bool master = false)
        {
            if (!_seen.Add((first, second, level))) return;
            if (_list.Count >= Preferences.MaxPresets) throw new InvalidDataException("OpenRGB 配色超过场景库上限。");
            var name = master ? "OpenRGB 主色" : $"OpenRGB 配色 {_list.Count + 1}";
            _list.Add(new Scene(name, first, second, Effect.Solid, level, 45).Validate());
        }

        public ImportedScenes Finish()
        {
            if (_list.Count == 0) throw new InvalidDataException("OpenRGB 配置中没有可导入的固定颜色。");
            return new("OpenRGB", _list.ToArray(), "按常亮导入主色和活动配色，每组保留前两种颜色。已合并重复配色，不导入设备布局、硬件模式或插件。");
        }
    }

    internal static ImportedScenes Import(JsonElement root)
    {
        if (root.GetProperty("profile_version").GetInt32() != 6)
            throw new InvalidDataException("仅支持 OpenRGB 的第 6 版 JSON 配置。");
        if (root.GetProperty("profile_name").ValueKind != JsonValueKind.String) throw Invalid();
        var collection = new Collection();

        void Selected(JsonElement owner, bool zone)
        {
            if (!owner.TryGetProperty("modes", out var modes) || modes.ValueKind == JsonValueKind.Null) return;
            int count = modes.GetArrayLength();
            if (count == 0) return;
            if (count > 1024) throw Invalid();
            int index = owner.GetProperty("active_mode").GetInt32();
            if (index == -1) return; // no selected mode
            if ((uint)index >= (uint)count) throw Invalid();
            var mode = modes[index];
            int source = mode.GetProperty("color_mode").GetInt32();
            if (source is 0 or 3 || zone && source == 1) return; // none, random, or already held by the controller
            if (source is not (1 or 2)) throw Invalid();
            var palette = source == 1 ? owner : mode;
            if (!palette.TryGetProperty("colors", out var colors) || colors.ValueKind == JsonValueKind.Null) return;
            int size = colors.GetArrayLength();
            if (size == 0) return;
            if (size > 16384) throw Invalid();
            var pair = new Palette();
            foreach (var value in colors.EnumerateArray()) pair.Take(Color(value), source == 1);
            collection.Add(pair.First, pair.Second, Brightness(mode));
        }

        if (root.TryGetProperty("base_color", out var baseColor))
        {
            var color = Color(baseColor);
            collection.Add(color, color, 100, true);
        }
        if (root.TryGetProperty("controllers", out var controllers) && controllers.ValueKind != JsonValueKind.Null)
        {
            if (controllers.GetArrayLength() > 256) throw Invalid();
            foreach (var controller in controllers.EnumerateArray())
            {
                Selected(controller, false);
                if (!controller.TryGetProperty("zones", out var zones) || zones.ValueKind == JsonValueKind.Null) continue;
                if (zones.GetArrayLength() > 512) throw Invalid();
                foreach (var zone in zones.EnumerateArray()) Selected(zone, true);
            }
        }
        return collection.Finish();
    }
}
