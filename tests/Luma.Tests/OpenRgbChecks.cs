using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Luma.Tests;

// Independent byte fixtures for the six negotiated SDK layouts. There is no driver access.
internal static partial class OpenRgbChecks
{
    internal static void Register(Action<string, Action> test, Action<string, Func<Task>> asyncTest)
    {
        RegisterProfiles(test);
        RegisterHeaders(test, asyncTest);
        RegisterAsusHeaders(test, asyncTest);
        RegisterGigabyteHeaders(test, asyncTest);
        asyncTest("The final plateau reaches the slower mode once without replaying unchanged direct pixels", async () =>
        {
            using var peer = new HeaderPeer();
            var settings = new Preferences { Output = OutputKind.OpenRgb, SdkPort = peer.Port };
            long tick = OpenRgbOutput.ClockMs - 2000;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var factory = new SdkFixture { ModeClock = () => Volatile.Read(ref tick) };
            await using (var router = new OutputRouter(factory, report =>
                { if (report.State == ConnectionState.Ready) ready.TrySetResult(); }))
            {
                router.Send(settings, Rgb.White);
                await peer.Accept(Description(6, "Static"), Description(6, "Direct", type: 2));
                await peer.Expect(1, 1101);
                await peer.Expect(2, 1100);
                await peer.Expect(2, 1050);
                await ready.Task.WaitAsync(peer.Token);
                True(!router.NeedsRepeat);
                Interlocked.Add(ref tick, 25);
                var held = new Rgb(10, 20, 30);
                router.Send(settings, held, animation: Effect.Breathe);
                Equal(held.R, (await peer.Expect(2, 1050))[6]);
                while (!router.NeedsRepeat) await Task.Delay(5, peer.Token);
                Interlocked.Add(ref tick, 100);
                router.Send(settings, held, animation: Effect.Breathe);
                Equal(held.R, (await peer.Expect(1, 1101))[^4]);
                while (router.NeedsRepeat) await Task.Delay(5, peer.Token);
                router.Send(settings, held, animation: Effect.Breathe);
            }
            await peer.ExpectClosed();
        });
        asyncTest("A rate-limited uniform controller never stalls direct animation or swallows a final color", async () =>
        {
            using var peer = new HeaderPeer();
            var connect = OpenRgbOutput.ConnectAsync(peer.Port, peer.Token);
            await peer.Accept(Description(6, "Static"), Description(6, "Direct", type: 2));
            using var sdk = await connect;
            long now = 1000;
            sdk.ModeClock = () => now;
            string[] exclude = [];
            var first = sdk.ApplyAsync(Rgb.White, exclude, peer.Token);
            await peer.Expect(1, 1101);
            await peer.Expect(2, 1100);
            await peer.Expect(2, 1050);
            await first;
            for (int i = 1; i <= 5; i++)
            {
                now += 25;
                var color = new Rgb((byte)i, 34, 66);
                var step = sdk.ApplyAnimationAsync(color, exclude, HeaderPhase.None, peer.Token, Effect.Breathe);
                Equal((byte)i, (await peer.Expect(2, 1050))[6]);
                if (i == 4) Equal((byte)i, (await peer.Expect(1, 1101))[^4]);
                await step;
                Equal(i != 4, sdk.ModePending);
            }
            Equal(2L, sdk.Devices[0].Delivery!.Writes);
            Equal(6L, sdk.Devices[1].Delivery!.Writes);
            Equal(new CommandValue(CommandKind.Color, new(4, 34, 66)), sdk.Devices[0].Command!.Read());
            Equal(new CommandValue(CommandKind.Color, new(5, 34, 66)), sdk.Devices[1].Command!.Read());
            now += 100;
            var settle = sdk.ApplyAsync(new Rgb(5, 34, 66), exclude, peer.Token);
            Equal((byte)5, (await peer.Expect(1, 1101))[^4]);
            await settle;
            True(!sdk.ModePending);
            now += 93;
            var tail = sdk.ApplyAnimationAsync(new Rgb(6, 34, 66), exclude, HeaderPhase.None, peer.Token, Effect.Breathe);
            Equal((byte)6, (await peer.Expect(2, 1050))[6]);
            Equal((byte)6, (await peer.Expect(1, 1101))[^4]);
            await tail;
            True(!sdk.ModePending);
            Equal(4L, sdk.Devices[0].Delivery!.Writes);
            Equal(7L, sdk.Devices[1].Delivery!.Writes);
            True(sdk.Devices[1].Delivery!.Timing() is { Count: 5 } && sdk.Devices[0].Delivery!.Timing() == null);
            var off = sdk.ApplyAsync(Rgb.Black, exclude, peer.Token);
            Equal((byte)0, (await peer.Expect(1, 1101))[^4]);
            Equal((byte)0, (await peer.Expect(2, 1050))[6]);
            await off;
        });
        asyncTest("SteelSeries wireless SDK descriptor accepts transient colors, per-zone blackout and restore", async () =>
        {
            using var peer = new HeaderPeer();
            var connect = OpenRgbOutput.ConnectAsync(peer.Port, peer.Token);
            await peer.Accept(Description(6, "Direct", type: 6, zones: 3, leds: 3,
                location: @"HID: \\?\HID#VID_1038&PID_1838&MI_03#secret", vendor: "SteelSeries"));
            using var sdk = await connect;
            var mouse = sdk.Devices.Single();
            Equal((ushort?)0x1838, mouse.SteelSeriesProduct);
            Equal(DeviceClass.Mouse, mouse.Category);
            Equal(3, mouse.Sections.Length);
            foreach (int step in new[] { 0, 1, 2, 3 })
            {
                var color = step == 2 ? Rgb.Black : new Rgb(11, 32, 45);
                var update = sdk.ApplyAsync(color, step == 1 ? [mouse.Sections[1].Id] : [], peer.Token);
                if (step == 0) await peer.Expect(1, 1100);
                var frame = await peer.Expect(1, 1050);
                Equal(color.R, frame[6]);
                Equal(step == 1 ? (byte)0 : color.R, frame[10]);
                Equal(color.R, frame[14]);
                await update;
                Equal(new CommandValue(step == 1 ? CommandKind.PartialColor : CommandKind.Color, color),
                    mouse.Command!.Read());
            }
        });
        asyncTest("Waking a receiver repeats only its mode and filtered pixels, never its MSI or RAM peers", async () =>
        {
            using var peer = new HeaderPeer();
            var join = OpenRgbOutput.ConnectAsync(peer.Port, peer.Token, localBoard: MsiModel);
            await peer.Accept(MsiBoard([0, 20, 0, 0]), BoardOrRam(address: "0x71"),
                Description(6, "Direct", type: 6, zones: 3, leds: 3, vendor: "SteelSeries",
                    location: @"HID: \\?\HID#VID_1038&PID_1852&MI_03#private"));
            using var sdk = await join;
            string[] excluded = [sdk.Devices[2].Sections[1].Id];
            var initial = sdk.ApplyAsync(Rgb.White, excluded, peer.Token);
            for (int i = 1; i <= 3; i++)
            {
                await peer.Expect(i, 1100);
                await peer.Expect(i, 1050);
            }
            await initial;
            True(sdk.RequestReceiverRefresh() && sdk.RequestReceiverRefresh() && sdk.NeedsWrite);
            var retry = sdk.ApplyAsync(Rgb.White, excluded, peer.Token);
            await peer.Expect(3, 1100);
            var frame = await peer.Expect(3, 1050);
            await retry;
            True(frame[6] == 255 && frame[10] == 0 && frame[14] == 255 && !sdk.NeedsWrite);
            await sdk.ApplyAsync(Rgb.White, excluded, peer.Token);
            sdk.Dispose();
            await peer.ExpectClosed();
        });
        test("LED fill preserves unaligned RGBX boundaries and clears every padding byte", () =>
        {
            foreach (int length in new[] { 0, 1, 7, 8, 9, 257, 4096 })
            {
                byte[] bytes = new byte[length * 4 + 9];
                bytes.AsSpan().Fill(0xFF);
                SdkWrite.Fill(bytes.AsSpan(6, length * 4), new(208, 61, 131));
                True(bytes.AsSpan(0, 6).IndexOfAnyExcept((byte)255) < 0);
                True(bytes.AsSpan(^3).IndexOfAnyExcept((byte)255) < 0);
                for (int i = 0; i < length; i++) Equal(0x00833DD0, BitConverter.ToInt32(bytes, 6 + i * 4));
            }
        });
        foreach (var group in Enum.GetValues<GroupTest>().Skip(1))
            asyncTest($"SDK 6 independent direct controllers: {group}", () => EndToEnd(6, group: group));
        for (int v = 1; v <= 6; v++)
        {
            int version = v;
            test($"SDK {version} decodes controller and uniform color limits without altering its brightness", () =>
            {
                var info = OpenRgbController.Parse(Description(version, "Static"), version);
                True(info.Reason == null);
                Equal(version < 6 ? "Desk" : "书桌", info.Device.Name);
                True(info.Device.UniformColor);
                Equal(1101, info.Writes.Single().Code);
                var write = info.Writes[0];
                Equal(0, BitConverter.ToInt32(write.Body, 4));
                Equal(2, (int)BitConverter.ToUInt16(write.Body, write.ColorStart - 2));
                True(write.Body.AsSpan(8, write.ColorStart - 10).SequenceEqual(ModeBytes(version, "Static").AsSpan()[..^2]));
                write.Paint(new(11, 22, 33));
                True(write.Body.AsSpan(write.ColorStart).SequenceEqual(new byte[] { 11,22,33,0,11,22,33,0 }));
            });
            asyncTest($"SDK {version} socket handshake, lighting and blackout", () => EndToEnd(version));
        }
        test("SDK 6 parses 21 categories, matrices, segment flags, hidden devices and user labels", () =>
        {
            var categories = new HashSet<DeviceClass>();
            for (int i = 0; i <= 20; i++)
            {
                var info = OpenRgbController.Parse(Description(6, "Direct", type: i), 6);
                True(info.Reason == null && !info.Device.UniformColor);
                Equal(2, info.Writes.Length);
                Equal(1100, info.Writes[0].Code);
                Equal(1050, info.Writes[1].Code);
                categories.Add(info.Device.Category);
            }
            Equal(21, categories.Count);
            True(OpenRgbController.Parse(Description(6, "Direct", hidden: true), 6).Reason == SkipCause.Hidden);
        });
        test("Only safe fixed modes and fully supported zones emit temporary color commands", () =>
        {
            foreach (string name in new[] { "Fixed", "Solid Color", "Solid", "Steady", "Constant", "Static Color" })
                Equal(1101, OpenRgbController.Parse(Description(6, name), 6).Writes.Single().Code);
            foreach (string name in new[] { "Spectrum Cycle", "Breathing", "Rainbow" })
                True(OpenRgbController.Parse(Description(6, name), 6).Writes.Length == 0);
            True(OpenRgbController.Parse(Description(6, "Static", autoSave: true), 6).Writes.Length == 0);
            var zoned = OpenRgbController.Parse(Description(6, "Off", zones: 2), 6);
            Equal(2, zoned.Writes.Length);
            for (int i = 0; i < 2; i++)
            {
                var w = zoned.Writes[i];
                Equal(1103, w.Code);
                Equal(w.Body.Length, BitConverter.ToInt32(w.Body));
                Equal(i, BitConverter.ToInt32(w.Body, 4));
                Equal(0, BitConverter.ToInt32(w.Body, 8));
                w.Paint(Rgb.White, zoned.Device.Sections, 1);
                Equal(i == 0 ? (byte)0 : (byte)255, w.Body[w.ColorStart]);
            }
            True(OpenRgbController.Parse(Description(6, "Off", zones: 2, autoSave: true), 6).Writes.Length == 0);
        });
        test("Direct partitions map only complete ranges and keep ambiguous layouts grouped", () =>
        {
            for (int v = 1; v <= 6; v++)
            {
                var control = OpenRgbController.Parse(Description(v, "Direct", zones: 2), v);
                var parts = control.Device.Sections;
                Equal(2, parts.Length);
                True(parts[0].Id != parts[1].Id && parts.All(s => !s.Id.Contains("identifier")));
                Equal(0, parts[0].First);
                Equal(1, parts[1].First);
                var frame = control.Writes.Last();
                frame.Paint(new(7, 128, 33), parts, 2);
                True(frame.Body.AsSpan(6).SequenceEqual(new byte[] { 7,128,33,0,0,0,0,0 }));
                frame.Paint(new(22, 11, 53), parts, 1);
                True(frame.Body.AsSpan(6).SequenceEqual(new byte[] { 0,0,0,0,22,11,53,0 }));
                Equal(0, OpenRgbController.Parse(Description(v, "Direct", zones: 3), v).Device.Sections.Length);
                Equal(0, OpenRgbController.Parse(Description(v, "Static", zones: 2), v).Device.Sections.Length);
            }
            // In SDK 5+ long effects-only zones can still occupy one color each.
            Equal(2, OpenRgbController.Parse(Description(6, "Direct", zones: 2, effectsOnly: true), 6).Device.Sections.Length);
            Equal(0, OpenRgbController.Parse(Description(6, "Direct", zones: 33), 6).Device.Sections.Length);
        });
        asyncTest("SDK partition edits change a static frame and restore the other zone without a mode change",
            () => EndToEnd(6, split: true));
        test("Truncated SDK 6 modes, matrices, strings and configuration never become writable", () =>
        {
            var fixture = Description(6, "Static", zones: 2);
            for (int i = 4; i < fixture.Length; i++)
            {
                var cut = fixture[..i];
                BitConverter.GetBytes(i).CopyTo(cut, 0);
                try { OpenRgbController.Parse(cut, 6); throw new Exception("accepted truncated data"); }
                catch (Exception e) when (e is EndOfStreamException or InvalidDataException) { }
            }
        });
        asyncTest("SDK 6 negative acknowledgement only disables that controller", () => EndToEnd(6, reject: true));
        asyncTest("SDK 6 interleaved and trailing light updates do not trigger reconnection", () =>
            EndToEnd(6, notify: true));
        asyncTest("SDK 6 buffered partial ACK followed by EOF cannot complete a write", () =>
            EndToEnd(6, notify: true, truncateAck: true));
        asyncTest("SDK 6 rejects partial inventory while the official engine is detecting devices", async () =>
        {
            foreach (var code in new[] { 100, 101, 102, 103 })
                await ThrowsAsync<DeviceBusyException>(() => EndToEnd(6, scanning: code));
        });
        asyncTest("SDK 6 malformed notifications and controller changes invalidate the current route", async () =>
        {
            foreach (var item in new[] { 0, 6, 11, 100 }) await EndToEnd(6, changed: item);
        });
        asyncTest("SDK 6 malformed descriptor never enables mixed output or blocks adjacent RAM", () => EndToEnd(6, malformed: true));
        asyncTest("SDK 6 bad ack and duplicate IDs abort the whole connection safely", async () =>
        {
            await ThrowsAsync<InvalidDataException>(() => EndToEnd(6, duplicate: true));
            await ThrowsAsync<InvalidDataException>(() => EndToEnd(6, badAck: true));
        });
    }

