using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Luma.Tests;

internal static partial class OpenRgbChecks
{
    private static void RegisterHeaders(Action<string, Action> test, Action<string, Func<Task>> asyncTest)
    {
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
        private readonly CancellationTokenSource _timeout = new(4000);
        private TcpClient? _socket;
        private NetworkStream Stream => _socket!.GetStream();
        internal bool Selected { get; private set; }
        internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        internal CancellationToken Token => _timeout.Token;
        internal HeaderPeer() => _listener.Start();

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

        internal async Task<byte[]> Expect(int id, int code, byte[]? reply = null)
        {
            var body = await Read(id, code);
            if (code == 1100) Selected = true;
            if (reply != null) await Write(id, code == 52 ? 53 : code, reply);
            if (code == 40) await Write(0, 51, "Test\0"u8.ToArray());
            await Write(id, 10, Fields(code, 0));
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
