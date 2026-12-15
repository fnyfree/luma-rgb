using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Luma.Tests;

// Independent byte fixtures for the six negotiated SDK layouts. There is no driver access.
internal static partial class OpenRgbChecks
{
    internal static void Register(Action<string, Action> test, Action<string, Func<Task>> asyncTest)
    {
        RegisterHeaders(test, asyncTest);
        RegisterAsusHeaders(test, asyncTest);
        RegisterGigabyteHeaders(test, asyncTest);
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
            True(OpenRgbController.Parse(Description(6, "Direct", hidden: true), 6).Reason != null);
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

    private static byte[] Description(int v, string mode, int type = 1, bool hidden = false,
        int zones = 0, bool autoSave = false, bool effectsOnly = false)
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer);
        w.Write(0); w.Write(type);
        foreach (var s in new[] { "Desk", "Fixture", "", "0.9", "identifier", "slot" }) Text(w, s);
        w.Write((ushort)1); w.Write(0); w.Write(ModeBytes(v, mode, autoSave));
        w.Write((ushort)Math.Max(zones, 1));
        for (int i = 0; i < Math.Max(zones, 1); i++)
        {
            Text(w, $"Zone {i}"); w.Write(1); w.Write(1); w.Write(32); w.Write(effectsOnly ? 30 : zones == 0 ? 2 : 1);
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
        w.Write((ushort)2);
        for (int i = 0; i < 2; i++) { Text(w, "RGB"); if (v < 6) w.Write(i); }
        w.Write((ushort)2); w.Write(0); w.Write(0);
        if (v >= 5) { w.Write((ushort)1); Text(w, "Label"); w.Write(hidden ? 8 : 1); }
        if (v >= 6) { Text(w, "书桌"); w.Write(3); w.Write("{}\0"u8); }
        var bytes = buffer.ToArray();
        BitConverter.GetBytes(bytes.Length).CopyTo(bytes, 0);
        return bytes;
    }

    private static async Task EndToEnd(int v, bool reject = false, bool malformed = false,
        bool duplicate = false, bool badAck = false, bool notify = false, int changed = -1, int scanning = 0,
        bool split = false, bool truncateAck = false)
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
        await Reply(0, 0, v < 6 ? Fields(2) : Fields(2, a, duplicate ? a : b));
        await Ack(0, 0);
        byte[]? pending = null;
        foreach (int id in new[] { a,b })
        {
            var req = await Read(id, 1);
            if (v < 6) Equal(v, BitConverter.ToInt32(req));
            else Equal(0, req.Length);
            var descriptor = malformed && id == a ? Fields(7) :
                Description(v, id == a ? "Static" : "Direct", zones: split && id == b ? 2 : 0);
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
            byte[] data = reason == 0 ? new byte[10] : Description(6, "Static")[4..];
            if (reason == 0) data[0] = 2;
            await Reply(id, 1150, [.. Fields(8 + data.Length, reason), .. data]);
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
        if (reject) True(sdk.Skipped[0].Reason.Contains("代码 3"));
        if (malformed) True(sdk.Skipped[0].Reason.Contains("不兼容"));
    }
}
