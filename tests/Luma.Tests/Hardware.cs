using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Luma.Tests;

internal static class Hardware
{
    public static void Register(Action<string, Action> test, Action<string, Func<Task>> asyncTest)
    {
        test("SMBIOS counts populated slots only, including 32 GB DIMMs and duplicate part numbers", () =>
        {
            var item = new byte[0x22];
            item[0] = 17;
            item[1] = (byte)item.Length;
            item[0x10] = 1;
            item[0x12] = 0x22;
            item[0x17] = 2;
            item[0x1A] = 3;
            byte[] empty = [.. item, 0, 0];
            BinaryPrimitives.WriteUInt16LittleEndian(item.AsSpan(12), 0x7FFF);
            BinaryPrimitives.WriteInt32LittleEndian(item.AsSpan(28), 32 * 1024);
            byte[] dimm = [.. item, .. "DIMM 1\0Gloway\0VGM5X   \0\0"u8];
            byte[] data = [0, 3, 4, 0, 0, 0, 0, 0, .. empty, .. dimm, .. dimm, 127, 4, 0, 0, 0, 0];
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), data.Length - 8);
            var memory = MemoryInventory.Read(data);
            Equal(2, memory.Length);
            Equal("DDR5", memory[0].Standard);
            Equal("32 GB", memory[1].Capacity);
            Equal("Gloway", memory[0].Manufacturer);
            Equal("VGM5X", memory[0].Part);
            Equal(0, MemoryInventory.Read(data.AsSpan(0, data.Length - 1)).Length);
        });
        test("Inventory rejects malformed or unterminated firmware records", () =>
        {
            var random = new Random(203);
            for (int i = 0; i < 1500; i++)
            {
                var data = new byte[random.Next(10, 512)];
                random.NextBytes(data);
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), data.Length - 8);
                data[8] = 17;
                if (i % 2 == 0) data[^2] = data[^1] = 0;
                _ = MemoryInventory.Read(data);
            }
        });
        test("Colorful GPU selection requires vendor, GPU, subsystem and a real controller reply", () =>
        {
            Equal(11, ColorfulProtocol.FrameLength(0x2C0210DE, 0x15017377));
            foreach (var id in new uint[] { 0x2C021002, 0x000010DE, 0x2B8510DE, 0x2C0310DE })
                Equal(0, ColorfulProtocol.FrameLength(id, 0x15017377));
            foreach (var sub in new uint[] { 0x15001043, 0x15007377, 0x15011458, 0x14017377, 0x00000000 })
                Equal(0, ColorfulProtocol.FrameLength(0x2C0210DE, sub));
            Equal(122, ColorfulProtocol.FrameLength(0x268410DE, 0x13017377));
            True(!ColorfulProtocol.IsController(ColorfulProtocol.Identify));
            True(!ColorfulProtocol.IsController([0xAA, 0xEF, 0x81]));
            True(!ColorfulProtocol.IsController(new byte[64]));
            True(!ColorfulProtocol.IsController([0xAA, 0xEF, 0x80, 3, 4, 1]));
            True(ColorfulProtocol.IsController([0xAA, 0xEF, 0x81, 4, 1, 0x15]));
        });
        test("Both iGame frame sizes use RGB order, little-endian checksums and black for off", () =>
        {
            foreach (var size in new[] { 11, 122 })
            {
                var frame = new byte[size];
                foreach (var c in new[] { Rgb.White, new Rgb(1, 2, 3), Rgb.Black })
                {
                    ColorfulProtocol.Encode(frame, c);
                    Equal(frame.Take(size - 2).Sum(b => (int)b), (int)BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(size - 2)));
                    for (int i = 6; i < size - 2; i += 3) Equal(c, new Rgb(frame[i], frame[i + 1], frame[i + 2]));
                    True(frame[..6].SequenceEqual(size == 11 ? new byte[] { 170, 239, 18, 3, 1, 255 } :
                        new byte[] { 170, 239, 1, 4, 136, 38 }));
                }
            }
            Throws<ArgumentException>(() => ColorfulProtocol.Encode(new byte[64], Rgb.White));
        });
        test("Aura vendor, narrow product set and query packets", () =>
        {
            Equal(0x0B05, (int)AuraProtocol.Vendor);
            True(AuraProtocol.Supported(0x19AF));
            True(!AuraProtocol.Supported(0x1B9B));
            var firmware = AuraProtocol.QueryFirmware();
            Equal(65, firmware.Length);
            True(firmware[0] == 0xEC && firmware[1] == 0x82 && firmware.Skip(2).All(b => b == 0));
            var config = AuraProtocol.QueryLayout();
            True(config[0] == 0xEC && config[1] == 0xB0 && config.Skip(2).All(b => b == 0));
        });
        test("AULA3-AR32-0309 with three headers and fixed lighting", () =>
        {
            var layout = Layout("AULA3-AR32-0309", 3, 3);
            Equal("AULA3-AR32-0309", layout.Firmware);
            Equal(4, layout.Zones.Length);
            Equal(new AuraZone(3, 4, 3), layout.Zones[0]);
            Equal(new AuraZone(0, 0, 120), layout.Zones[1]);
            Equal(new AuraZone(1, 1, 120), layout.Zones[2]);
            Equal(new AuraZone(2, 2, 120), layout.Zones[3]);
            foreach (var zone in layout.Zones)
            {
                var mode = AuraProtocol.DirectMode(zone);
                True(mode.Take(6).SequenceEqual(new byte[] { 0xEC, 0x35, zone.EffectChannel, 0, 0, 255 }));
                True(mode.Skip(6).All(b => b == 0));
            }
        });
        test("Legacy Aura boards and header-only boards use distinct ordering", () =>
        {
            var layout = Layout("AULA2-SAMPLE", 2, 5);
            Equal(new AuraZone(0, 4, 5), layout.Zones[0]);
            Equal(new AuraZone(1, 0, 120), layout.Zones[1]);
            var strip = Layout("AULA2-SAMPLE", 1, 0);
            Equal(new AuraZone(0, 0, 120), strip.Zones.Single());
        });
        test("Unexpected Aura reports never become write targets", () =>
        {
            Throws<InvalidDataException>(() => AuraProtocol.Parse(new byte[65], new byte[65], 80));
            Throws<InvalidDataException>(() => Layout("AULA", 5, 1));
            Throws<InvalidDataException>(() => Layout("AULA", 2, 65));
            Throws<InvalidDataException>(() => Layout("AULA", 0, 0));
            Throws<InvalidDataException>(() => Layout("AULA", 2, 1, 241));
            Throws<ArgumentOutOfRangeException>(() => AuraProtocol.Fill(new byte[65], new(1, 6, 10), 2, Rgb.Black));
            Throws<ArgumentOutOfRangeException>(() => AuraProtocol.Fill(new byte[5], new(1, 1, 10), 2, Rgb.Black));
        });
        test("All Aura lengths 1-240: offset, final flag, RGB order, cleared padding", () =>
        {
            var packet = new byte[AuraProtocol.Size];
            var color = new Rgb(47, 11, 8);
            for (int count = 1; count <= 240; count++)
            for (byte channel = 0; channel < 5; channel++)
            {
                var zone = new AuraZone(0, channel, count);
                var offset = 0;
                while (offset < count)
                {
                    var sent = AuraProtocol.Fill(packet, zone, offset, color);
                    True(sent is > 0 and <= 20);
                    Equal(0xEC, (int)packet[0]);
                    Equal(0x40, (int)packet[1]);
                    Equal(channel, (byte)(packet[2] & 127));
                    Equal(offset + sent == count, packet[2] >= 128);
                    Equal(offset, packet[3]);
                    Equal(sent, packet[4]);
                    for (int led = 0; led < sent; led++)
                    {
                        int p = 5 + 3 * led;
                        Equal(color, new Rgb(packet[p], packet[p + 1], packet[p + 2]));
                    }
                    True(packet.AsSpan(5 + 3 * sent).IndexOfAnyExcept((byte)0) == -1);
                    offset += sent;
                }
                Equal(count, offset);
            }
        });
        test("All permutations of RGB channel order", () =>
        {
            foreach (var order in Enum.GetValues<ColorOrder>())
            {
                var color = AuraProtocol.Reorder(new(1, 2, 3), order);
                var text = order.ToString();
                Equal(text, new string(new[] { color.R, color.G, color.B }.Select(b => " RGB"[b]).ToArray()));
            }
        });
        test("OpenRGB v1 controller with mode, matrix and non-ASCII label", () =>
        {
            var device = OpenRgbOutput.ParseController(Controller("键盘", 4, 5));
            Equal("键盘", device.Name);
            Equal(DeviceClass.Keyboard, device.Category);
            Equal(4, device.LedCount);
            Equal("Test", device.Detail);
            True(!device.Id.Contains("serial", StringComparison.Ordinal));
            Equal(device.Id, OpenRgbOutput.ParseController(Controller("键盘", 4)).Id);
        });
        test("OpenRGB counts unconfigured headers separately from the LEDs on a working controller", () =>
        {
            var board = OpenRgbOutput.ParseController(Controller("Board", 3, 0, emptyZones: 3), out var reason);
            Equal(3, board.LedCount);
            Equal(3, board.UnconfiguredZones);
            True(reason == null);
            var strip = OpenRgbOutput.ParseController(Controller("Strip", 0, 4, emptyZones: 1), out reason);
            Equal(1, strip.UnconfiguredZones);
            True(reason?.Contains("灯珠数为 0") == true);
        });
        test("All 21 OpenRGB categories retain their device identity and unknown types remain distinct", () =>
        {
            DeviceClass[] categories = [DeviceClass.Motherboard, DeviceClass.Memory, DeviceClass.Graphics,
                DeviceClass.Cooler, DeviceClass.Strip, DeviceClass.Keyboard, DeviceClass.Mouse, DeviceClass.Mousemat,
                DeviceClass.Headset, DeviceClass.HeadsetStand, DeviceClass.Gamepad, DeviceClass.Light, DeviceClass.Speaker,
                DeviceClass.Virtual, DeviceClass.Storage, DeviceClass.Case, DeviceClass.Microphone, DeviceClass.Accessory,
                DeviceClass.Keypad, DeviceClass.Laptop, DeviceClass.Monitor];
            for (int i = -1; i <= categories.Length; i++)
            {
                var device = OpenRgbOutput.ParseController(Controller("名称\n\u202E测试", 7, i), out var reason);
                Equal(i < 0 || i >= categories.Length ? DeviceClass.Other : categories[i], device.Category);
                Equal("名称测试", device.Name);
                True(reason == null);
            }
        });
        test("OpenRGB only streams to per-LED modes and respects custom mode precedence and persistence flags", () =>
        {
            static string? Skip(params (string, int, int)[] modes)
            {
                _ = OpenRgbOutput.ParseController(Controller("Device", 1, modes: modes), out var reason);
                return reason;
            }
            True(Skip() != null);
            True(Skip(("Rainbow", 32, 1)) != null);
            True(Skip(("Static", 64, 2)) != null);
            True(Skip(("Static", 32, 1)) == null);
            True(Skip(("Direct", 32, 1), ("Static", 544, 1)) == null);
            True(Skip(("Static", 32, 1), ("Direct", 544, 1))?.Contains("自动保存") == true);
            True(Skip(("Static", 544, 1), ("Custom", 32, 1)) == null);
            True(Skip(("Direct", 32, 0), ("Custom", 32, 1)) == null);
        });
        test("OpenRGB rejects truncated descriptions and absurd lengths", () =>
        {
            var source = Controller("Fixture", 3);
            for (var length = 4; length < source.Length; length++)
            {
                var copy = source[..length];
                BinaryPrimitives.WriteInt32LittleEndian(copy, length);
                try { OpenRgbOutput.ParseController(copy); throw new Exception("accepted short data"); }
                catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException) { }
            }
            source[8] = 0xFF;
            source[9] = 0xFF;
            Throws<InvalidDataException>(() => OpenRgbOutput.ParseController(source));
        });
        asyncTest("OpenRGB loopback: handshake, two memory devices, blackouts and partial reads", () => Loopback(1));
        asyncTest("OpenRGB mixed GPU and memory prevent parallel direct access", () => Loopback(2));
        asyncTest("A zero-LED motherboard is still claimed by OpenRGB", () => Loopback(0));
        asyncTest("A controller with automatic writes is skipped without blocking an adjacent RAM controller", () => Loopback(-1));
        asyncTest("OpenRGB: simultaneous output and blackout across all 21 known classes with gaps in controller indices",
            () => Loopback(-2));
        asyncTest("OpenRGB times out when a server never responds", async () =>
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(170));
            var join = OpenRgbOutput.ConnectAsync(((IPEndPoint)listener.LocalEndpoint).Port, timeout.Token);
            using var remote = await listener.AcceptTcpClientAsync();
            await ThrowsAsync<OperationCanceledException>(() => join);
        });
    }

    private static AuraLayout Layout(string firmware, byte headers, byte mainboard, int count = 120)
    {
        var name = new byte[65];
        name[0] = 236;
        name[1] = 2;
        Encoding.ASCII.GetBytes(firmware).CopyTo(name, 2);
        var data = new byte[65];
        data[0] = 236;
        data[1] = 48;
        data[6] = headers;
        data[31] = mainboard;
        return AuraProtocol.Parse(name, data, count);
    }

    private static byte[] Controller(string name, ushort count, int type = 1,
        (string Name, int Flags, int ColorMode)[]? modes = null, ushort emptyZones = 0)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        void Text(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value + '\0');
            writer.Write((ushort)bytes.Length);
            writer.Write(bytes);
        }
        writer.Write(0);
        writer.Write(type);
        Text(name);
        Text("Test");
        Text("fixture");
        Text("1.0");
        Text("serial");
        Text("local");
        modes ??= [("Direct", 32, 1)];
        writer.Write((ushort)modes.Length);
        writer.Write(0);
        foreach (var mode in modes)
        {
            Text(mode.Name);
            writer.Write(0);
            writer.Write(mode.Flags);
            for (int i = 0; i < 6; i++) writer.Write(i);
            writer.Write(mode.ColorMode);
            writer.Write((ushort)1);
            writer.Write(0xff55aa);
        }
        writer.Write((ushort)(1 + emptyZones));
        for (int i = 0; i < emptyZones; i++)
        {
            Text("ARGB");
            writer.Write(1);
            writer.Write(0);
            writer.Write(120);
            writer.Write(0);
            writer.Write((ushort)0);
        }
        Text("Zone");
        writer.Write(2);
        writer.Write(0);
        writer.Write((int)count);
        writer.Write((int)count);
        writer.Write((ushort)12);
        writer.Write(1);
        writer.Write(1);
        writer.Write(0);
        writer.Write(count);
        for (int i = 0; i < count; i++) { Text($"LED {i}"); writer.Write(i); }
        writer.Write(count);
        for (int i = 0; i < count; i++) writer.Write(0);
        var bytes = stream.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bytes, bytes.Length);
        return bytes;
    }

    private static async Task Loopback(int lastType)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = limit.Token;
        listener.Start();
        var join = OpenRgbOutput.ConnectAsync(((IPEndPoint)listener.LocalEndpoint).Port, token);
        using var remote = await listener.AcceptTcpClientAsync(token);
        remote.NoDelay = true;
        var stream = remote.GetStream();
        async Task<byte[]> Read(int expectedIndex, int expectedId)
        {
            var header = new byte[16];
            await stream.ReadExactlyAsync(header, token);
            Equal("ORGB", Encoding.ASCII.GetString(header, 0, 4));
            Equal(expectedIndex, BitConverter.ToInt32(header, 4));
            Equal(expectedId, BitConverter.ToInt32(header, 8));
            var body = new byte[BitConverter.ToInt32(header, 12)];
            await stream.ReadExactlyAsync(body, token);
            return body;
        }
        async Task Respond(int index, int code, byte[] data)
        {
            var bytes = new byte[16];
            "ORGB"u8.CopyTo(bytes);
            BitConverter.GetBytes(index).CopyTo(bytes, 4);
            BitConverter.GetBytes(code).CopyTo(bytes, 8);
            BitConverter.GetBytes(data.Length).CopyTo(bytes, 12);
            await stream.WriteAsync(bytes.AsMemory(0, 6), token);
            await stream.WriteAsync(bytes.AsMemory(6), token);
            await stream.WriteAsync(data.AsMemory(0, 2), token);
            await stream.WriteAsync(data.AsMemory(2), token);
        }
        Equal(6, BitConverter.ToInt32(await Read(0, 40)));
        await Respond(0, 40, BitConverter.GetBytes(1));
        Equal("Luma RGB\0", Encoding.UTF8.GetString(await Read(0, 50)));
        Equal(0, (await Read(0, 0)).Length);
        if (lastType == -2)
        {
            await Respond(0, 0, BitConverter.GetBytes(24));
            var indices = new List<int>();
            for (int i = 0; i < 24; i++)
            {
                Equal(1, BitConverter.ToInt32(await Read(i, 1)));
                var unsupported = i is 0 or 9 or 22;
                await Respond(i, 1, Controller($"Class {i}", 1, indices.Count,
                    unsupported ? [("Wave", 0, 0)] : [("Direct", 32, 1)]));
                if (!unsupported) indices.Add(i);
            }
            using var all = await join;
            Equal(21, all.Devices.Select(d => d.Category).Distinct().Count());
            Equal(3, all.Skipped.Count);
            True(all.Skipped.All(s => s.Cause == SkipCause.NoMode));
            True(!all.OnlyMemory);
            foreach (var color in new[] { Rgb.White, Rgb.Black })
            {
                await all.ApplyAsync(color, [], token);
                foreach (int i in indices)
                {
                    if (color == Rgb.White) Equal(0, (await Read(i, 1100)).Length);
                    var colors = await Read(i, 1050);
                    Equal(10, colors.Length);
                    Equal(color == Rgb.White ? 0xFFFFFF : 0, BitConverter.ToInt32(colors, 6));
                }
            }
            return;
        }
        await Respond(0, 0, BitConverter.GetBytes(2));
        for (int i = 0; i < 2; i++)
        {
            Equal(1, BitConverter.ToInt32(await Read(i, 1)));
            await Respond(i, 1, Controller($"Device {i}", (ushort)(i == 1 && lastType == 0 ? 0 : i + 2),
                i == 0 ? 1 : lastType, i == 1 && lastType == -1 ? [("Direct", 544, 1)] : null));
        }
        using var output = await join;
        Equal(lastType == 1, output.OnlyMemory);
        if (lastType is 0 or -1)
        {
            Equal(1, output.Devices.Count);
            True(output.Skipped.Single().Reason.Contains(lastType == 0 ? "灯珠数" : "自动保存"));
            Equal(lastType == 0 ? SkipCause.ZeroLength : SkipCause.AutoSave, output.Skipped.Single().Cause);
            await output.ApplyAsync(Rgb.White, [], token);
            Equal(0, (await Read(0, 1100)).Length);
            Equal(0x00FFFFFF, BitConverter.ToInt32(await Read(0, 1050), 6));
            await output.ApplyAsync(Rgb.Black, [], token);
            Equal(0, BitConverter.ToInt32(await Read(0, 1050), 6));
            output.Dispose();
            True(!output.IsAvailable);
            return;
        }
        Equal(2, output.Devices.Count);
        await output.ApplyAsync(new Rgb(40, 88, 122), [output.Devices[1].Id], token);
        for (int i = 0; i < 2; i++)
        {
            Equal(0, (await Read(i, 1100)).Length);
            var colors = await Read(i, 1050);
            Equal(colors.Length, BitConverter.ToInt32(colors));
            Equal((ushort)(2 + i), BitConverter.ToUInt16(colors, 4));
            for (int n = 6; n < colors.Length; n += 4)
                Equal(i == 0 ? 0x007A5828 : 0, BitConverter.ToInt32(colors, n));
        }
        await output.ApplyAsync(new Rgb(40, 88, 122), [], token);
        var frame = await Read(1, 1050);
        Equal(0x007A5828, BitConverter.ToInt32(frame, 6));
        await output.ApplyAsync(Rgb.Black, [], token);
        for (int i = 0; i < 2; i++) True((await Read(i, 1050)).Skip(6).All(b => b == 0));
        await Respond(0, 100, [0, 0, 0, 0]);
        while (output.IsAvailable) await Task.Delay(10, token);
    }
}
