using System.Text;
using System.Text.Json;

namespace Luma.Core;

public sealed record ImportedScenes(string Source, Scene[] Scenes, string? Note = null);

/// <summary>Import only color data. No URLs, paths, scripts or device settings from a profile are executed.</summary>
public static class SceneFile
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const string Format = "luma-rgb";

    public static byte[] Export(IEnumerable<Scene> scenes)
    {
        var items = scenes.Select(s => s.Validate()).ToArray();
        CheckCount(items.Length);
        return JsonSerializer.SerializeToUtf8Bytes(new { format = Format, version = 1, scenes = items }, JsonFormat.Options);
    }

    public static ImportedScenes Read(string file) => Parse(JsonFormat.ReadLimited(file));

    public static ImportedScenes Parse(byte[] data)
    {
        if (data.Length > JsonFormat.MaxFileSize) throw new InvalidDataException("文件不能超过 1 MB。");
        if (data.AsSpan().StartsWith("OPENRGB_PROFILE"u8))
            return OpenRgbProfile.Legacy(data);
        try
        {
            var text = StrictUtf8.GetString(data).TrimStart('\uFEFF').Trim();
            if (text.Length == 0) throw new InvalidDataException("文件是空的。");
            if (text.StartsWith("signalrgb://", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("https://go.signalrgb.com/", StringComparison.OrdinalIgnoreCase))
                return SignalLink(text);
            if (text[0] is not ('[' or '{'))
                return Colors(text);
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                MaxDepth = 20, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip,
                AllowDuplicateProperties = false
            });
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("format", out var format) && format.GetString() != Format)
                    throw new InvalidDataException("不支持此参数文件的格式。");
                if (root.TryGetProperty("version", out var version) && version.GetInt32() != 1)
                    throw new InvalidDataException("需要版本 1 的场景文件。");
                if (root.TryGetProperty("scenes", out var scenes)) root = scenes;
                else if (!root.TryGetProperty("format", out _) && root.TryGetProperty("profile_version", out _))
                    return OpenRgbProfile.Import(root);
                else if (root.TryGetProperty("seg", out _) ||
                         root.EnumerateObject().Any(p => int.TryParse(p.Name, out _)))
                    return Wled(root);
                else if (root.TryGetProperty("format", out _))
                    throw new InvalidDataException("场景文件缺少 scenes 列表。");
            }
            var entries = new List<Scene>();
            if (root.ValueKind == JsonValueKind.Array)
            {
                CheckCount(root.GetArrayLength());
                foreach (var item in root.EnumerateArray()) entries.Add(ParseScene(item));
            }
            else entries.Add(ParseScene(root));
            return new("Luma RGB", entries.ToArray());
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException
            or DecoderFallbackException or OverflowException or KeyNotFoundException)
        {
            throw new InvalidDataException("未能识别参数，请检查 UTF-8 编码、JSON 格式和颜色值。", ex);
        }
    }

    private static void CheckCount(int count)
    {
        if (count is < 1 or > Preferences.MaxPresets)
            throw new InvalidDataException($"每份文件应包含 1 至 {Preferences.MaxPresets} 个场景。");
    }

    private static Scene ParseScene(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.String)
            return Solid(Rgb.Parse(item.GetString()!));
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("color", out var color))
            throw new InvalidDataException("每个场景都需要 color 字段。");
        var primary = ParseColor(color);
        var name = item.TryGetProperty("name", out var title) ? title.GetString()?.Trim() : primary.ToString();
        var effect = Effect.Solid;
        if (item.TryGetProperty("effect", out var mode))
        {
            var text = mode.GetString();
            if (text == null || !Enum.GetNames<Effect>().Contains(text, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("灯效应为 solid、breathe、fade 或 spectrum。");
            effect = Enum.Parse<Effect>(text, ignoreCase: true);
        }
        var secondary = item.TryGetProperty("secondary", out var second) ? ParseColor(second) : Scene.Default.Secondary;
        return new Scene(name ?? "", primary, secondary, effect,
            Integer(item, "brightness", 75), Integer(item, "speed", 45)).Validate();
    }

    private static int Integer(JsonElement item, string key, int fallback) =>
        item.TryGetProperty(key, out var number) ? number.GetInt32() : fallback;

    private static Scene Solid(Rgb color) => Scene.Default with { Name = color.ToString(), Color = color };

    private static Rgb ParseColor(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) return Rgb.Parse(value.GetString()!);
        if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() is 3 or 4)
            return new(value[0].GetByte(), value[1].GetByte(), value[2].GetByte());
        throw new InvalidDataException("请输入 #RRGGBB 或 [R, G, B] 颜色。");
    }

    private static ImportedScenes Colors(string text)
    {
        var colors = text.Split(['\r', '\n', ',', ' ', '\t', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        CheckCount(colors.Length);
        return new("HEX 色板", colors.Select(value => Solid(Rgb.Parse(value))).ToArray());
    }

    private static ImportedScenes SignalLink(string text)
    {
        if (text.Length > 8192 || text.Any(char.IsControl) ||
            !Uri.TryCreate(text.Replace("=#", "=%23"), UriKind.Absolute, out var uri) ||
            uri.UserInfo.Length != 0 || !uri.IsDefaultPort)
            throw new InvalidDataException("无法读取这条 SignalRGB 链接。");
        var prefix = (uri.Scheme, uri.Host) switch
        {
            ("signalrgb", "effect") => "/apply/",
            ("https", "go.signalrgb.com") => "/app/effect/apply/",
            _ => null
        };
        if (prefix == null || !uri.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.Length == prefix.Length)
            throw new InvalidDataException("只支持包含颜色参数的 SignalRGB 灯效分享链接。");

        var pairs = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        var colors = new List<Rgb>(2);
        foreach (var pair in pairs)
        {
            var parts = pair.Split('=', 2);
            if (parts.Length != 2) continue;
            var key = Uri.UnescapeDataString(parts[0]);
            if (!key.Contains("color", StringComparison.OrdinalIgnoreCase) &&
                !key.Contains("colour", StringComparison.OrdinalIgnoreCase)) continue;
            var value = Uri.UnescapeDataString(parts[1]);
            if (key.Contains("speed", StringComparison.OrdinalIgnoreCase) ||
                key.Contains("count", StringComparison.OrdinalIgnoreCase)) continue;
            if (Rgb.TryParse(value, out var color)) colors.Add(color);
            if (colors.Count == 2) break;
        }
        if (colors.Count == 0) throw new InvalidDataException("链接中没有可读取的 HEX 颜色参数。");
        var name = Uri.UnescapeDataString(uri.AbsolutePath[prefix.Length..].Replace('+', ' ')).Trim();
        var scene = Solid(colors[0]) with
        {
            Name = Scene.ValidName(name) ? name : "SignalRGB",
            Secondary = colors.Count > 1 ? colors[1] : Scene.Default.Secondary,
            Effect = colors.Count > 1 ? Effect.Fade : Effect.Solid
        };
        return new("SignalRGB", [scene.Validate()], "只读取前两个颜色参数，不运行原灯效脚本。");
    }

    private static ImportedScenes Wled(JsonElement root)
    {
        var items = new List<Scene>();
        void Add(JsonElement obj, string fallback)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty("seg", out var segments)) return;
            var segment = segments.ValueKind == JsonValueKind.Array && segments.GetArrayLength() > 0
                ? segments[0] : segments;
            if (segment.ValueKind != JsonValueKind.Object || !segment.TryGetProperty("col", out var colors)
                || colors.ValueKind != JsonValueKind.Array || colors.GetArrayLength() == 0) return;
            var primary = ParseColor(colors[0]);
            var name = obj.TryGetProperty("n", out var title) ? title.GetString() : fallback;
            var bri = Integer(obj, "bri", 255);
            if (bri is < 0 or > 255) throw new InvalidDataException("WLED 亮度超出了 0 到 255 的范围。");
            var second = colors.GetArrayLength() > 1 ? ParseColor(colors[1]) : primary;
            var scene = new Scene(name ?? fallback, primary, second, Effect.Solid, (bri * 100 + 127) / 255, 45);
            items.Add(scene.Validate());
            CheckCount(items.Count);
        }

        if (root.TryGetProperty("seg", out _)) Add(root, "WLED");
        else foreach (var pair in root.EnumerateObject())
            if (int.TryParse(pair.Name, out var id) && id > 0) Add(pair.Value, $"WLED {id}");
        if (items.Count == 0) throw new InvalidDataException("WLED 文件中没有含颜色的预设。");
        return new("WLED", items.ToArray(), "读取首个分段的 RGB 颜色与全局亮度，按常亮导入。忽略播放列表和脚本。");
    }
}