    private enum GroupTest
    {
        None, Reverse, Reject, Duplicate, WrongId, WrongCode, ChangedId, Hotplug, Cancel, EndOfStream, CancelTarget,
        ExactBuffer, OverBuffer, SerialRetry, Concurrent
    }

    private static async Task EndToEnd(int v, bool reject = false, bool malformed = false,
        bool duplicate = false, bool badAck = false, bool notify = false, int changed = -1, int scanning = 0,
        bool split = false, bool truncateAck = false, GroupTest group = GroupTest.None)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var timeout = new CancellationTokenSource(4500);
        var ct = timeout.Token;
        var join = OpenRgbOutput.ConnectAsync(((IPEndPoint)server.LocalEndpoint).Port, ct);
        using var client = await server.AcceptTcpClientAsync(ct);
        client.NoDelay = true;
        var stream = client.GetStream();
        async Task<byte[]> Read(int id, int cmd)
        {
            var header = new byte[16];
            await stream.ReadExactlyAsync(header, ct);
            Equal("ORGB", Encoding.ASCII.GetString(header, 0, 4));
            Equal(id, BitConverter.ToInt32(header, 4));
            Equal(cmd, BitConverter.ToInt32(header, 8));
            var bytes = new byte[BitConverter.ToInt32(header, 12)];
            await stream.ReadExactlyAsync(bytes, ct);
            return bytes;
        }
        static byte[] Fields(params int[] fields) => fields.SelectMany(BitConverter.GetBytes).ToArray();
        static byte[] Packet(int id, int cmd, byte[] data) => [.. "ORGB"u8, .. Fields(id, cmd, data.Length), .. data];
        async Task Reply(int id, int cmd, byte[] data)
        {
            await stream.WriteAsync("ORGB"u8.ToArray(), ct);
            await stream.WriteAsync(Fields(id, cmd, data.Length), ct);
            if (data.Length != 0) await stream.WriteAsync(data, ct);
        }
        Task Ack(int id, int cmd, int status = 0) =>
            v < 6 ? Task.CompletedTask : Reply(id, 10, Fields(cmd, status));

