namespace Luma.Tests;

internal static partial class OpenRgbChecks
{
    private const string GamingX = "B650 GAMING X AX V2";
    private const string Elite = "X870 AORUS ELITE WIFI7";

    internal static void RegisterGigabyteHeaders(Action<string, Action> test, Action<string, Func<Task>> asyncTest)
    {
        test("Gigabyte IT5702 matches both D_LED headers and every fixed section in order", () =>
        {
            (string Name, int Modes, string[] Fixed)[] boards =
            [
                ("B760 AORUS ELITE AX", 7, ["LED_C1", "LED_C2"]),
                ("Z790 UD AX", 7, ["LED_C1", "LED_C2"]),
                (GamingX, 7, ["LED_C1", "LED_CPU", "LED_C2"]),
                ("B550M DS3H", 7, ["LED_C1", "LED_CPU", "LED_C2"]),
                ("X570S AERO G", 9, ["LED_C1", "LED_CPU", "LED_C2"]),
                ("A520 AORUS ELITE", 7, ["LED_C1", "Chipset Accent", "LED_C2"]),
                ("Z790 AORUS ELITE AX ICE", 9, ["LED_C1", "Chipset Accent", "LED_C2"]),
                ("B650M AORUS ELITE AX", 9, ["LED_C1", "LED_CPU", "Chipset Accent", "LED_C2"])
            ];
            foreach (var (name, modes, fixedNames) in boards)
            {
                var bytes = FusionBoard(name, [12, 0], fixedNames, modes);
                var board = OpenRgbController.Parse(bytes, 6, name);
                True(board.Reason == null && board.Writes.Select(w => w.Code).SequenceEqual([1100, 1050]));
                True(board.Device.Headers is
                    [{ Zone: 0, Number: 1, First: 0, Count: 12, Maximum: 240 },
                     { Zone: 1, Number: 2, First: 12, Count: 0, Maximum: 240 }]);
                True(board.Device.Sections.Skip(1).Select(s => s.Name).SequenceEqual(fixedNames));
                Equal(12 + fixedNames.Length, board.Device.LedCount);
            }
        });

        test("Gigabyte IT5711 distinguishes three ARGB_V2 ports from the fixed chipset and LED_C", () =>
        {
            const string eagle = "B850 EAGLE WIFI6E";
            var off = OpenRgbController.Parse(FusionBoard(eagle, [0, 0, 0], ["LED_C"], 7), 6, eagle).Device;
            Equal(3, off.Headers.Length);
            Equal("LED_C", off.Sections.Single().Name);
            var enabled = OpenRgbController.Parse(FusionBoard(eagle, [1, 2, 240], ["LED_C"], 7), 6, eagle).Device;
            Equal(off.Sections[0].Id, enabled.Sections[^1].Id);
            Equal(243, enabled.Sections[^1].First);
            foreach (var name in new[] { Elite, "B850M AORUS ELITE WIFI6E ICE", "X870M AORUS ELITE WIFI7" })
            {
                var board = OpenRgbController.Parse(FusionElite([0, 3, 1], name), 6, name).Device;
                True(board.Headers.Select(h => h.Number).SequenceEqual([1, 2, 3]));
                True(board.Headers.All(h => h.Maximum == 240));
                Equal(board.Sections[0].Id, board.Headers[1].Section);
                Equal(3, board.Headers[2].First);
                Equal(4, board.Sections[^2].First);
                Equal("Chipset Accent", board.Sections[^2].Name);
            }
        });

        test("Gigabyte refuses mismatched DMI, ambiguous models, PID aliases and incomplete maps", () =>
        {
            byte[] sample = FusionBoard();
            Equal(0, OpenRgbController.Parse(sample, 6).Device.Headers.Length);
            Equal(0, OpenRgbController.Parse(sample, 6, "B650 GAMING X AX").Device.Headers.Length);
            foreach (string name in new[] { GamingX + " rev. 1", "GC-USB" })
                Equal(0, OpenRgbController.Parse(FusionBoard(name), 6, name).Device.Headers.Length);
            const string ambiguous = "Z690 AORUS ELITE AX", unregistered = "X570S UD";
            Equal(0, OpenRgbController.Parse(FusionBoard(ambiguous, fixedNames: ["LED_C1", "LED_C2"]), 6,
                ambiguous).Device.Headers.Length);
            Equal(0, OpenRgbController.Parse(FusionBoard(unregistered, modeCount: 9), 6,
                unregistered).Device.Headers.Length);
            foreach (var bytes in new[]
            {
                FusionBoard(pid: "5711"), FusionBoard(pid: "57020"), FusionBoard(pid: "8297"),
                FusionBoard(vendor: "GIGABYTE"), FusionBoard(description: ""), FusionBoard(description: new string('x', 29)),
                FusionBoard(fixedNames: ["LED_C1", "Chipset Accent", "LED_C2"]),
                FusionBoard(fixedNames: ["LED_C1", "LED_CPU"]), FusionBoard(modeCount: 9),
                FusionBoard(lengths: [0, 241]), FusionBoard(lengths: [512, 0])
            }) Equal(0, OpenRgbController.Parse(bytes, 6, GamingX).Device.Headers.Length);
            Equal(0, OpenRgbController.Parse(FusionBoard(Elite, [0, 0, 0], ["LED_C"], 7), 6, Elite).Device.Headers.Length);
            Equal(0, OpenRgbController.Parse(FusionBoard(Elite, [0, 0, 0], ["Chipset Accent", "LED_C"], 11,
                pid: "5702"), 6, Elite).Device.Headers.Length);
        });

        test("Gigabyte refuses unsafe controller and per-zone modes and malformed final zones", () =>
        {
            foreach (var fault in Enum.GetValues<FusionFault>())
            {
                if (fault == FusionFault.None) continue;
                True(OpenRgbController.Parse(FusionBoard(fault: fault), 6, GamingX).Device.Headers.Length == 0, fault.ToString());
                True(OpenRgbController.Parse(FusionElite([0, 1, 0], fault: fault), 6, Elite).Device.Headers.Length == 0,
                    $"IT5711 {fault}");
            }
        });

        asyncTest("Gigabyte SDK 6 resizes only requested ports and revalidates the fixed layout", async () =>
        {
            using var peer = new HeaderPeer();
            var before = FusionElite([16, 0, 0]);
            var after = FusionElite([16, 0, 240]);
            string id = OpenRgbController.Parse(before, 6, Elite).Device.Id;
            var apply = OpenRgbOutput.SetHeaderLengthsAsync(peer.Port, id,
                [new(0, 1, 16, 16), new(1, 2, 0, 0), new(2, 3, 0, 240)], peer.Token, Elite);
            await peer.Accept(before);
            await peer.Resize(2, 240, after);
            await peer.Accept(after);
            await apply;
            await peer.ExpectClosed();

            var data = FusionBoard();
            id = OpenRgbController.Parse(data, 6, GamingX).Device.Id;
            var change = OpenRgbOutput.SetHeaderLengthsAsync(peer.Port, id,
                [new(0, 1, 0, 64), new(1, 2, 1, 42)], peer.Token, GamingX);
            await peer.Accept(data);
            await peer.Resize(0, 64);
            await peer.Accept(FusionBoard(lengths: [64, 1], fault: FusionFault.FixedName));
            await ThrowsAsync<IOException>(() => change);
            await peer.ExpectClosed();
        });
    }

