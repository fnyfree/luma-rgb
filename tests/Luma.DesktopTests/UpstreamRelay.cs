using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Luma.DesktopTests;

// A synthetic, loopback-only SDK 4 peer supplies devices to the unmodified OpenRGB
// binary. The official server serializes those devices as SDK 6 and forwards writes
// back to us. Both ends must agree without exposing any actual hardware.
internal sealed class UpstreamRelay
{
    private const int Families = 21, Total = Families + 1;
    private readonly string _prefix = "Luma-Fake-" + Guid.NewGuid().ToString("N")[..12] + "-";
    private readonly HashSet<int> _changed = [], _black = [], _seen = [];
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _painted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _split = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _off = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly Rgb TestColor = new(33, 54, 192);

    private byte[] Controller(int id)
    {
        bool direct = id < Families;
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory);
        void String(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text + '\0');
            writer.Write((ushort)bytes.Length);
            writer.Write(bytes);
        }
        writer.Write(0);
        writer.Write(id % Families);
        String(_prefix + id);
        String("Luma tests");
        String("Virtual test strip");
        String("1.0");
        String("");
        String("loopback-" + id);
        writer.Write((ushort)1);
        writer.Write(0);
        String(direct ? "Direct" : "Static");
        writer.Write(0);
        writer.Write(direct ? 32 : 64);
        writer.Write(0); writer.Write(0); // speed range
        writer.Write(0); writer.Write(0); // brightness range
        writer.Write(direct ? 0 : 1); writer.Write(direct ? 0 : 1);
        writer.Write(0); writer.Write(0); writer.Write(0);
        writer.Write(direct ? 1 : 2);
        writer.Write((ushort)(direct ? 0 : 1));
        if (!direct) writer.Write(0);
        int zones = id == 0 ? 2 : 1;
        writer.Write((ushort)zones);
        for (int i = 0; i < zones; i++)
        {
            String("Strip " + i);
            writer.Write(1);
            writer.Write(2 / zones); writer.Write(2 / zones); writer.Write(2 / zones);
            writer.Write((ushort)0); writer.Write((ushort)0); // matrix, segments
        }
        writer.Write((ushort)2);
        String("A"); writer.Write(0);
        String("B"); writer.Write(1);
        writer.Write((ushort)2);
        writer.Write(0); writer.Write(0);
        writer.Flush();
        var body = memory.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(body, body.Length);
        return body;
    }

    private async Task Serve(TcpListener listener, CancellationToken token)
    {
        using var socket = await listener.AcceptTcpClientAsync(token);
        socket.NoDelay = true;
        using var stream = socket.GetStream();
        var header = new byte[16];
        while (!token.IsCancellationRequested)
        {
            await stream.ReadExactlyAsync(header, token);
            int id = BitConverter.ToInt32(header, 4);
            int code = BitConverter.ToInt32(header, 8);
            int length = BitConverter.ToInt32(header, 12);
            if (!header.AsSpan(0, 4).SequenceEqual("ORGB"u8) || length is < 0 or > 4096 || id is < 0 or >= Total)
                throw new InvalidDataException("Unexpected relay header.");
            byte[] payload = new byte[length];
            await stream.ReadExactlyAsync(payload, token);
            byte[]? reply = null;
            switch (code)
            {
                case 40: reply = BitConverter.GetBytes(4); break;
                case 50: break; // local client label
                case 0: reply = BitConverter.GetBytes(Total); break;
                case 1:
                    reply = Controller(id);
                    _seen.Add(id);
                    break;
                case 1100 when id < Families: break;
                case 1050 when id < Families:
                    if (payload.Length != 14 || BitConverter.ToInt32(payload) != 14 || BitConverter.ToUInt16(payload, 4) != 2)
                        throw new InvalidDataException("Relay pixel count mismatch.");
                    if (id == 0 && BitConverter.ToUInt32(payload, 6) == 0 &&
                        payload.AsSpan(10).SequenceEqual(new byte[] { TestColor.R, TestColor.G, TestColor.B, 0 }))
                    {
                        _split.TrySetResult();
                        break;
                    }
                    if (!payload.AsSpan(6, 4).SequenceEqual(payload.AsSpan(10)))
                        throw new InvalidDataException("Relay zone mismatch.");
                    Record(id, payload.AsSpan(6, 4));
                    break;
                case 1101 when id == Families:
                    if (payload.Length < 16 || BitConverter.ToInt32(payload) != payload.Length ||
                        BitConverter.ToUInt16(payload, payload.Length - 6) != 1)
                        throw new InvalidDataException("Relay static mode mismatch.");
                    Record(id, payload.AsSpan(payload.Length - 4));
                    break;
                default: throw new InvalidDataException($"Unexpected SDK operation {code} for fixture {id}.");
            }
            if (reply == null) continue;
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), reply.Length);
            await stream.WriteAsync(header, token);
            await stream.WriteAsync(reply, token);
            if (_seen.Count == Total) _loaded.TrySetResult();
        }
    }

    private void Record(int id, ReadOnlySpan<byte> bytes)
    {
        var color = new Rgb(bytes[0], bytes[1], bytes[2]);
        if (color == TestColor) _changed.Add(id);
        else if (color == Rgb.Black && _changed.Contains(id)) _black.Add(id);
        else if (color != Rgb.Black) throw new InvalidDataException($"Relay changed fixture {id} to {color}.");
        if (_changed.Count == Total) _painted.TrySetResult();
        if (_black.Count == Total) _off.TrySetResult();
    }

    internal async Task Verify(string directory, string profile)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(22));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var config = Directory.CreateDirectory(Path.Combine(profile, "OpenRGB"));
        File.WriteAllText(Path.Combine(config.FullName, "OpenRGB.json"), """{"Server":{"all_controllers":true}}""");
        var command = OwnedEngine.Command(directory, profile, port, true);
        command.ArgumentList.Add("--client");
        command.ArgumentList.Add($"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
        using var pin = ComponentStore.LockRuntime(directory, token);
        using var process = Process.Start(command) ?? throw new IOException("Official relay not started.");
        var server = Serve(listener, token);
        async Task Until(Task stage)
        {
            if (await Task.WhenAny(server, stage).WaitAsync(token) == server) await server;
            await stage.WaitAsync(token);
        }
        try
        {
            await Until(_loaded.Task);
            Console.WriteLine("OpenRGB requested all synthetic SDK 4 devices.");
            for (;;)
            {
                if (process.HasExited) throw new IOException($"Official relay exited with {process.ExitCode}.");
                OpenRgbOutput? connection = null;
                try { connection = await OpenRgbOutput.ConnectAsync(port, token, allowEmpty: true); }
                catch (DeviceBusyException) { }
                catch (IOException e) when (e.InnerException is SocketException || e is EndOfStreamException) { }
                using (connection)
                {
                    if (connection != null && connection.Devices.Count + connection.Skipped.Count == Total)
                    {
                        if (connection.Version != 6 || connection.Skipped.Count != 0 || connection.ExcludesMotherboards ||
                            connection.Devices.Any(d => !d.Name.StartsWith(_prefix, StringComparison.Ordinal) || d.LedCount != 2) ||
                            connection.Devices.Select(d => d.Category).Distinct().Count() != Families ||
                            connection.Devices.Count(d => d.UniformColor) != 1 ||
                            connection.Devices.Sum(d => d.Sections.Length) != 2)
                            throw new InvalidDataException("Unexpected device in synthetic relay. No write permitted.");
                        await connection.ApplyAsync(TestColor, [], token);
                        await Until(_painted.Task);
                        string part = connection.Devices.Single(d => d.Sections.Length == 2).Sections[0].Id;
                        await connection.ApplyAsync(TestColor, [part], token);
                        await Until(_split.Task);
                        await connection.ApplyAsync(Rgb.Black, [], token);
                        await Until(_off.Task);
                        Console.WriteLine("Verified OpenRGB 1.1 SDK 6 to 4 relay: RGB and blackout in 21 categories plus fixed color, selective blackout on a dual-zone board.");
                        return;
                    }
                }
                await Task.Delay(200, token);
            }
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"Official relay timeout. Described {_seen.Count}, colored {_changed.Count}, black {_black.Count}.");
        }
        finally
        {
            timeout.Cancel();
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync();
            try { await server; }
            catch (Exception error) when (error is OperationCanceledException or EndOfStreamException or SocketException) { }
        }
    }
}
