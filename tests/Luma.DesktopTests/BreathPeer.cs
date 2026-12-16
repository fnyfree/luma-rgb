using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Tests;

namespace Luma.DesktopTests;

// Record frames after they have actually crossed the SDK socket. The listener
// owns its ephemeral port for the entire run. No discovery or vendor software.
internal sealed class BreathPeer : IOutputFactory, IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(35));
    private readonly Task _server;
    internal readonly List<(long At, byte Blue)> Modes = new(256);

    internal BreathPeer(List<(long At, byte Blue)> pixels)
    {
        _listener.Start(1);
        _server = Task.Run(() => Serve(pixels, _limit.Token));
    }

    public string? Conflict(OutputKind kind) => null;
    public async Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken cancellation) =>
        await OpenRgbOutput.ConnectAsync(((IPEndPoint)_listener.LocalEndpoint).Port, cancellation).ConfigureAwait(false);

    private async Task Serve(List<(long At, byte Blue)> pixels, CancellationToken token)
    {
        using var client = await _listener.AcceptTcpClientAsync(token);
        client.NoDelay = true;
        var stream = client.GetStream();
        var header = new byte[16];
        var body = new byte[4096];
        static byte[] Fields(params int[] values) => values.SelectMany(BitConverter.GetBytes).ToArray();
        static byte[] Packet(int id, int command, byte[] payload) =>
            [.. "ORGB"u8, .. Fields(id, command, payload.Length), .. payload];
        var replies = new Dictionary<(int, int), byte[]>();
        void Ack(int id, int code, byte[]? prefix = null) =>
            replies.Add((id, code), [.. prefix ?? [], .. Packet(id, 10, Fields(code, 0))]);
        Ack(0, 40, [.. Packet(0, 40, Fields(6)), .. Packet(0, 51, "Loopback\0"u8.ToArray())]);
        Ack(0, 52, Packet(0, 53, Fields(0)));
        Ack(0, 50);
        Ack(0, 0, Packet(0, 0, Fields(2, 1, 2)));
        Ack(1, 1, Packet(1, 1, OpenRgbChecks.Description(6, "Static", type: 2)));
        Ack(2, 1, Packet(2, 1, OpenRgbChecks.Description(6, "Direct", type: 6, zones: 3, leds: 3,
            vendor: "SteelSeries", location: @"HID: \\?\HID#VID_1038&PID_1838&MI_03#loopback")));
        Ack(1, 1101);
        Ack(2, 1100);
        Ack(2, 1050);
        while (true)
        {
            int read = await stream.ReadAsync(header, token);
            if (read == 0) return;
            await stream.ReadExactlyAsync(header.AsMemory(read), token);
            int id = BitConverter.ToInt32(header, 4), command = BitConverter.ToInt32(header, 8);
            int size = BitConverter.ToInt32(header, 12);
            if (!header.AsSpan(0, 4).SequenceEqual("ORGB"u8) || (uint)size > body.Length ||
                !replies.TryGetValue((id, command), out var reply))
                throw new InvalidDataException("Unexpected SDK command.");
            await stream.ReadExactlyAsync(body.AsMemory(0, size), token);
            long now = Stopwatch.GetTimestamp();
            if (command == 1101)
            {
                if (size < 8) throw new InvalidDataException("Incomplete static mode.");
                Modes.Add((now, body[size - 2]));
            }
            if (command == 1050)
            {
                if (size != 18) throw new InvalidDataException("Unexpected RGBX payload.");
                pixels.Add((now, body[8]));
            }
            await stream.WriteAsync(reply, token);
        }
    }

    internal void Finish() => _server.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
    public void Dispose()
    {
        _limit.Cancel();
        _listener.Stop();
        _limit.Dispose();
    }
}
