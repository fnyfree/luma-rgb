using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace Luma.Core.Hardware;

// A single RGBController can have a direct pixel buffer, a uniform hardware mode,
// or (SDK 6) individual zone modes. Never persist a mode or resize an unknown strip.
internal sealed record SdkWrite(int Code, byte[] Body, int ColorStart, bool Once = false)
{
    public void Paint(Rgb rgb)
    {
        Fill(Body.AsSpan(ColorStart), rgb);
    }

    internal static void Fill(Span<byte> pixels, Rgb rgb)
    {
        uint value = (uint)(rgb.R | rgb.G << 8 | rgb.B << 16);
        MemoryMarshal.Cast<byte, uint>(pixels).Fill(BitConverter.IsLittleEndian ?
            value : BinaryPrimitives.ReverseEndianness(value));
    }

    public void Paint(Rgb rgb, LightSection[] sections, uint disabled)
    {
        if (disabled == 0 || Code is not (1050 or 1103)) { Paint(rgb); return; }
        if (Code == 1103)
        {
            int zone = BinaryPrimitives.ReadInt32LittleEndian(Body.AsSpan(4));
            Paint((disabled & (1u << zone)) != 0 ? Rgb.Black : rgb);
            return;
        }
        Paint(rgb);
        for (int i = 0; i < sections.Length; i++)
            if ((disabled & (1u << i)) != 0)
                Body.AsSpan(ColorStart + 4 * sections[i].First, 4 * sections[i].Count).Clear();
    }
}

internal sealed record OpenRgbController(LightDevice Device, SdkWrite[] Writes, SkipCause? Reason)
{
    // SDK 6 UpdateZoneLEDs is synchronous. Use it only on known Aura USB
    // layouts where a zone corresponds to exactly one physical channel.
    internal bool IndependentZones { get; init; }
    private const uint AutomaticSave = 1 << 9, PerLed = 1 << 5, Specific = 1 << 6;
    private sealed record Mode(int Index, int Start, int End, int ColorOffset, int NameRank, uint Flags,
        uint ColorType, uint Minimum, uint Maximum, int Count, bool InRange, bool FullBrightness)
    {
        public bool ServerSelects => NameRank < 3 && ColorType is 1 or 2;
        public bool Stream => ColorType == 1 && (Flags & PerLed) != 0;
        public bool Uniform => ColorType == 2 && (Flags & Specific) != 0 && InRange &&
            Maximum is >= 1 and <= 4096 && Minimum <= Maximum && Count <= Maximum;
    }

    private static bool GigabyteModes(Mode[] modes) => modes is
        [{ NameRank: 0, Flags: 48, ColorType: 1, Count: 0, FullBrightness: true },
         { NameRank: 2, Flags: 80 or 336, ColorType: 2, Count: 1 }, ..] &&
        !modes.Any(m => (m.Flags & AutomaticSave) != 0);

    private static SdkZoneSpec[]? HeaderLayout(string? localBoard, string name, string vendor, string description,
        string location, int zones, Mode[] modes, int activeMode)
    {
        if (vendor == "Gigabyte")
            return GigabyteModes(modes)
                ? GigabyteHeaders.Match(localBoard, name, vendor, description, location, zones, modes.Length, activeMode)
                : null;
        if (modes is not [{ NameRank: 0, Flags: PerLed, ColorType: 1, Count: 0 }, ..]) return null;
        return vendor switch
        {
            "MSI" => MsiHeaders.Match(localBoard, description, location, zones, modes.Length, activeMode),
            "ASUS" => AsusHeaders.Match(localBoard, name, vendor, description, location, zones, modes.Length, activeMode),
            _ => null
        };
    }

    internal static DeviceClass Category(uint type) => type switch
    {
        0 => DeviceClass.Motherboard, 1 => DeviceClass.Memory, 2 => DeviceClass.Graphics,
        3 => DeviceClass.Cooler, 4 => DeviceClass.Strip, 5 => DeviceClass.Keyboard,
        6 => DeviceClass.Mouse, 7 => DeviceClass.Mousemat, 8 => DeviceClass.Headset,
        9 => DeviceClass.HeadsetStand, 10 => DeviceClass.Gamepad, 11 => DeviceClass.Light,
        12 => DeviceClass.Speaker, 13 => DeviceClass.Virtual, 14 => DeviceClass.Storage,
        15 => DeviceClass.Case, 16 => DeviceClass.Microphone, 17 => DeviceClass.Accessory,
        18 => DeviceClass.Keypad, 19 => DeviceClass.Laptop, 20 => DeviceClass.Monitor,
        _ => DeviceClass.Other
    };

