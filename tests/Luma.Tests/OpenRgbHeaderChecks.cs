using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Luma.Tests;

internal static partial class OpenRgbChecks
{
    private sealed class SdkFixture : IOutputFactory
    {
        public Func<long>? ModeClock { get; init; }
        public string? Conflict(OutputKind kind) => null;
        public async Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken token)
        {
            var sdk = await OpenRgbOutput.ConnectAsync(settings.SdkPort, token, localBoard: MsiModel);
            if (ModeClock != null) sdk.ModeClock = ModeClock;
            return sdk;
        }
    }

    private static void RegisterHeaders(Action<string, Action> test, Action<string, Func<Task>> asyncTest)
    {
        asyncTest("Mystic Light reservation never selects, resizes, colors or blacks out the board alongside RAM", async () =>
        {
            foreach (var board in new[] { MsiBoard(), MsiBoard([0, 20, 0, 15]) })
            {
                using var peer = new HeaderPeer();
                var join = OpenRgbOutput.ConnectAsync(peer.Port, peer.Token, localBoard: MsiModel, preserveMsiBoard: true);
                await peer.Accept(board, BoardOrRam(address: "0x71"));
                using var sdk = await join;
                True(!sdk.OnlyMemory && !sdk.ExcludesMotherboards && sdk.Devices.Single().Category == DeviceClass.Memory);
                True(sdk.Skipped.Single() is { Cause: SkipCause.ReservedMsi, Device.Headers.Length: 0 });
                await ThrowsAsync<IOException>(() => sdk.ApplyDeviceAsync(sdk.Skipped[0].Device.Id, Rgb.White, peer.Token).AsTask());
                var lit = sdk.ApplyAsync(Rgb.White, [], HeaderPhase.Colors, peer.Token);
                await peer.Expect(2, 1100);
                await peer.Expect(2, 1050);
                await lit;
                var off = sdk.ApplyAsync(Rgb.Black, [], peer.Token);
                Equal((byte)0, (await peer.Expect(2, 1050))[6]);
                await off;
            }
        });
        asyncTest("Routed SDK 6 diagnostics keep the firmware layout when five peers accept a frame or all are skipped", async () =>
        {
            foreach (int count in new[] { 5, 0 })
            {
                using var peer = new HeaderPeer();
                var observed = new TaskCompletionSource<DeviceReport>(TaskCreationOptions.RunContinuationsAsynchronously);
                await using var router = new OutputRouter(new SdkFixture(), r =>
                {
                    if (r.State != ConnectionState.Searching) observed.TrySetResult(r);
                });
                router.Send(new Preferences { Output = OutputKind.OpenRgb, SdkPort = peer.Port }, Rgb.White);
                await peer.Accept([MsiBoard(), .. Enumerable.Range(0, count).Select(i => BoardOrRam(address: $"0x7{i}"))]);
                for (int i = 2; i <= count + 1; i++)
                {
                    await peer.Expect(i, 1100);
                    await peer.Expect(i, 1050);
                }
                var report = await observed.Task.WaitAsync(peer.Token);
                var source = report.Sources.Single();
                Equal(OutputKind.OpenRgb, source.Kind);
                Equal(6, source.SdkVersion);
                Equal(count, source.Devices);
                Equal(1, source.Skipped);
                True(report.Skipped.Single() is { Cause: SkipCause.InactiveHeaders, Device.Headers.Length: 4 });
                True(count == 5 ? source is { State: ConnectionState.Ready, Fault: null } :
                    source is { State: ConnectionState.Unavailable, Fault: { Stage: OutputStage.Enumerate,
                        Problem: OutputProblem.AllSkipped, RetrySeconds: 8 } });
                if (count == 0) await peer.ExpectClosed();
            }
        });
        test("ENE DIMM identity distinguishes the two controllers without exposing the bus path", () =>
        {
            var a = OpenRgbOutput.ParseController(BoardOrRam(address: "0x71"), out _, 6);
            var b = OpenRgbOutput.ParseController(BoardOrRam(address: "0x73"), out _, 6);
            Equal((byte?)0x71, a.MemoryAddress);
            Equal((byte?)0x73, b.MemoryAddress);
            True(a.Id != b.Id && !a.Id.Contains("PIIX4") && a.LedCount == 8);
            foreach (var wrong in new[] { "0x79", "0x7", "0x71/other", "", "0x71\n" })
                True(OpenRgbController.Parse(BoardOrRam(address: wrong), 6).Device.MemoryAddress == null);
        });
        test("Only named Aura USB linear connectors with exact ranges are configurable", () =>
        {
            var device = OpenRgbController.Parse(BoardOrRam([0, 120, 2]), 6).Device;
            Equal(3, device.Headers.Length);
            Equal(3, device.Sections.Length);
            Equal(1, device.UnconfiguredZones);
            Equal(125, device.LedCount);
            Equal(123, device.Headers[2].First);
            Equal(240, device.Headers[0].Maximum);
            Equal(device.Sections[1].Id, device.Headers[1].Section);
            var empty = OpenRgbController.Parse(BoardOrRam(), 6);
            Equal(device.Sections[0].Id, empty.Device.Sections.Single().Id);
            empty.Writes.Last().Paint(Rgb.White, empty.Device.Sections, 1);
            True(empty.Writes.Last().Body.Skip(6).All(x => x == 0));
            Equal(0, OpenRgbController.Parse(BoardOrRam([120], vendor: "Fixture"), 6).Device.Headers.Length);
            Equal(0, OpenRgbController.Parse(BoardOrRam([120], flags: 0), 6).Device.Headers.Length);
            Equal(0, OpenRgbController.Parse(BoardOrRam([120], flags: 3), 6).Device.Headers.Length);
            Equal(0, OpenRgbController.Parse(BoardOrRam([241]), 6).Device.Headers.Length);
            Equal(0, OpenRgbController.Parse(BoardOrRam([10, 12], duplicate: true), 6).Device.Headers.Length);
            Equal(0, OpenRgbController.Parse(BoardOrRam([10], wrongCount: true), 6).Device.Headers.Length);
            True(OpenRgbOutput.MatchesHeaders(device, [new(1, 1, 0, 120), new(2, 2, 120, 0), new(3, 3, 2, 2)]));
            True(!OpenRgbOutput.MatchesHeaders(device, [new(1, 1, 0, 120)]));
        });
        test("MSI 761 connectors require the exact local board, HID ID, direct mode and complete layout", () =>
        {
            var data = MsiBoard();
            var empty = OpenRgbController.Parse(data, 6, MsiModel);
            var device = empty.Device;
            True(empty.Reason != null && empty.Writes.Length == 0 && device.LedCount == 0);
            Equal("MSI", device.Detail);
            True(device.Headers.Select(h => h.Number).SequenceEqual([4, 1, 2, 3]));
            True(device.Headers.All(h => h.Maximum == 240 && h.Count == 0));
            var on = OpenRgbController.Parse(MsiBoard([12, 0, 240, 0]), 6, "MSI " + MsiModel);
            True(on.Reason == null && on.Device.Id == device.Id && on.Device.LedCount == 252);
            Equal(device.Headers[2].Section, on.Device.Sections[1].Id);
            Equal(12, on.Device.Headers[2].First);
            Equal(0, OpenRgbController.Parse(data, 6).Device.Headers.Length);
            Equal(0, OpenRgbController.Parse(data, 6, "MAG B850 TOMAHAWK WIFI (MS-7E62)").Device.Headers.Length);
            foreach (var mismatch in new[]
            {
                MsiBoard(vendor: "Vendor"), MsiBoard(description: "MSI Mystic Light Device (185-byte)"),
                MsiBoard(pid: "0077"), MsiBoard(pid: "00760"), MsiBoard(lastZone: "JARGB 2"),
                MsiBoard(lastType: 0), MsiBoard(zoneFlags: 1), MsiBoard(modeName: "Custom"),
                MsiBoard(modeFlags: 32 | 512), MsiBoard(controllerFlags: 8), MsiBoard(controllerFlags: 2),
                MsiBoard([0, 1, 0, 241]), MsiBoard([0, 1, 0, 0], extraColor: true), MsiBoard(extraLed: true)
            }) Equal(0, OpenRgbController.Parse(mismatch, 6, MsiModel).Device.Headers.Length);
        });
        test("MSI layouts distinguish boards that share a model code and preserve the fixed IO shield", () =>
        {
            var standard = MsiBoard();
            var shield = MsiBoard([0, 0, 0, 0, 10]);
            foreach (var model in new[]
            {
                "B840M GAMING WIFI6E (MS-7E76)", "MAG B850 TOMAHAWK MAX WIFI (MS-7E62)",
                "MPG B850I EDGE TI WIFI (MS-7E79)", "PRO X870-P WIFI (MS-7E47)",
                "MAG X870E TOMAHAWK WIFI (MS-7E59)", "MEG Z890 UNIFY-X (MS-7E20)"
            })
            {
                Equal(4, OpenRgbController.Parse(standard, 6, model).Device.Headers.Length);
                Equal(0, OpenRgbController.Parse(shield, 6, model).Device.Headers.Length);
            }
            foreach (var unknown in new[] { "MS-7E62", "MPG B850 EDGE TI WIFI", MsiModel + " V2", "MSI MSI " + MsiModel })
                Equal(0, OpenRgbController.Parse(standard, 6, unknown).Device.Headers.Length);
            const string edge = "MPG X870E EDGE TI WIFI (MS-7E59)";
            Equal(0, OpenRgbController.Parse(standard, 6, edge).Device.Headers.Length);
            Equal(0, OpenRgbController.Parse(MsiBoard([0, 0, 0, 0, 9]), 6, edge).Device.Headers.Length);
            var fixedOnly = OpenRgbController.Parse(shield, 6, edge);
            True(fixedOnly.Reason == null && fixedOnly.Device.Headers.Length == 4);
            True(fixedOnly.Device.Headers.All(h => h.Zone != 4));
            var section = fixedOnly.Device.Sections.Single();
            True(section.Name == "IO Shield" && section.Count == 10 && section.First == 0);
            var extended = OpenRgbController.Parse(MsiBoard([1, 4, 5, 6, 10]), 6, edge);
            Equal(4, extended.Device.Headers.Length);
            Equal(16, extended.Device.Sections[^1].First);
            Equal(section.Id, extended.Device.Sections[^1].Id);
        });
        test("MSI 185 validates the PID and full layout; only JRAINBOW connectors are editable", () =>
        {
            foreach (var (family, rgb, rainbow) in new[]
            {
                ("7C87 7D41 7D75 7D76 7D77 7D78 7D96 7E30", 2, 2),
                ("7D32 7D91 7E07", 1, 3),
                ("7C94 7D09 7D17 7D25 7D37 7D42 7D43 7D46 7D59 7D67 7D90 7D97 7D98 7D99 7E01 7E06", 1, 2)
            })
            foreach (var pid in family.Split(' '))
            {
                var data = Msi185(pid, rgb, rainbow);
                var match = OpenRgbController.Parse(data, 6, $"Fixture (MS-{pid})");
                True(match.Reason == null && match.Device.LedCount == rgb);
                Equal(rgb, match.Device.Sections.Length);
                Equal(rainbow, match.Device.Headers.Length);
                for (int i = 0; i < rainbow; i++)
                {
                    var header = match.Device.Headers[i];
                    Equal(i + rgb, header.Zone);
                    Equal(i + 1, header.Number);
                    Equal(i == 0 ? 200 : 240, header.Maximum);
                }
            }
            foreach (var wrong in new[]
            {
                Msi185("7D76"), Msi185("7D750"), Msi185("7D75", 1, 3), Msi185("7D75", 1, 2),
                Msi185(lastName: "JCORSAIR"), Msi185(max: 240), Msi185(firstLength: 201),
                Msi185(fixedFlags: 62), Msi185(flags: 544), Msi185(modes: 22), Msi185(vendorId: "0db0")
            }) Equal(0, OpenRgbController.Parse(wrong, 6, Tomahawk).Device.Headers.Length);
            Equal(0, OpenRgbController.Parse(Msi185("7E28"), 6, "PRO A620M-B (MS-7E28)").Device.Headers.Length);
        });
        asyncTest("MSI 185 resizing reads back JRAINBOW while preserving both fixed JRGB zones", async () =>
        {
            using var peer = new HeaderPeer();
            var board = Msi185();
            var info = OpenRgbController.Parse(board, 6, Tomahawk).Device;
            True(!OpenRgbOutput.MatchesHeaders(info, [new(2, 1, 0, 201), new(3, 2, 0, 0)]));
            True(!OpenRgbOutput.MatchesHeaders(info, [new(0, 1, 1, 0), new(3, 2, 0, 0)]));
            var set = OpenRgbOutput.SetHeaderLengthsAsync(peer.Port, info.Id,
                [new(2, 1, 0, 200), new(3, 2, 0, 0)], peer.Token, Tomahawk);
            await peer.Accept(board);
            var active = Msi185(firstLength: 200);
            await peer.Resize(2, 200, active);
            await peer.Accept(active);
            await set;
            await peer.ExpectClosed();
            var configured = OpenRgbController.Parse(active, 6, Tomahawk).Device;
            Equal(202, configured.LedCount);
            Equal(2, configured.Headers[0].First);
            True(configured.Sections.Take(2).SequenceEqual(info.Sections));
        });
        asyncTest("An inactive MSI board stays skipped and never receives a frame", async () =>
        {
            using var peer = new HeaderPeer();
            var connect = OpenRgbOutput.ConnectAsync(peer.Port, peer.Token, localBoard: MsiModel);
            await peer.Accept(MsiBoard(), BoardOrRam(address: "0x71"));
            using var sdk = await connect;
            True(!sdk.OnlyMemory && !sdk.ExcludesMotherboards && sdk.Devices.Single().Category == DeviceClass.Memory);
            Equal(4, sdk.Skipped.Single().Device.Headers.Length);
            Equal(SkipCause.InactiveHeaders, sdk.Skipped.Single().Cause);
            var frame = sdk.ApplyAsync(Rgb.White, [], HeaderPhase.Colors, peer.Token);
            await peer.Expect(2, 1100);
            await peer.Expect(2, 1050);
            await frame;
        });
        asyncTest("MSI fan identification uses JARGB 1–3 and JAF as port 4 while respecting exclusions", async () =>
        {
            using var peer = new HeaderPeer();
            var connect = OpenRgbOutput.ConnectAsync(peer.Port, peer.Token, localBoard: MsiModel);
            await peer.Accept(MsiBoard([2, 1, 0, 3]));
            using var sdk = await connect;
            var board = sdk.Devices.Single();
            var frame = sdk.ApplyAsync(Rgb.White, [board.Headers[1].Section], HeaderPhase.Colors, peer.Token);
            await peer.Expect(1, 1100);
            var bytes = await peer.Expect(1, 1050);
            await frame;
            Equal(6 + 6 * 4, bytes.Length);
            for (int i = 0; i < 6; i++)
            {
                int p = 6 + 4 * i;
                var expected = i == 2 ? Rgb.Black :
                    AuraProtocol.HeaderColor(i < 2 ? (byte)3 : (byte)2, HeaderPhase.Colors, default);
                Equal(expected, new Rgb(bytes[p], bytes[p + 1], bytes[p + 2]));
            }
        });
        asyncTest("Explicit MSI edits verify activation and the return to all ports disabled", async () =>
        {
            using var peer = new HeaderPeer();
            var empty = MsiBoard();
            var on = MsiBoard([0, 0, 36, 0]);
            var id = OpenRgbController.Parse(empty, 6, MsiModel).Device.Id;
            var enable = OpenRgbOutput.SetHeaderLengthsAsync(peer.Port, id, MsiChange(0, 36), peer.Token, MsiModel);
            await peer.Accept(empty);
            await peer.Resize(2, 36, on);
            await peer.Accept(on);
            await enable;
            await peer.ExpectClosed();
            var disable = OpenRgbOutput.SetHeaderLengthsAsync(peer.Port, id, MsiChange(36, 0), peer.Token, MsiModel);
            await peer.Accept(on);
            await peer.Resize(2, 0);
            await peer.Accept(MsiBoard(zoneFlags: 62 | 4096));
            await disable;
            await peer.ExpectClosed();
        });
        asyncTest("MSI edits reject conflicting identities, changed layouts, missing readback and excess lengths", async () =>
        {
            var data = MsiBoard();
            var id = OpenRgbController.Parse(data, 6, MsiModel).Device.Id;
            foreach (var error in new[] { "duplicate", "mixed", "stale", "size", "readback" })
            {
                using var peer = new HeaderPeer();
                var set = OpenRgbOutput.SetHeaderLengthsAsync(peer.Port, id, MsiChange(0, error == "size" ? 241 : 1),
                    peer.Token, MsiModel);
                if (error == "duplicate") await peer.Accept(data, data);
                else if (error == "mixed") await peer.Accept(data, MsiBoard([0, 0, 1, 0]));
                else if (error == "stale") await peer.Accept(MsiBoard([1, 0, 0, 0]));
                else await peer.Accept(data);
                if (error == "readback")
                {
                    await peer.Resize(2, 1);
                    await peer.Accept(data);
                }
                await ThrowsAsync<IOException>(() => set);
                await peer.ExpectClosed();
            }
        });
        asyncTest("A targeted memory update never selects a peer or sends it black", async () =>
        {
            using var peer = new HeaderPeer();
            var connect = OpenRgbOutput.ConnectAsync(peer.Port, peer.Token);
            await peer.Accept(BoardOrRam(address: "0x71"), BoardOrRam(address: "0x73"));
            using var sdk = await connect;
            var second = sdk.Devices[1].Id;
            await ThrowsAsync<IOException>(async () => await sdk.ApplyDeviceAsync("missing", Rgb.Black, peer.Token));
            var on = sdk.ApplyDeviceAsync(second, Rgb.White, peer.Token);
            await peer.Expect(2, 1100);
            var rgb = await peer.Expect(2, 1050);
            await on;
            Equal(8, (int)BitConverter.ToUInt16(rgb, 4));
            Equal((byte)255, rgb[6]);
            await sdk.ApplyDeviceAsync(second, Rgb.White, peer.Token);
            var off = sdk.ApplyDeviceAsync(second, Rgb.Black, peer.Token);
            True((await peer.Expect(2, 1050)).Skip(6).All(x => x == 0));
            await off;
            var first = sdk.ApplyDeviceAsync(sdk.Devices[0].Id, Rgb.Black, peer.Token);
            await peer.Expect(1, 1100);
            await peer.Expect(1, 1050);
            await first;
        });
        asyncTest("SDK Aura fan location changes only enabled headers and restores the static scene", async () =>
        {
            using var peer = new HeaderPeer();
            var connect = OpenRgbOutput.ConnectAsync(peer.Port, peer.Token);
            await peer.Accept(BoardOrRam([2, 1, 3]));
            using var sdk = await connect;
            var device = sdk.Devices.Single();
            var color = new Rgb(1, 2, 3);
            foreach (var phase in new[] { HeaderPhase.None, HeaderPhase.Colors, HeaderPhase.Dark, HeaderPhase.None })
            {
                string[] disabled = [device.Headers[1].Section];
                var frame = sdk.ApplyAsync(color, disabled, phase, peer.Token);
                if (!peer.Selected) await peer.Expect(1, 1100);
                byte[] pixels = await peer.Expect(1, 1050);
                await frame;
                for (int i = 0; i < 9; i++)
                {
                    int p = 6 + 4 * i;
                    var expected = i switch
                    {
                        < 3 => color,
                        5 => Rgb.Black,
                        _ => AuraProtocol.HeaderColor(i < 5 ? (byte)0 : (byte)2, phase, color)
                    };
                    Equal(expected, new Rgb(pixels[p], pixels[p + 1], pixels[p + 2]));
                }
                await sdk.ApplyAsync(color, disabled, phase, peer.Token);
            }
            var muted = sdk.ApplyAsync(color, [device.Id], HeaderPhase.Colors, peer.Token);
            True((await peer.Expect(1, 1050)).Skip(6).All(x => x == 0));
            await muted;
        });
        asyncTest("SDK sends full frames on both sides of the shared 4 KiB transfer buffer", async () =>
        {
            foreach (var count in new[] { 1018, 1019, 1200 })
            {
                using var peer = new HeaderPeer();
                var connect = OpenRgbOutput.ConnectAsync(peer.Port, peer.Token);
                await peer.Accept(BoardOrRam([count - 3], vendor: "Fixture"));
                using var sdk = await connect;
                var frame = sdk.ApplyAsync(new(11, 23, 37), [], peer.Token);
                await peer.Expect(1, 1100);
                var bytes = await peer.Expect(1, 1050);
                await frame;
                Equal(6 + count * 4, bytes.Length);
                Equal(bytes.Length, BitConverter.ToInt32(bytes));
                Equal(count, (int)BitConverter.ToUInt16(bytes, 4));
                True(bytes.AsSpan(^4).SequenceEqual(new byte[] { 11, 23, 37, 0 }));
            }
        });
        asyncTest("Each Aura resize reads back the entire layout, skips unchanged ports and permits zero", async () =>
        {
            using var peer = new HeaderPeer();
            var first = BoardOrRam([0, 2, 15]);
            string id = OpenRgbController.Parse(first, 6).Device.Id;
            var set = OpenRgbOutput.SetHeaderLengthsAsync(peer.Port, id,
                [new(1, 1, 0, 120), new(2, 2, 2, 2), new(3, 3, 15, 0)], peer.Token);
            await peer.Accept(first);
            var middle = BoardOrRam([120, 2, 15]);
            await peer.Resize(1, 120, middle);
            await peer.Accept(middle);
            await peer.Resize(3, 0);
            await peer.Accept(BoardOrRam([120, 2, 0]));
            await set;
        });
        asyncTest("Stale, ambiguous, overlong and negative SDK header edits fail before any resize", async () =>
        {
            foreach (var length in new[] { -1, 0, 241, 242 })
            {
                using var peer = new HeaderPeer();
                var board = BoardOrRam([0]);
                string id = OpenRgbController.Parse(board, 6).Device.Id;
                var set = OpenRgbOutput.SetHeaderLengthsAsync(peer.Port, id,
                    [new(1, 1, length == 0 ? 5 : 0, length == 242 ? 11 : length)], peer.Token);
                if (length == 242) await peer.Accept(board, board);
                else await peer.Accept(board);
                await ThrowsAsync<IOException>(() => set);
                await peer.ExpectClosed();
            }
        });
        asyncTest("Resize requires an ACK and readback before moving on to the next connector", async () =>
        {
            foreach (bool reject in new[] { false, true })
            {
                using var peer = new HeaderPeer();
                var board = BoardOrRam([0, 0]);
                string id = OpenRgbController.Parse(board, 6).Device.Id;
                var set = OpenRgbOutput.SetHeaderLengthsAsync(peer.Port, id,
                    [new(1, 1, 0, 120), new(2, 2, 0, 20)], peer.Token);
                await peer.Accept(board);
                await peer.Resize(1, 120, status: reject ? 3 : 0);
                if (!reject) await peer.Accept(board);
                await ThrowsAsync<IOException>(() => set);
                await peer.ExpectClosed();
            }
        });
    }

    private const string Tomahawk = "MAG B650 TOMAHAWK WIFI (MS-7D75)";
    private static byte[] Msi185(string pid = "7D75", int fixedCount = 2, int rainbow = 2,
        string? lastName = null, int max = 200, int firstLength = 0, int fixedFlags = 0, int flags = 32,
        int modes = 23, string vendorId = "1462")
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer);
        w.Write(0); w.Write(0);
        Text(w, "MYSTIC LIGHT"); Text(w, "MSI"); Text(w, "MSI Mystic Light Device (185-byte)");
        Text(w, ""); Text(w, ""); Text(w, $@"HID: \\?\hid#vid_{vendorId}&pid_{pid}#fixture");
        w.Write((ushort)modes); w.Write(1);
        for (int i = 0; i < modes; i++)
        {
            Text(w, i switch { 0 => "Direct", 1 => "Static", _ => $"Preset {i}" });
            w.Write(i == 0 ? flags : 304);
            w.Write(new byte[9 * 4]); w.Write(1); w.Write((ushort)0);
        }
        w.Write((ushort)(fixedCount + rainbow));
        for (int i = 0; i < fixedCount + rainbow; i++)
        {
            bool editable = i >= fixedCount;
            int index = i - fixedCount + 1;
            string name = editable ? $"JRAINBOW{index}" : $"JRGB{i + 1}";
            Text(w, index == rainbow ? lastName ?? name : name);
            w.Write(editable ? 1 : 0); w.Write(editable ? 0 : 1);
            w.Write(!editable ? 1 : index == 1 ? max : 240);
            w.Write(!editable ? 1 : index == 1 ? firstLength : 0);
            w.Write((ushort)0); w.Write((ushort)0);
            w.Write(!editable ? fixedFlags : index == 1 && firstLength > 0 ? 4158 : 62);
            w.Write(-1); w.Write((ushort)0); Text(w, "");
        }
        int count = fixedCount + firstLength;
        w.Write((ushort)count);
        for (int i = 0; i < count; i++) Text(w, "LED");
        w.Write((ushort)count); w.Write(new byte[4 * count]);
        w.Write((ushort)0); w.Write(1); Text(w, ""); w.Write(0);
        var bytes = buffer.ToArray();
        BitConverter.GetBytes(bytes.Length).CopyTo(bytes, 0);
        return bytes;
    }

    private const string MsiModel = "MPG B850 EDGE TI WIFI (MS-7E62)";
    private static HeaderLength[] MsiChange(int before, int after) =>
        [new(0, 4, 0, 0), new(1, 1, 0, 0), new(2, 2, before, after), new(3, 3, 0, 0)];

    // Synthetic SDK 6 descriptor. The USB name does not identify the motherboard model.
    private static byte[] MsiBoard(int[]? lengths = null, string vendor = "MSI",
        string description = "MSI Mystic Light Device (761-byte)", string pid = "0076", string lastZone = "JARGB 3",
        int lastType = 1, int zoneFlags = 62, string modeName = "Direct", int modeFlags = 32, int controllerFlags = 1,
        bool extraColor = false, bool extraLed = false)
    {
        lengths ??= [0, 0, 0, 0];
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer);
        w.Write(0); w.Write(0);
        Text(w, "Micro Star International MYSTIC LIGHT"); Text(w, vendor); Text(w, description);
        Text(w, ""); Text(w, ""); Text(w, @"HID: \\?\hid#vid_0db0&pid_" + pid + "#fixture");
        w.Write((ushort)1); w.Write(0); Text(w, modeName); w.Write(modeFlags);
        w.Write(new byte[9 * 4]); w.Write(1); w.Write((ushort)0);
        string[] names = ["JAF", "JARGB 1", "JARGB 2", lastZone, "IO Shield"];
        w.Write((ushort)lengths.Length);
        for (int i = 0; i < lengths.Length; i++)
        {
            Text(w, names[i]);
            w.Write(i == 4 ? 0 : i == 3 ? lastType : 1);
            w.Write(i == 4 ? 10 : 0); w.Write(i == 4 ? 10 : 240); w.Write(lengths[i]);
            w.Write((ushort)0); w.Write((ushort)0);
            w.Write(i == 4 ? 0 : zoneFlags | (lengths[i] > 0 ? 4096 : 0));
            w.Write(-1); w.Write((ushort)0); Text(w, "");
        }
        int colors = lengths.Sum();
        w.Write((ushort)(colors + (extraLed ? 1 : 0)));
        for (int i = 0; i < lengths.Length; i++)
            for (int j = 1; j <= lengths[i]; j++) Text(w, $"{names[i]}, LED {j}");
        if (extraLed) Text(w, "extra");
        if (extraColor) colors++;
        w.Write((ushort)colors); w.Write(new byte[4 * colors]);
        w.Write((ushort)0); w.Write(controllerFlags); Text(w, ""); w.Write(0);
        var bytes = buffer.ToArray();
        BitConverter.GetBytes(bytes.Length).CopyTo(bytes, 0);
        return bytes;
    }

    // Sanitized SDK 6 layouts, with no hardware path, serial or user-specific name.
    private static byte[] BoardOrRam(int[]? lengths = null, string? address = null, string vendor = "ASUS",
        int flags = 62, bool duplicate = false, bool wrongCount = false)
    {
        bool board = address == null;
        lengths ??= [0, 0, 0];
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer);
        w.Write(0); w.Write(board ? 0 : 1);
        Text(w, board ? "ASUS Aura" : "ENE DRAM");
        Text(w, board ? vendor : "ENE");
        Text(w, board ? "ASUS Aura USB Mainboard Device" : "ENE SMBus Device");
        Text(w, ""); Text(w, "");
        Text(w, board ? "USB" : $"I2C: PawnIO SMBus AMD PIIX4, address {address}");
        w.Write((ushort)1); w.Write(0); w.Write(ModeBytes(6, "Direct"));
        int[] sizes = board ? [3, .. lengths] : [8];
        w.Write((ushort)sizes.Length);
        for (int i = 0; i < sizes.Length; i++)
        {
            Text(w, !board ? "DRAM" : i == 0 ? "Aura Mainboard" : "Addressable RGB Header " + (duplicate ? 1 : i));
            w.Write(1); w.Write(i == 0 ? sizes[i] : 0); w.Write(i == 0 ? sizes[i] : 500); w.Write(sizes[i]);
            w.Write((ushort)0); w.Write((ushort)0); w.Write(i == 0 ? 0 : flags);
            w.Write(-1); w.Write((ushort)0); Text(w, "");
        }
        int count = sizes.Sum();
        w.Write((ushort)count);
        for (int i = 0; i < count; i++) Text(w, "LED");
        if (wrongCount) count--;
        w.Write((ushort)count); w.Write(new byte[4 * count]);
        w.Write((ushort)0); w.Write(0); Text(w, ""); w.Write(0);
        var bytes = buffer.ToArray();
        BitConverter.GetBytes(bytes.Length).CopyTo(bytes, 0);
        return bytes;
    }

    private sealed class HeaderPeer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _timeout;
        private TcpClient? _socket;
        private NetworkStream Stream => _socket!.GetStream();
        internal bool Selected { get; private set; }
        internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        internal CancellationToken Token => _timeout.Token;
        internal HeaderPeer(int timeoutMs = 4000)
        {
            _timeout = new(timeoutMs);
            _listener.Start();
        }

        private static byte[] Fields(params int[] fields) => fields.SelectMany(BitConverter.GetBytes).ToArray();

        private async Task<byte[]> Read(int id, int code)
        {
            byte[] prefix = new byte[16];
            await Stream.ReadExactlyAsync(prefix, Token);
            Equal("ORGB", Encoding.ASCII.GetString(prefix, 0, 4));
            Equal(id, BitConverter.ToInt32(prefix, 4)); Equal(code, BitConverter.ToInt32(prefix, 8));
            int length = BitConverter.ToInt32(prefix, 12);
            True(length is >= 0 and <= 65536);
            byte[] body = new byte[length];
            await Stream.ReadExactlyAsync(body, Token);
            return body;
        }

        private ValueTask Write(int id, int code, byte[] data) => Stream.WriteAsync(
            new ReadOnlyMemory<byte>([.. "ORGB"u8, .. Fields(id, code, data.Length), .. data]), Token);

        internal Task<byte[]> Hold(int id, int code) => Read(id, code);
        internal ValueTask Confirm(int id, int code) => Write(id, 10, Fields(code, 0));

        internal async Task<byte[]> Expect(int id, int code, byte[]? reply = null, int status = 0)
        {
            var body = await Read(id, code);
            if (code == 1100) Selected = true;
            if (reply != null) await Write(id, code == 52 ? 53 : code, reply);
            if (code == 40) await Write(0, 51, "Test\0"u8.ToArray());
            await Write(id, 10, Fields(code, status));
            return body;
        }

        internal async Task Accept(params byte[][] devices)
        {
            _socket?.Dispose();
            _socket = await _listener.AcceptTcpClientAsync(Token);
            _socket.NoDelay = true;
            await Expect(0, 40, Fields(6));
            await Expect(0, 52, Fields(0));
            await Expect(0, 50);
            await Expect(0, 0, Fields([devices.Length, .. Enumerable.Range(1, devices.Length)]));
            for (int i = 0; i < devices.Length; i++) await Expect(i + 1, 1, devices[i]);
        }

        internal async Task Resize(int zone, int count, byte[]? notify = null, int status = 0)
        {
            True((await Read(1, 1000)).SequenceEqual(Fields(zone, count)));
            if (notify != null) await Write(1, 1150, [.. Fields(4 + notify.Length, 3), .. notify[4..]]);
            await Write(1, 10, Fields(1000, status));
        }

        internal async Task ExpectClosed() => Equal(0, await Stream.ReadAsync(new byte[1], Token));

        public void Dispose()
        {
            _socket?.Dispose();
            _listener.Dispose();
            _timeout.Dispose();
        }
    }
}
