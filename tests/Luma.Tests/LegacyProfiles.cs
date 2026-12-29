using System.Buffers.Binary;
using System.Text;

namespace Luma.Tests;

internal static partial class OpenRgbChecks
{
    private static byte[] Orp(int version, params byte[][] controllers)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write("OPENRGB_PROFILE\0"u8);
        writer.Write(version);
        foreach (var controller in controllers) writer.Write(controller);
        return output.ToArray();
    }

    // Minimal independent file with an inactive direct mode, a fixed active
    // palette and a different controller buffer. ORP 1 omits the vendor.
    private static byte[] OrpDevice(int version, int source = 2, int index = 1, int first = 0x030201)
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer);
        w.Write(0); w.Write(5);
        Text(w, "private-device");
        if (version >= 2) Text(w, "private-brand");
        foreach (var item in new[] { "old", "", "private-serial", "private-path" }) Text(w, item);
        w.Write((ushort)2); w.Write(index);
        w.Write(ModeBytes(version, "Direct"));
        Text(w, "Palette");
        w.Write(19); w.Write(version >= 3 ? 80 : 64); w.Write(0); w.Write(100);
        if (version >= 3) { w.Write(90); w.Write(10); }
        w.Write(1); w.Write(3); w.Write(45);
        if (version >= 3) w.Write(70);
        w.Write(0); w.Write(source);
        w.Write((ushort)3); w.Write(first); w.Write(first); w.Write(0x0000FF);
        w.Write((ushort)1);
        Text(w, "Matrix"); w.Write(2); w.Write(3); w.Write(3); w.Write(3);
        w.Write((ushort)20); w.Write(1); w.Write(3); w.Write(0); w.Write(1); w.Write(2);
        if (version >= 4) { w.Write((ushort)1); Text(w, "Segment"); w.Write(1); w.Write(0); w.Write(3); }
        if (version >= 5) w.Write(0);
        w.Write((ushort)3);
        for (int i = 0; i < 3; i++) { Text(w, "key"); w.Write(i); }
        w.Write((ushort)3); w.Write(0); w.Write(0xFF0000); w.Write(0x00FF00);
        if (version >= 5) { w.Write((ushort)1); Text(w, "private-label"); w.Write(1); }
        var result = buffer.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(result, result.Length);
        return result;
    }

    private static void RegisterProfiles(Action<string, Action> test)
    {
        test("Legacy ORP 1–5 read active mode, matrix, segments, firmware brightness and per-pixel colors only", () =>
        {
            for (int v = 1; v <= 5; v++)
            {
                var mode = OrpDevice(v);
                var file = Orp(v, mode, OrpDevice(v, source: 3), OrpDevice(v, index: -1),
                    OrpDevice(v, index: 0), mode);
                var imported = SceneFile.Parse(file);
                Equal("OpenRGB", imported.Source);
                Equal(2, imported.Scenes.Length);
                var a = imported.Scenes[0];
                var b = imported.Scenes[1];
                Equal(new Rgb(1, 2, 3), a.Color);
                Equal(new Rgb(255, 0, 0), a.Secondary);
                Equal(v >= 3 ? 25 : 100, a.Brightness);
                Equal(new Rgb(0, 0, 255), b.Color);
                Equal(new Rgb(0, 255, 0), b.Secondary);
                Equal(v >= 3 ? 84 : 100, b.Brightness);
                True(imported.Scenes.All(s => s.Effect == Effect.Solid));
                True(!Encoding.UTF8.GetString(SceneFile.Export(imported.Scenes)).Contains("private-"));
            }
        });
        test("Legacy ORP 2–5 also accept the independent SDK fixtures, retaining explicit black", () =>
        {
            for (int v = 2; v <= 5; v++)
            {
                var file = Orp(v, Description(v, "Direct", zones: 2, leds: 5, location: "never exported"));
                var scene = SceneFile.Parse(file).Scenes.Single();
                Equal(Rgb.Black, scene.Color);
                Equal(Rgb.Black, scene.Secondary);
                Equal(v >= 3 ? 84 : 100, scene.Brightness);
            }
        });
        test("Legacy ORP fails closed at every truncation and on a malformed second controller", () =>
        {
            static void Reject(byte[] file) => Throws<InvalidDataException>(() => SceneFile.Parse(file));
            var device = OrpDevice(5);
            var valid = Orp(5, device);
            for (int i = 0; i < valid.Length; i++) Reject(valid[..i]);
            var badHeader = valid.ToArray();
            badHeader[15] = 1;
            Reject(badHeader);
            foreach (int v in new[] { 0, 6, 7, -1 }) Reject(Orp(v, device));
            foreach (int size in new[] { 0, 3, 4, device.Length - 1, device.Length + 1, int.MaxValue, -1 })
            {
                var bad = device.ToArray();
                BinaryPrimitives.WriteInt32LittleEndian(bad, size);
                Reject(Orp(5, device, bad));
            }
            Reject(Orp(5, device, OrpDevice(5, index: 2)));
            Reject(Orp(5, device, OrpDevice(5, source: 4)));
            Reject(Orp(5, device, OrpDevice(5, first: -1)));
            Reject(Orp(5, OrpDevice(5, source: 0)));
            Reject(Orp(5, device, [1]));
            Reject(Orp(5, Enumerable.Repeat(device, 257).ToArray()));
        });
    }
}