    private enum FusionFault
    {
        None, Hidden, Virtual, Remote, NonBoard, Active, AutoSave, Brightness, WrongMode, ZoneEffect, ZoneModes,
        ZoneBrightness, ZoneAutoSave, FixedName, FixedType, Segmented, SizeFlag, Maximum, ExtraColor
    }

    private static byte[] FusionElite(int[] lengths, string name = Elite, FusionFault fault = FusionFault.None) =>
        FusionBoard(name, lengths, ["Chipset Accent", "LED_C"], 11, fault: fault);

    // Independent SDK 6 fixtures. A 5711 supports extra whole-device waves on selected boards,
    // but per-zone lists always contain the same seven modes, including Direct and Static.
    private static byte[] FusionBoard(string model = GamingX, int[]? lengths = null, string[]? fixedNames = null,
        int modeCount = 7, string? pid = null, string vendor = "Gigabyte", string description = "Fusion USB fixture",
        FusionFault fault = FusionFault.None)
    {
        lengths ??= [0, 1];
        fixedNames ??= ["LED_C1", "LED_CPU", "LED_C2"];
        bool three = lengths.Length == 3;
        pid ??= three ? "5711" : "5702";
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer);
        void Modes(int count, bool zone)
        {
            string[] names = ["Direct", "Static", "Breathing", "Flashing", "Color Cycle", "Double Flash", "Random",
                "Wave 1", "Wave 2", "Wave 3", "Wave 4"];
            int[] flags = [48, 80, 209, 209, 17, 209, 16, 1040, 1040, 1040, 1040];
            // Device mode count precedes active mode. Zone mode count follows it.
            if (zone) w.Write((ushort)count);
            for (int i = 0; i < count; i++)
            {
                int index = count == 9 && i >= 7 ? i == 7 ? 8 : 10 : i;
                int bits = flags[index] | (three && index > 0 ? 256 : 0);
                if (index == 6 && fault == (zone ? FusionFault.ZoneAutoSave : FusionFault.AutoSave)) bits |= 512;
                int speed = (bits & 1) != 0 ? 4 : 0;
                int specific = (bits & 64) != 0 ? 1 : 0;
                int max = index == 2 ? 100 : 255;
                Text(w, index == 0 && fault == FusionFault.WrongMode ? "Custom" : names[index]);
                w.Write(bits); w.Write(speed > 0 ? 9 : 0); w.Write(0); w.Write(0); w.Write(max);
                w.Write(specific); w.Write(specific); w.Write(speed);
                w.Write(index == 0 && fault == (zone ? FusionFault.ZoneBrightness : FusionFault.Brightness) ? 0 : max);
                w.Write(0); w.Write(index == 0 ? 1 : 2 * specific); w.Write((ushort)specific);
                if (specific != 0) w.Write(0);
            }
        }
        w.Write(0); w.Write(fault == FusionFault.NonBoard ? 4 : 0);
        Text(w, model); Text(w, vendor); Text(w, description); Text(w, "1.0.0.0"); Text(w, "0x01020304");
        Text(w, @"HID: \\?\hid#vid_048d&pid_" + pid + (three ? "&mi_00#fixture" : "#fixture"));
        w.Write((ushort)modeCount); w.Write(fault == FusionFault.Active ? 1 : 0);
        Modes(modeCount, false);
        int zones = lengths.Length + fixedNames.Length;
        w.Write((ushort)zones);
        for (int i = 0; i < zones; i++)
        {
            bool port = i < lengths.Length, last = i == zones - 1;
            string name = port ? (three ? "ARGB_V2_" : "D_LED") + (i + 1) : fixedNames[i - lengths.Length];
            Text(w, last && fault == FusionFault.FixedName ? "Other" : name);
            w.Write(port ? fault == FusionFault.Segmented ? 4 : 1 : last && fault == FusionFault.FixedType ? 1 : 0);
            w.Write(port ? 0 : 1);
            w.Write(port ? fault == FusionFault.Maximum ? 240 : three ? 256 : 1024 : 1);
            w.Write(port ? lengths[i] : 1);
            w.Write((ushort)0); w.Write((ushort)0);
            // Include both untouched zeros and the configured zeros left after a resize.
            w.Write(port ? 62 | ((lengths[i] > 0 || three) && fault != FusionFault.SizeFlag ? 4096 : 0) : 0);
            w.Write(last && fault == FusionFault.ZoneEffect ? 1 : three ? 0 : -1);
            Modes(last && fault == FusionFault.ZoneModes ? 6 : 7, true);
            Text(w, "");
        }
        int count = lengths.Sum() + fixedNames.Length;
        w.Write((ushort)count);
        for (int i = 0; i < count; i++) Text(w, "LED");
        if (fault == FusionFault.ExtraColor) count++;
        w.Write((ushort)count); w.Write(new byte[count * 4]); w.Write((ushort)0);
        int controllerFlags = fault switch
        {
            FusionFault.Hidden => 8, FusionFault.Virtual => 4, FusionFault.Remote => 2, _ => 1
        };
        w.Write(controllerFlags | (1 << 17)); Text(w, ""); w.Write(0);
        var bytes = buffer.ToArray();
        BitConverter.GetBytes(bytes.Length).CopyTo(bytes, 0);
        return bytes;
    }
}
