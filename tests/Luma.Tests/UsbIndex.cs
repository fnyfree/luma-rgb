using System.Globalization;

namespace Luma.Tests;

// The documentation is a test input only. Check both directions, including
// the gaps between neighboring product revisions and the ends of ranges.
internal static class UsbIndex
{
    private static ushort Hex(string token) => ushort.Parse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private static IEnumerable<ushort> Read(string token, bool prefix)
    {
        if (prefix)
        {
            True(token.Length == 3, token);
            for (int i = 0; i <= 2; i++) yield return (ushort)(Hex(token) * 16 + i);
            yield break;
        }
        var range = token.Split('–');
        True(range.Length is 1 or 2 && range.All(s => s.Length == 4), token);
        int first = Hex(range[0]), last = Hex(range[^1]);
        True(first <= last, token);
        for (int pid = first; pid <= last; pid++) yield return (ushort)pid;
    }

    internal static void Verify()
    {
        var guide = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "INTEGRATIONS.md"));
        void Match(ushort vendor, Func<ushort, bool> matches, bool pairs = false)
        {
            string id = vendor.ToString("X4", CultureInfo.InvariantCulture);
            var line = guide.Single(s => pairs
                ? s.StartsWith("| ", StringComparison.Ordinal) && s.Contains($"`{id}:")
                : s.StartsWith("- **", StringComparison.Ordinal) && s.Contains($" {id}**"));
            var fields = line.Split('`');
            True(fields.Length % 2 == 1, line);
            HashSet<ushort> documented = [];
            for (int i = 1; i < fields.Length; i += 2)
            {
                if (pairs && !fields[i].StartsWith(id + ":", StringComparison.Ordinal)) continue;
                string list = pairs ? fields[i][5..] : fields[i];
                foreach (string token in list.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    foreach (ushort value in Read(token, vendor == WootingProtocol.Vendor))
                        True(documented.Add(value), $"Repeated ID {id}:{value:X4}");
            }
            True(documented.Count > 0, line);
            for (int i = 0; i <= ushort.MaxValue; i++)
                if (matches((ushort)i) != documented.Contains((ushort)i))
                    throw new InvalidOperationException($"USB table mismatch at {id}:{i:X4}");
        }

        Match(MysticProtocol.Vendor, p => p == MysticProtocol.Product, true);
        Match(PolychromeProtocol.Vendor, PolychromeProtocol.Supported, true);
        Match(UniHubProtocol.Vendor, UniHubProtocol.Supported, true);
        Match(NzxtProtocol.Vendor, p => NzxtProtocol.Channels(p) > 0);
        Match(CorsairProtocol.Vendor, p => CorsairProtocol.Ports(p) > 0);
        Match(0x1038, SteelSeriesUsb.Native);
        Match(ChromaProtocol.Vendor, p => ChromaProtocol.Find(p) != null);
        Match(LogitechProtocol.Vendor, LogitechProtocol.Supported);
        Match(WootingProtocol.Vendor, WootingProtocol.Supported);
        Match(KeychronProtocol.Vendor, KeychronProtocol.Supported);
    }
}
