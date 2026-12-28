using System.Buffers.Binary;

namespace Luma.Core;

internal static partial class OpenRgbProfile
{
    // An ORP contains length-prefixed SDK descriptions, not update commands.
    // Keep this bounded, read-only parser separate from device selection.
    // In particular no strings (bus, serial or path) are ever decoded.
    private ref struct Block(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> _rest = bytes;
        public readonly bool Done => _rest.IsEmpty;

        public ReadOnlySpan<byte> Read(int size)
        {
            if ((uint)size > _rest.Length) throw Invalid();
            var data = _rest[..size];
            _rest = _rest[size..];
            return data;
        }

        public uint UInt() => BinaryPrimitives.ReadUInt32LittleEndian(Read(4));
        public int Count(int limit = ushort.MaxValue)
        {
            int count = BinaryPrimitives.ReadUInt16LittleEndian(Read(2));
            return count <= limit ? count : throw Invalid();
        }

        public void SkipText()
        {
            var text = Read(Count(4096));
            if (text.Length != 0 && text[^1] != 0) throw Invalid();
        }

        public ReadOnlySpan<byte> Colors() => Read(Count(16384) * 4);
    }

    internal static ImportedScenes Legacy(ReadOnlySpan<byte> data)
    {
        var file = new Block(data);
        if (!file.Read(16).SequenceEqual("OPENRGB_PROFILE\0"u8)) throw Invalid();
        uint version = file.UInt();
        // OpenRGB's profile version 1 predates the SDK vendor field and
        // maps to protocol 0. Later binary versions map one-to-one.
        if (version is < 1 or > 5)
            throw new InvalidDataException("仅支持 OpenRGB 第 1–5 版 ORP 和第 6 版 JSON 配置。");
        var collection = new Collection();
        int controllers = 0;
        while (!file.Done)
        {
            uint length = file.UInt(); // includes the size field
            if (++controllers > 256 || length < 4 || length > data.Length) throw Invalid();
            ReadLegacyController(file.Read((int)length - 4), version, collection);
        }
        return collection.Finish();
    }

    private static void ReadLegacyController(ReadOnlySpan<byte> bytes, uint version, Collection collection)
    {
        var record = new Block(bytes);
        record.Read(4); // device type
        for (int i = 0; i < (version == 1 ? 5 : 6); i++) record.SkipText();

        int modes = record.Count(1024);
        int active = unchecked((int)record.UInt());
        if (active < -1 || active >= modes && !(active == 0 && modes == 0)) throw Invalid();
        bool perLed = false;
        int brightness = 100;
        ReadOnlySpan<byte> chosen = default;
        for (int i = 0; i < modes; i++)
        {
            record.SkipText();
            record.Read(4); // device-specific mode id
            uint flags = record.UInt();
            record.Read(8); // speed limits
            uint min = version >= 3 ? record.UInt() : 0;
            uint max = version >= 3 ? record.UInt() : 0;
            record.Read(12); // color limits and speed
            uint level = version >= 3 ? record.UInt() : 0;
            record.Read(4); // direction
            uint source = record.UInt();
            var colors = record.Colors();
            if (i != active || source is 0 or 3) continue;
            if (source > 3) throw Invalid();
            perLed = source == 1;
            if (!perLed) chosen = colors;
            if (version >= 3 && (flags & 16) != 0) brightness = Brightness(min, max, level);
        }

        for (int i = record.Count(4096); i > 0; i--)
        {
            record.SkipText();
            record.Read(16); // type and three LED counts
            record.Read(record.Count()); // matrix byte length
            if (version >= 4)
                for (int j = record.Count(4096); j > 0; j--)
                {
                    record.SkipText();
                    record.Read(12); // segment type, start and length
                }
            if (version >= 5) record.Read(4);
        }
        for (int i = record.Count(16384); i > 0; i--)
        {
            record.SkipText();
            record.Read(4);
        }
        var pixels = record.Colors();
        if (version >= 5)
        {
            for (int i = record.Count(16384); i > 0; i--) record.SkipText();
            record.Read(4); // controller flags
        }
        if (!record.Done) throw Invalid();
        if (perLed) chosen = pixels;
        if (chosen.IsEmpty) return;
        var pair = new Palette();
        for (int i = 0; i < chosen.Length; i += 4)
            pair.Take(Color(BinaryPrimitives.ReadUInt32LittleEndian(chosen[i..])), perLed);
        collection.Add(pair.First, pair.Second, brightness);
    }
}
