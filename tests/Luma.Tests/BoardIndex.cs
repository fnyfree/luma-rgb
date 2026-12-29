using System.Globalization;

namespace Luma.Tests;

// Exercise the public table against the actual matchers. Documentation is
// deliberately never parsed by the shipping application or used to allow IO.
internal static class BoardIndex
{
    internal static void Verify()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var counts = new Dictionary<string, int>();
        foreach (string line in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "BOARDS.md")))
        {
            if (!line.StartsWith("| ", StringComparison.Ordinal) || line.StartsWith("| ---", StringComparison.Ordinal) ||
                line.StartsWith("| 主板或控制器", StringComparison.Ordinal)) continue;
            var fields = line.Trim('|').Split('|', StringSplitOptions.TrimEntries);
            True(fields.Length == 6, line);
            string name = fields[0], usb = fields[1], route = fields[2], ports = fields[3];
            True(keys.Add(name + "/" + usb), line);
            string vid = usb[..4], pid = usb[5..];
            True(usb.Length == 9 && usb[4] == ':', line);
            string path = $@"HID: \\?\HID#VID_{vid}&PID_{pid}#fixture";
            int modes = int.Parse(fields[5], CultureInfo.InvariantCulture);
            ushort product = ushort.Parse(pid, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            string family = vid == "048D" ? pid : vid;
            counts[family] = counts.GetValueOrDefault(family) + 1;
            if (vid == "0B05")
            {
                bool header = AuraProtocol.Addressable(product);
                True(header != AuraProtocol.Supported(product), line);
                True(name == (header ? "Aura 独立灯口" : "Aura 主板") && route == (header ? "实验" : "自动"), line);
                True(ports == "ARGB 1–4" && fields[4] == "1–4", line);
                for (int length = 1; length <= 4; length++)
                {
                    var aura = AsusHeaders.Match("Board", header ? "ASUS Board Addressable" : "ASUS Board", "ASUS",
                        header ? "ASUS Aura USB Device" : "ASUS Aura USB Mainboard Device", path, length, modes, 0);
                    True(aura?.Count(z => z.Number > 0) == length, line);
                }
                continue;
            }

            int zones = int.Parse(fields[4], CultureInfo.InvariantCulture);
            SdkZoneSpec[]? layout;
            if (vid == "048D")
            {
                True(route == "整板实验" && GigabyteHeaders.Product(name) == product, line);
                True(GigabyteHeaders.Product(name + " unknown revision") == 0, line);
                layout = GigabyteHeaders.Match(name, name, "Gigabyte", "ITE", path, zones, modes, 0);
                True(layout != null && layout.SequenceEqual(GigabyteHeaders.Candidate(name, product) ?? []), line);
                True(GigabyteHeaders.Candidate(name, 0) == null, line);
                True(ports == (pid == "5702" ? "D_LED 1–2" : "ARGB_V2 1–3"), line);
                True(layout?.Count(z => z.Number > 0) == (pid == "5702" ? 2 : 3), line);
            }
            else
            {
                bool shared = vid == "0DB0";
                True((vid is "0DB0" or "1462") && route == (shared ? "直控实验" : "无"), line);
                string board = shared ? name : $"Board ({name})";
                True(MysticProtocol.PortCount(board) == (shared ? zones : 0), line);
                True(MysticProtocol.PortCount(board + " unknown revision") == 0, line);
                if (shared) True(product == MysticProtocol.Product && MysticProtocol.PortCount("MSI " + board) == zones, line);
                layout = MsiHeaders.Match(board, shared ? "MSI Mystic Light Device (761-byte)" :
                    "MSI Mystic Light Device (185-byte)", path, zones, modes, 0);
                ushort vendor = ushort.Parse(vid, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
                True(layout != null && layout.SequenceEqual(MsiHeaders.Candidate(board, vendor, product) ?? []), line);
                True(MsiHeaders.Candidate(board, vendor, 0xFFFF) == null, line);
                int headers = layout?.Count(z => z.Number > 0) ?? 0;
                True(shared ? headers == 4 && ports == "JARGB 1–3、JAF" :
                    headers is 2 or 3 && ports == $"JRAINBOW 1–{headers}", line);
            }
            True(layout?.Length == zones, line);
        }
        Equal(5, counts.Count);
        Equal(9, counts["0B05"]);
        Equal(35, counts["0DB0"]);
        Equal(27, counts["1462"]);
        Equal(114, counts["5702"]);
        Equal(33, counts["5711"]);
    }
}
