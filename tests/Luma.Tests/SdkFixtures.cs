using System.IO;
using System.Text;

namespace Luma.Tests;

// Independent SDK descriptions shared by the byte checks and loopback timing probe.
internal static partial class OpenRgbChecks
{
    private static void Text(BinaryWriter w, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text + '\0');
        w.Write((ushort)bytes.Length);
        w.Write(bytes);
    }

    private static byte[] ModeBytes(int v, string name, bool save = false)
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer);
        bool direct = name == "Direct";
        Text(w, name);
        if (v < 6) w.Write(19); // opaque value
        w.Write((save ? 512 : 0) | (direct ? 32 : 64) | (v >= 3 ? 16 : 0));
        w.Write(5); w.Write(8);
        if (v >= 3) { w.Write(0); w.Write(100); }
        w.Write(direct ? 0 : 2); w.Write(direct ? 0 : 3);
        w.Write(6);
        if (v >= 3) w.Write(84);
        w.Write(0); w.Write(direct ? 1 : 2);
        w.Write((ushort)0);
        return buffer.ToArray();
    }

    internal static byte[] Description(int v, string mode, int type = 1, bool hidden = false,
        int zones = 0, bool autoSave = false, bool effectsOnly = false, int leds = 2,
        string location = "slot", string vendor = "Fixture")
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer);
        w.Write(0); w.Write(type);
        foreach (var s in new[] { "Desk", vendor, "", "0.9", "identifier", location }) Text(w, s);
        w.Write((ushort)1); w.Write(0); w.Write(ModeBytes(v, mode, autoSave));
        w.Write((ushort)Math.Max(zones, 1));
        for (int i = 0; i < Math.Max(zones, 1); i++)
        {
            Text(w, $"Zone {i}"); w.Write(1); w.Write(1); w.Write(Math.Max(32, leds));
            w.Write(effectsOnly ? 30 : zones == 0 ? leds : 1);
            w.Write((ushort)0);
            if (v >= 4)
            {
                w.Write((ushort)1); Text(w, "segment"); w.Write(0); w.Write(0); w.Write(1);
                if (v >= 6) { w.Write((ushort)12); w.Write(1); w.Write(1); w.Write(0); w.Write(0); }
            }
            if (v >= 5) w.Write(effectsOnly ? 1 : 0);
            if (v >= 6)
            {
                w.Write(-1);
                w.Write((ushort)(zones == 0 ? 0 : 1));
                if (zones > 0) w.Write(ModeBytes(v, "Fixed", autoSave && i == 0));
                Text(w, "灯带");
            }
        }
        w.Write((ushort)leds);
        for (int i = 0; i < leds; i++) { Text(w, "RGB"); if (v < 6) w.Write(i); }
        w.Write((ushort)leds);
        for (int i = 0; i < leds; i++) w.Write(0);
        if (v >= 5) { w.Write((ushort)1); Text(w, "Label"); w.Write(hidden ? 8 : 1); }
        if (v >= 6) { Text(w, "书桌"); w.Write(3); w.Write("{}\0"u8); }
        var bytes = buffer.ToArray();
        BitConverter.GetBytes(bytes.Length).CopyTo(bytes, 0);
        return bytes;
    }

    private const string AsusProduct = "Fixture Board";

    internal static byte[] AsusPorts(int[] lengths, string pid = "19AF", bool legacy = false, string vid = "0B05",
        string vendor = "ASUS", int modeCount = 19, int activeMode = 0, int directFlags = 32, int controllerFlags = 1,
        string? lastName = null, int lastMaximum = 500, int lastFlags = 62, bool lastMatrix = false,
        bool lastMode = false, bool extraColor = false, bool fixedFirst = false, string firmware = "")
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer);
        w.Write(0); w.Write(0);
        Text(w, "ASUS " + AsusProduct + (legacy ? " Addressable" : ""));
        Text(w, vendor);
        Text(w, legacy ? "ASUS Aura USB Device" : "ASUS Aura USB Mainboard Device");
        Text(w, firmware); Text(w, ""); Text(w, $@"HID: \\?\hid#vid_{vid}&pid_{pid}&mi_00#fixture");
        w.Write((ushort)modeCount); w.Write(activeMode);
        for (int i = 0; i < modeCount; i++)
        {
            Text(w, i == 0 ? "Direct" : $"Effect {i}");
            w.Write(i == 0 ? directFlags : 0); w.Write(new byte[9 * 4]);
            w.Write(i == 0 ? 1 : 0); w.Write((ushort)0);
        }
        w.Write((ushort)lengths.Length);
        for (int i = 0; i < lengths.Length; i++)
        {
            if (i == 0 && fixedFirst)
            {
                Text(w, "Aura Mainboard");
                w.Write(1); w.Write(lengths[i]); w.Write(lengths[i]); w.Write(lengths[i]);
                w.Write((ushort)0); w.Write((ushort)0); w.Write(0);
                w.Write(-1); w.Write((ushort)0); Text(w, "");
                continue;
            }
            bool last = i == lengths.Length - 1;
            int number = fixedFirst ? i : i + 1;
            Text(w, last && lastName != null ? lastName : $"Addressable RGB Header {number}");
            w.Write(1); w.Write(0); w.Write(last ? lastMaximum : 500); w.Write(lengths[i]);
            if (last && lastMatrix) { w.Write((ushort)12); w.Write(1); w.Write(1); w.Write(0); }
            else w.Write((ushort)0);
            w.Write((ushort)0);
            w.Write((last ? lastFlags : 62) | (lengths[i] > 0 ? 4096 : 0));
            w.Write(-1); w.Write((ushort)(last && lastMode ? 1 : 0));
            if (last && lastMode) w.Write(ModeBytes(6, "Fixed"));
            Text(w, "");
        }
        int colors = lengths.Sum();
        w.Write((ushort)colors);
        for (int i = 0; i < colors; i++) Text(w, "LED");
        if (extraColor) colors++;
        w.Write((ushort)colors); w.Write(new byte[4 * colors]);
        w.Write((ushort)0); w.Write(controllerFlags); Text(w, "Desk"); w.Write(0);
        var bytes = buffer.ToArray();
        BitConverter.GetBytes(bytes.Length).CopyTo(bytes, 0);
        return bytes;
    }
}