        Equal(6, BitConverter.ToInt32(await Read(0, 40)));
        await Reply(0, 40, Fields(v));
        if (v >= 6)
        {
            await Reply(0, 51, "OpenRGB\0"u8.ToArray());
            await Ack(0, 40);
            Equal(0, BitConverter.ToInt32(await Read(0, 52)));
            await Reply(0, 53, Fields(1));
            await Ack(0, 52);
        }
        Equal("Luma RGB\0", Encoding.UTF8.GetString(await Read(0, 50)));
        await Ack(0, 50);
        await Read(0, 0);
        if (scanning != 0)
        {
            await Reply(0, scanning, scanning == 102 ? [.. Fields(11, 50), 1, 0, 0] : []);
            using var invalid = await join;
            throw new Exception("Accepted partial inventory");
        }
        int a = v < 6 ? 0 : 157, b = v < 6 ? 1 : unchecked((int)0xfe004242u);
        // Two 22-byte headers plus 1,013 RGBX pixels fit exactly in 4,096 bytes.
        int LedCount(int id) => id != a ? 2 : group switch
        {
            GroupTest.ExactBuffer => 1011, GroupTest.OverBuffer => 1012, _ => 2
        };
        await Reply(0, 0, v < 6 ? Fields(2) : Fields(2, a, duplicate ? a : b));
        await Ack(0, 0);
        byte[]? pending = null;
        foreach (int id in new[] { a,b })
        {
            var req = await Read(id, 1);
            if (v < 6) Equal(v, BitConverter.ToInt32(req));
            else Equal(0, req.Length);
            var descriptor = malformed && id == a ? Fields(7) :
                Description(v, id == a && group == GroupTest.None ? "Static" : "Direct",
                    zones: split && id == b ? 2 : 0, leds: LedCount(id));
            if (notify && id == b)
            {
                // The final inventory response also contains the beginning of an unsolicited
                // update. Discovery must finish before we provide the rest to the live reader.
                pending = Packet(b, 1150, [.. Fields(18, 0), 2, 0, .. new byte[8]]);
                byte[] batch = [.. Packet(b, 1, descriptor), .. Packet(b, 10, Fields(1, 0)), .. pending[..7]];
                await stream.WriteAsync(batch, ct);
                continue;
            }
            await Reply(id, 1, descriptor);
            await Ack(id, badAck ? 52 : 1);
            if (badAck || duplicate) { using var refused = await join; throw new Exception("accepted invalid server"); }
        }
        using var sdk = await join;
        if (pending != null) await stream.WriteAsync(pending.AsMemory(7), ct);
        Equal(v, sdk.Version);
        Equal(!malformed, sdk.OnlyMemory);
        Equal(v == 6 && !malformed, sdk.ExcludesMotherboards);
        Equal(malformed ? 1 : 2, sdk.Devices.Count);
        int pass = 0;
        async Task Signal(int id, int reason = 0)
        {
            byte[] data = reason == 0 ? new byte[2 + 4 * LedCount(id)] : Description(6, "Static")[4..];
            if (reason == 0) BitConverter.TryWriteBytes(data, (ushort)LedCount(id));
            await Reply(id, 1150, [.. Fields(8 + data.Length, reason), .. data]);
        }
        if (group != GroupTest.None)
        {
            if (group == GroupTest.SerialRetry) sdk.UseSerialWrites();
            async Task Pixels(int id, Rgb color)
            {
                var payload = await Read(id, 1050);
                int count = LedCount(id);
                Equal(6 + 4 * count, payload.Length);
                Equal(payload.Length, BitConverter.ToInt32(payload));
                Equal((ushort)count, BitConverter.ToUInt16(payload, 4));
                for (int i = 0; i < count; i++)
                    Equal(color.R | color.G << 8 | color.B << 16, BitConverter.ToInt32(payload, 6 + 4 * i));
            }
            var start = new Rgb(22, 51, 112);
            var first = sdk.ApplyAsync(start, [], ct);
            foreach (int id in new[] { a, b })
            {
                await Read(id, 1100);
                await Ack(id, 1100);
                await Pixels(id, start);
                await Ack(id, 1050);
            }
            await first;
            await sdk.ApplyAsync(start, [], ct); // unchanged frame must stay silent
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (group == GroupTest.CancelTarget)
            {
                var single = sdk.ApplyDeviceAsync(sdk.Devices[0].Id, Rgb.Black, cancel.Token).AsTask();
                await Pixels(a, Rgb.Black);
                await stream.WriteAsync(Packet(a, 10, Fields(1050, 0)).AsMemory(0, 19), ct);
                cancel.Cancel();
                await ThrowsAsync<OperationCanceledException>(() => single);
                True(!sdk.IsAvailable);
                await ThrowsAsync<IOException>(async () => await sdk.ApplyAsync(Rgb.White, [], ct));
                return;
            }
            var update = sdk.ApplyAsync(Rgb.Black, [], cancel.Token).AsTask();
            if (group is GroupTest.OverBuffer or GroupTest.SerialRetry)
            {
                await Pixels(a, Rgb.Black);
                True(!stream.DataAvailable);
                await Ack(a, 1050);
                await Pixels(b, Rgb.Black);
                await Ack(b, 1050);
                await update;
                True(sdk.IsAvailable);
                return;
            }
            if (group == GroupTest.Concurrent)
            {
                await Pixels(a, Rgb.Black);
                await Pixels(b, Rgb.Black);
                await Ack(a, 1050);
                await Ack(b, 1050);
                await update;
                // Park the first writer by withholding its acknowledgements, then prove a
                // second writer is refused by the single-writer gate before it may touch
                // the shared send buffer, and that the connection recovers afterwards.
                var park = new Rgb(90, 30, 140);
                var held = sdk.ApplyAsync(park, [], ct).AsTask();
                await Pixels(a, park);
                await Pixels(b, park);
                await ThrowsAsync<InvalidOperationException>(() => sdk.ApplyAsync(Rgb.White, [], ct).AsTask());
                await Ack(a, 1050);
                await Ack(b, 1050);
                await held;
                True(sdk.IsAvailable);
                // The same gate protects targeted writes mid-frame: a refused caller must
                // never dispose the connection out from under the legitimate sender.
                var target = new Rgb(120, 160, 20);
                var writing = sdk.ApplyDeviceAsync(sdk.Devices[0].Id, target, ct).AsTask();
                await Pixels(a, target);
                await ThrowsAsync<InvalidOperationException>(() =>
                    sdk.ApplyDeviceAsync(sdk.Devices[1].Id, Rgb.White, ct).AsTask());
                True(sdk.IsAvailable);
                await Ack(a, 1050);
                await writing;
                var next = sdk.ApplyAsync(Rgb.White, [], ct).AsTask();
                await Pixels(a, Rgb.White);
                await Pixels(b, Rgb.White);
                await Ack(a, 1050);
                await Ack(b, 1050);
                await next;
                return;
            }
            // Both independent packets must arrive before either ACK is returned.
            await Pixels(a, Rgb.Black);
            await Pixels(b, Rgb.Black);
            await Signal(a);
            await Ack(b, 1050);
            await Signal(b);
            True(!update.IsCompleted);
            switch (group)
            {
                case GroupTest.Cancel:
                    cancel.Cancel();
                    await ThrowsAsync<OpenRgbOutput.BatchTimeout>(() => update);
                    break;
                case GroupTest.Hotplug:
                    await Reply(0, 100, []);
                    await ThrowsAsync<IOException>(() => update);
                    break;
                case GroupTest.EndOfStream:
                    client.Client.Shutdown(SocketShutdown.Send);
                    await ThrowsAsync<IOException>(() => update);
                    break;
                case GroupTest.ChangedId:
                    await Ack(a, 1050, 4);
                    await ThrowsAsync<IOException>(() => update);
                    break;
                case GroupTest.Duplicate:
                case GroupTest.WrongId:
                case GroupTest.WrongCode:
                    await Ack(group == GroupTest.Duplicate ? b : group == GroupTest.WrongId ? 777 : a,
                        group == GroupTest.WrongCode ? 1100 : 1050);
                    await ThrowsAsync<InvalidDataException>(() => update);
                    break;
                default:
                    bool rejected = group == GroupTest.Reject;
                    await Ack(a, 1050, rejected ? 3 : 0);
                    await update;
                    Equal(rejected ? 1 : 2, sdk.Devices.Count);
                    Equal(rejected ? 1 : 0, sdk.Skipped.Count);
                    if (rejected) True(sdk.Skipped.Single() is { Cause: SkipCause.Rejected, Code: 3 });
                    True(sdk.IsAvailable);
                    await sdk.ApplyAsync(Rgb.Black, [], ct);
                    var next = sdk.ApplyAsync(start, [], ct);
                    if (!rejected) await Pixels(a, start);
                    await Pixels(b, start);
                    await Ack(b, 1050);
                    if (!rejected) await Ack(a, 1050);
                    await next;
                    var target = sdk.ApplyDeviceAsync(sdk.Devices.Last().Id, Rgb.Black, ct);
                    await Pixels(b, Rgb.Black);
                    await Ack(b, 1050);
                    await target;
                    if (group == GroupTest.Reverse)
                    {
                        // A targeted blackout must survive a later global update
                        // while excluded. Re-enabling sends only the missing color.
                        string[] excluded = [sdk.Devices.Last().Id];
                        var selected = sdk.ApplyAsync(Rgb.White, excluded, ct);
                        await Pixels(a, Rgb.White);
                        await Ack(a, 1050);
                        await selected;
                        var resume = sdk.ApplyAsync(Rgb.White, [], ct);
                        await Pixels(b, Rgb.White);
                        await Ack(b, 1050);
                        await resume;

                        // Alternate reply order on the same stream, splitting the
                        // headers and payloads at different offsets on every frame.
                        for (int i = 0; i < 48; i++)
                        {
                            var color = new Rgb((byte)i, (byte)(255 - i), 75);
                            var tick = sdk.ApplyAsync(color, [], ct);
                            await Pixels(a, color);
                            await Pixels(b, color);
                            int left = i % 2 == 0 ? a : b;
                            int right = left == a ? b : a;
                            byte[] replies = [.. Packet(left, 10, Fields(1050, 0)),
                                .. Packet(right, 10, Fields(1050, 0))];
                            await stream.WriteAsync(replies.AsMemory(0, i), ct);
                            await stream.WriteAsync(replies.AsMemory(i), ct);
                            await tick;
                        }
                        True(sdk.IsAvailable && sdk.Devices.Count == 2 && sdk.Skipped.Count == 0);
                    }
                    return;
            }
            True(!sdk.IsAvailable);
            return;
        }
        foreach (var color in new[] { new Rgb(22, 51, 112), Rgb.Black, new Rgb(22, 51, 112) })
        {
            var frame = sdk.ApplyAsync(color, [], ct);
            if (!malformed && (!reject || pass == 0))
            {
                byte[] uniform = await Read(a, 1101);
                True(uniform.AsSpan(^8).SequenceEqual(new byte[] { color.R,color.G,color.B,0, color.R,color.G,color.B,0 }));
                if (notify)
                {
                    // Span multiple receive buffers, then split the ACK inside its status.
                    var mode = Description(6, "Static", zones: 64);
                    var update = Packet(a, 1150, [.. Fields(mode.Length + 4, 1), .. mode[4..]]);
                    byte[] batch = [.. update, .. Packet(a, 10, Fields(1101, 0))];
                    await stream.WriteAsync(batch.AsMemory(0, batch.Length - 2), ct);
                    if (truncateAck)
                    {
                        client.Client.Shutdown(SocketShutdown.Send);
                        await ThrowsAsync<IOException>(() => frame.AsTask());
                        True(!sdk.IsAvailable);
                        return;
                    }
                    await stream.WriteAsync(batch.AsMemory(batch.Length - 2), ct);
                }
                else await Ack(a, 1101, reject ? 3 : 0);
            }
            if (pass++ == 0) { await Read(b, 1100); await Ack(b, 1100); }
            var pixels = await Read(b, 1050);
            True(pixels.AsSpan(6).SequenceEqual(new byte[] { color.R,color.G,color.B,0, color.R,color.G,color.B,0 }));
            if (notify) await Signal(a);
            await Ack(b, 1050);
            await frame;
            if (notify)
            {
                await Signal(b);
                await Task.Delay(10, ct);
                True(sdk.IsAvailable);
            }
            Equal(reject || malformed ? 1 : 2, sdk.Devices.Count);
            Equal(reject || malformed ? 1 : 0, sdk.Skipped.Count);
            await sdk.ApplyAsync(color, [], ct);
        }
        if (split)
        {
            var device = sdk.Devices.Last();
            Equal(2, device.Sections.Length);
            var same = new Rgb(22,51,112);
            foreach (int disabled in new[] { 0, 1, 2, -1 })
            {
                string[] off = disabled == 2 ? [device.Id] : disabled < 0 ? [] : [device.Sections[disabled].Id];
                var sending = sdk.ApplyAsync(same, off, ct);
                var pixels = await Read(b, 1050);
                Equal(disabled is 0 or 2 ? (byte)0 : same.R, pixels[6]);
                Equal(disabled is 1 or 2 ? (byte)0 : same.R, pixels[10]);
                await Ack(b, 1050);
                await sending;
                await sdk.ApplyAsync(same, off.ToArray(), ct);
            }
        }
        if (changed >= 0)
        {
            if (changed == 0) await Reply(a, 1150, [.. Fields(10, 0), 8, 0]);
            else if (changed == 100) await Reply(0, 100, []);
            else await Signal(b, changed);
            while (sdk.IsAvailable) await Task.Delay(5, ct);
            await ThrowsAsync<IOException>(async () => await sdk.ApplyAsync(Rgb.Black, [], ct));
        }
        if (reject) True(sdk.Skipped[0] is { Cause: SkipCause.Rejected, Code: 3 } &&
            sdk.Skipped[0].Reason.Contains("代码 3"));
        if (malformed) True(sdk.Skipped[0].Cause == SkipCause.InvalidDescriptor &&
            sdk.Skipped[0].Reason.Contains("不兼容"));
    }
}