    internal static OpenRgbController Parse(byte[] bytes, int version, string? localBoard = null)
    {
        if (version is < 1 or > 6) throw new InvalidDataException("OpenRGB 协议版本无效。");
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        int Position() => (int)stream.Position;
        void Skip(int length)
        {
            if (length < 0 || length > stream.Length - stream.Position) throw new EndOfStreamException();
            stream.Position += length;
        }
        string Text()
        {
            int length = reader.ReadUInt16();
            if (length > 4096) throw new InvalidDataException("OpenRGB 文本过长。");
            int start = Position();
            Skip(length);
            return Encoding.UTF8.GetString(bytes, start, length).TrimEnd('\0');
        }
        static string Caption(string value) => new(value.Where(c => !char.IsControl(c) &&
            char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).Take(96).ToArray());

        int modeBudget = 4096;
        Mode[] Modes(int count)
        {
            if ((modeBudget -= count) < 0) throw new InvalidDataException("灯效模式数量过多。");
            var result = new Mode[count];
            for (int i = 0; i < count; i++)
            {
                int start = Position();
                int rank = Text() switch
                {
                    "Direct" => 0, "Custom" => 1, "Static" => 2,
                    "Solid" or "Fixed" or "Solid Color" or "Static Color" or "Steady" or "Constant" => 3,
                    _ => 99
                };
                if (version < 6) Skip(4);
                uint flags = reader.ReadUInt32();
                uint low = reader.ReadUInt32(), high = reader.ReadUInt32();
                uint dim = version >= 3 ? reader.ReadUInt32() : 0;
                uint bright = version >= 3 ? reader.ReadUInt32() : 0;
                uint min = reader.ReadUInt32(), max = reader.ReadUInt32();
                uint speed = reader.ReadUInt32();
                uint level = version >= 3 ? reader.ReadUInt32() : 0;
                uint direction = reader.ReadUInt32();
                uint colorMode = reader.ReadUInt32();
                int offset = Position();
                int number = reader.ReadUInt16();
                Skip(number * 4);
                bool valid = speed >= Math.Min(low, high) && speed <= Math.Max(low, high) &&
                    level >= Math.Min(dim, bright) && level <= Math.Max(dim, bright) &&
                    (version >= 3 || (flags & 16) == 0) && ((flags & 14) != 0 || direction == 0);
                result[i] = new(i, start, Position(), offset, rank, flags, colorMode, min, max, number, valid,
                    dim == 0 && bright == 255 && level == 255);
            }
            return result;
        }

        // Preserve device-specific speed, brightness, direction, flags and mode name.
        // Only change the mode color buffer. 1101/1103 are transient updates, never 1102.
        SdkWrite ModeWrite(Mode mode, int? zone = null)
        {
            int prefix = zone.HasValue ? 12 : 8;
            int count = mode.Stream ? mode.Count : Math.Max(Math.Max(1, mode.Count), (int)mode.Minimum);
            int length = mode.ColorOffset - mode.Start;
            var body = new byte[prefix + length + 2 + count * 4];
            BinaryPrimitives.WriteInt32LittleEndian(body, body.Length);
            if (zone.HasValue) BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), zone.Value);
            BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(prefix - 4), mode.Index);
            bytes.AsSpan(mode.Start, length).CopyTo(body.AsSpan(prefix));
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(prefix + length), (ushort)count);
            if (mode.Stream)
                bytes.AsSpan(mode.ColorOffset + 2, count * 4).CopyTo(body.AsSpan(prefix + length + 2));
            return new(zone.HasValue ? 1103 : 1101, body, mode.Stream ? body.Length : prefix + length + 2, mode.Stream);
        }
        if (reader.ReadUInt32() != bytes.Length) throw new InvalidDataException("设备数据长度错误。");
        var category = Category(reader.ReadUInt32());
        var name = Text();
        var vendor = Text();
        var description = Text();
        var firmware = Text();
        var serial = Text();
        var location = Text();
        int modeCount = reader.ReadUInt16();
        int activeMode = reader.ReadInt32();
        var modes = Modes(modeCount);
        var zones = reader.ReadUInt16();
        if (zones > 4096) throw new InvalidDataException("灯区数量过多。");
        var zoneModes = new List<(int Index, Mode Mode)>();
        int emptyZones = 0;
        var parts = new List<LightSection>();
        var headers = new List<SdkHeader>();
        bool sdkBoard = version == 6 && category == DeviceClass.Motherboard;
        var layout = sdkBoard ? HeaderLayout(localBoard, name, vendor, description, location, zones, modes, activeMode) : null;
        bool verified = layout != null && layout.Length == zones;
        bool aura = sdkBoard && vendor == "ASUS" &&
            description is "ASUS Aura USB Mainboard Device" or "ASUS Aura USB Device" && zones is >= 2 and <= 8;
        const string directPath = @"HID: \\?\HID#VID_0B05&PID_19AF";
        bool separate = aura && description == "ASUS Aura USB Mainboard Device" &&
            firmware == "AULA3-AR32-0309" && zones == 4 &&
            location.StartsWith(directPath, StringComparison.OrdinalIgnoreCase) &&
            location.Length > directPath.Length && location[directPath.Length] is '&' or '#';
        int pixels = 0;
        bool split = zones is >= 2 and <= 32 || (zones == 1 && verified);
        var key = LightDevice.Key("sdk", $"{name}|{vendor}|{serial}|{location}");
        for (int i = 0; i < zones; i++)
        {
            var zoneName = Text();
            uint type = reader.ReadUInt32(), minimum = reader.ReadUInt32();
            uint maximum = reader.ReadUInt32(), actual = reader.ReadUInt32();
            if (actual == 0 && maximum > 0) emptyZones++;
            int matrixBytes = reader.ReadUInt16();
            Skip(matrixBytes);
            int segments = version >= 4 ? reader.ReadUInt16() : 0;
            for (int j = 0; j < segments; j++)
            {
                Skip(reader.ReadUInt16());
                Skip(12);
                if (version >= 6) { Skip(reader.ReadUInt16()); Skip(4); }
            }
            uint zoneFlags = version >= 5 ? reader.ReadUInt32() : 0;
            // Match SDK SetupColors. Effects-only resizing exposes one controllable
            // pixel even if the user sets a longer strip for hardware effects.
            uint size = (zoneFlags & 1) != 0 && actual > 0 ? 1 : actual;
            if (size > 16384 - pixels) split = false;
            if (verified && layout != null)
            {
                var spec = layout[i];
                verified = split && matrixBytes == 0 && segments == 0 &&
                    spec.Matches(zoneName, type, minimum, maximum, actual, zoneFlags);
                if (verified && spec.Number > 0)
                    headers.Add(new(i, spec.Number, LightDevice.Key("zone", $"{key}|{i}|{zoneName}"),
                        pixels, (int)size, Math.Min(spec.Maximum, 240)));
            }
            // The original Aura route requires a fixed motherboard zone.
            // A pure-header board must pass the full layout check above.
            if (aura && i == 0)
                aura = zoneName == "Aura Mainboard" && type == 1 && minimum > 0 && maximum == minimum &&
                    actual == maximum && segments == 0 && matrixBytes == 0;
            const string prefix = "Addressable RGB Header ";
            if (aura && split && type == 1 && minimum == 0 && maximum is >= 1 and <= 4096 &&
                actual <= maximum && actual <= 240 && segments == 0 && matrixBytes == 0 && (zoneFlags & 3) == 2 &&
                zoneName.Length == prefix.Length + 1 && zoneName.StartsWith(prefix, StringComparison.Ordinal) &&
                zoneName[^1] is >= '1' and <= '4')
                headers.Add(new(i, zoneName[^1] - '0', LightDevice.Key("zone", $"{key}|{i}|{zoneName}"),
                    pixels, (int)size, Math.Min((int)maximum, 240)));
            if (split && size > 0)
            {
                var sectionLabel = Caption(zoneName);
                parts.Add(new(LightDevice.Key("zone", $"{key}|{i}|{zoneName}"),
                    string.IsNullOrWhiteSpace(sectionLabel) ? $"分区 {i + 1}" : sectionLabel, pixels, (int)size));
                pixels += (int)size;
            }
            if (version < 6) continue;
            int zoneActive = reader.ReadInt32();
            var perZone = Modes(reader.ReadUInt16());
            const uint configuredLinear = 62 | (1 << 12);
            separate = separate && perZone.Length == 0 && zoneActive == -1 &&
                (i == 0 ? actual == 3 && zoneFlags == 0 :
                    maximum == 500 && zoneFlags == configuredLinear && zoneName == prefix + i);
            if (verified) verified = vendor == "Gigabyte"
                ? zoneActive is -1 or 0 && perZone.Length == 7 && GigabyteModes(perZone)
                : perZone.Length == 0;
            var match = perZone.Where(m => m.NameRank < 99 && m.Uniform &&
                (m.Flags & (AutomaticSave | 1024)) == 0).MinBy(m => m.NameRank);
            if (match != null) zoneModes.Add((i, match));
            Skip(reader.ReadUInt16());
        }
        var leds = reader.ReadUInt16();
        for (int i = 0; i < leds; i++)
        {
            Skip(reader.ReadUInt16());
            if (version < 6) Skip(4);
        }
        int colors = reader.ReadUInt16();
        Skip(colors * 4);
        uint controllerFlags = 0;
        if (version >= 5)
        {
            int labels = reader.ReadUInt16();
            for (int i = 0; i < labels; i++) Skip(reader.ReadUInt16());
            controllerFlags = reader.ReadUInt32();
        }
        string displayName = "";
        if (version >= 6)
        {
            displayName = Caption(Text());
            Skip(reader.ReadInt32()); // opaque vendor configuration, never interpreted or written
        }
        if (stream.Position != bytes.Length || colors > 16384)
            throw new InvalidDataException("不支持的 OpenRGB 灯珠数据。");
        var label = string.IsNullOrWhiteSpace(displayName) ? Caption(name) : displayName;
        // Only retain a validated ENE address. Never show or persist a raw bus path or serial.
        byte? memoryAddress = category == DeviceClass.Memory && name == "ENE DRAM" &&
            location.StartsWith("I2C: ", StringComparison.Ordinal) &&
            location.AsSpan(0, location.Length - 1).EndsWith(", address 0x7", StringComparison.Ordinal) &&
            location[^1] is >= '0' and <= '7' ? (byte)(0x70 + location[^1] - '0') : null;
        var device = new LightDevice(key, string.IsNullOrWhiteSpace(label) ? "OpenRGB" : label,
            Caption(vendor), colors, category)
        {
            UnconfiguredZones = emptyZones, MemoryAddress = memoryAddress,
            SteelSeriesProduct = SteelSeriesUsb.Product(location)
        };
        // A descriptor with incomplete or inconsistent ranges can still accept a
        // whole-device color. Never infer pixel offsets from a partial list.
        var sections = split && parts.Count > 1 && pixels == leds && pixels == colors
            ? parts.ToArray() : Array.Empty<LightSection>();
        OpenRgbController SkipDevice(SkipCause why) => new(device, [], why);
        if ((controllerFlags & 8) != 0) return SkipDevice(SkipCause.Hidden);
        // Reject partial matches, including a mismatch in the final zone.
        if (!aura && !(verified && (controllerFlags & 6) == 0 && pixels == leds && pixels == colors))
            headers.Clear();
        var connectors = split && pixels == leds && pixels == colors && headers.Count is > 0 and <= 4 &&
            headers.Select(h => h.Number).Distinct().Count() == headers.Count ? headers.ToArray() : [];
        if (verified && connectors.Length > 0 && colors == 0)
            return new(device with { Headers = connectors }, [], SkipCause.InactiveHeaders);
        if (colors == 0 && emptyZones > 0) return SkipDevice(SkipCause.ZeroLength);

        // SetCustomMode picks the first named candidate even if it auto-saves. Only use
        // the shortcut when the winning mode is precisely the safe one we selected.
        var preferred = modes.Where(m => m.ServerSelects).MinBy(m => m.NameRank);
        var safe = modes.Where(m => m.NameRank < 99 && (m.Flags & AutomaticSave) == 0).ToArray();
        var direct = safe.Where(m => m.Stream && (m == preferred || m.InRange))
            .MinBy(m => m.NameRank);
        if (direct != null && colors > 0)
        {
            var frame = new byte[6 + 4 * colors];
            BinaryPrimitives.WriteInt32LittleEndian(frame, frame.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), (ushort)colors);
            SdkWrite select = direct == preferred ? new(1100, [], 0, true) : ModeWrite(direct);
            // Preserve a disabled fixed section when the last header is resized to zero.
            if (connectors.Length > 0 && parts.Count == 1) sections = parts.ToArray();
            return new(device with { Sections = sections, Headers = connectors }, [select, new(1050, frame, 6)], null)
            {
                IndependentZones = separate && aura && controllerFlags == 1 && sections.Length == zones &&
                    connectors.Length == zones - 1 && direct is { Index: 0, NameRank: 0, Flags: PerLed }
            };
        }
        var uniform = safe.Where(m => m.Uniform).MinBy(m => m.NameRank);
        if (uniform != null) return new(device with { UniformColor = true }, [ModeWrite(uniform)], null);
        if (zones is > 0 and <= 64 && zoneModes.Count == zones)
            return new(device with { UniformColor = true, Sections = sections.Length == zones ? sections : [] },
                zoneModes.Select(z => ModeWrite(z.Mode, z.Index)).ToArray(), null);
        if (colors == 0) return SkipDevice(SkipCause.ZeroLength);
        if (modes.Any(m => m.NameRank < 99 && (m.Flags & AutomaticSave) != 0))
            return SkipDevice(SkipCause.AutoSave);
        return SkipDevice(SkipCause.NoMode);
    }
}
