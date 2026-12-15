using System.Buffers;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace Luma.Windows.Hardware;

internal enum AuraPreset { Unknown, Dark, Static }

// The vendor's last selected preset can explain a dark header. It is neither a live
// BIOS query nor evidence that a specific process currently owns the USB device.
internal readonly record struct AuraProfile(bool GroupDisabled, AuraPreset Preset)
{
    private const int MaxLength = 1_048_576;
    private static readonly string ProfilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "LightingService", "LastProfile.xml");
    private static readonly Lock Gate = new();
    private static byte[]? _hash;
    private static AuraProfile _cached;

    internal static AuraProfile Read()
    {
        try
        {
            using var file = File.OpenHandle(ProfilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = RandomAccess.GetLength(file);
            if (length is <= 0 or > MaxLength) return default;
            var rented = ArrayPool<byte>.Shared.Rent((int)length);
            try
            {
                var buffer = rented.AsSpan(0, (int)length);
                if (RandomAccess.Read(file, buffer, 0) != length || RandomAccess.GetLength(file) != length) return default;
                return Inspect(rented, buffer.Length);
            }
            finally { ArrayPool<byte>.Shared.Return(rented, clearArray: true); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return default;
        }
    }

    // Only reuse a decision for identical content, including edits within the same second.
    // The pooled input and all vendor-provided text stay out of the cache and UI.
    internal static AuraProfile Inspect(byte[] bytes, int length)
    {
        if (length is <= 0 or > MaxLength || length > bytes.Length) return default;
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes.AsSpan(0, length), hash);
        lock (Gate)
        {
            if (_hash != null && hash.SequenceEqual(_hash)) return _cached;
            using var input = new MemoryStream(bytes, 0, length, false);
            try { _cached = Parse(input); }
            catch (XmlException) { _cached = default; }
            _hash = hash.ToArray();
            return _cached;
        }
    }

    private static AuraProfile Parse(Stream input)
    {
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = MaxLength, XmlResolver = null
        });
        var root = XElement.Load(reader);
        static string? Field(XElement parent, string name) =>
            parent.Elements(name).Take(2).ToArray() is [var node] && !node.HasElements ? node.Value : null;
        static XElement? Entry(XElement parent, string name, string key) =>
            parent.Elements(name).Where(e => (string?)e.Attribute("key") == key).Take(2).ToArray()
                is [var node] ? node : null;

        if (root.Name != "root" || Field(root, "header") != "ASUS_AURA" ||
            Entry(root, "device", "Group") is not { } group) return default;
        string? enabled = Field(group, "isenabled");
        if (enabled is not ("0" or "1")) return default;
        var result = new AuraProfile(enabled == "0", AuraPreset.Unknown);

        // Match the S0 layout verified with both settings on the same controller.
        // Non-S0 is independent. Never infer an off preset from black RGB values.
        if (Field(root, "version") != "1.2" ||
            Entry(root, "ingroupdevice", "Mainboard_Master")?.Value != "0" ||
            Entry(root, "ingroupdevice", "AddressableStrip")?.Value != "8" ||
            Entry(group, "scene", "S0") is not { } scene || Field(scene, "state") != "S0" ||
            scene.Elements("mode").Take(2).ToArray() is not [var mode]) return result;
        return result with
        {
            Preset = (enabled, (string?)mode.Attribute("key")) switch
            {
                ("0", "1") => AuraPreset.Dark,
                ("1", "100") => AuraPreset.Static,
                _ => AuraPreset.Unknown
            }
        };
    }
}
