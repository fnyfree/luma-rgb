using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

internal static class PanelPreviewChecks
{
    private static PanelPacket Frame(ScreenPreview? image, int position = 0, bool paused = false) =>
        new(PanelOp.Screen)
        {
            Screen = new(true, true, "connected", MonitorSample.Example, image, Position: position),
            Paused = paused
        };

    internal static async Task Run()
    {
        using var deadline = new CancellationTokenSource(15000);
        var ct = deadline.Token;
        var bytes = new byte[TrccProtocol.PixelBytes];
        bytes[0] = 37;
        var first = ScreenPreview.Publish(null, 320, bytes);
        StatusUpdates(first);
        await Measure(first, false, ct);
        await Measure(first, true, ct);

        var id = Guid.NewGuid();
        using var server = PanelWire.Listen(id);
        var accepting = PanelWire.Accept(server, Environment.ProcessId, ct);
        using var client = await PanelWire.Connect(id, Environment.ProcessId, ct);
        using var host = await accepting;
        client.Send(new(PanelOp.Ready));
        if (await host.Receive(ct) is not { Op: PanelOp.Ready, SupportsPreviewReuse: true })
            throw new Exception("Missing panel capabilities.");

        async Task<ScreenPreview> Deliver(ScreenPreview image, int position, bool paused)
        {
            host.Send(Frame(image, position, paused));
            var packet = await client.Receive(ct);
            if (packet.Screen?.Preview is not { } actual || packet.Screen.Position != position ||
                packet.Paused != paused || actual.PixelWidth != image.PixelWidth)
                throw new Exception("Frame, progress or pause state lost.");
            return actual;
        }

        var received = await Deliver(first, 0, false);
        host.Send(new(PanelOp.Minute));
        if ((await client.Receive(ct)).Op != PanelOp.Minute ||
            !ReferenceEquals(received, await Deliver(first, 125, true)))
            throw new Exception("A progress update sent an unchanged preview again.");

        // Publish changes the frame identity even when it writes into the old backing array.
        bytes[0] = 89;
        var changed = ScreenPreview.Publish(first, 320, bytes);
        var next = await Deliver(changed, 250, false);
        var copy = new byte[bytes.Length];
        next.CopyTo(copy);
        if (ReferenceEquals(received, next) || !bytes.AsSpan().SequenceEqual(copy))
            throw new Exception("A newly published frame reused stale pixels.");
        var portrait = ScreenPreview.Publish(changed, 240, bytes);
        var rotated = await Deliver(portrait, 375, false);
        host.Send(Frame(null));
        if ((await client.Receive(ct)).Screen is not { Preview: null } ||
            ReferenceEquals(rotated, await Deliver(portrait, 500, true)))
            throw new Exception("The image survived a clear or the next key frame was lost.");

        // A 300 KiB image cannot drain into the 64 KiB pipe until reads resume. Superseded
        // updates must never become the basis for a reuse marker on the receiving side.
        bytes[0] = 223;
        var newest = ScreenPreview.Publish(portrait, 240, bytes);
        for (int i = 1; i <= 256; i++) host.Send(Frame(i < 128 ? changed : newest, i, i == 256));
        host.Send(new(PanelOp.Notice, Text: "done"));
        PanelPacket? latest = null;
        while (await client.Receive(ct) is { Op: PanelOp.Screen } update) latest = update;
        if (latest is not { Paused: true, Screen: { Position: 256, Preview.PixelWidth: 240 } })
            throw new Exception("A blocked panel did not converge on the latest frame.");
        latest.Screen.Preview.CopyTo(copy);
        if (!bytes.AsSpan().SequenceEqual(copy)) throw new Exception("Latest frame bytes were skipped.");

        host.Send(Frame(null));
        _ = await client.Receive(ct);
        var malformed = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(malformed, 2);
        BinaryPrimitives.WriteInt32LittleEndian(malformed.AsSpan(4), -1);
        await server.WriteAsync(malformed, ct);
        try { _ = await client.Receive(ct); throw new Exception("Reuse without a prior image was accepted."); }
        catch (InvalidDataException) { }
    }

    private static void StatusUpdates(ScreenPreview preview)
    {
        var last = Frame(null);
        var status = last.Screen! with { Sensors = default, Preview = preview };
        if (PanelHost.ScreenUpdate(last, status, false, false) != null ||
            PanelHost.ScreenUpdate(last, status, false, true)?.Screen != status ||
            PanelHost.ScreenUpdate(last, status, true, false) is not { Paused: true, Screen.Preview: null } ||
            PanelHost.ScreenUpdate(last, status with { Connected = false, Message = "lost" }, false, false)
                is not { Screen: { Connected: false, Message: "lost", Preview: null } })
            throw new Exception("Hidden previews should suppress sensors but retain connection and pause state.");
    }

    private static async Task Measure(ScreenPreview image, bool supportsReuse, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        using var server = PanelWire.Listen(id);
        var accepting = PanelWire.Accept(server, Environment.ProcessId, ct);
        using var peer = new NamedPipeClientStream(".", PanelWire.Name(id), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await peer.ConnectAsync(ct);
        using var host = await accepting;
        var prefix = new byte[8];
        byte[] ready = supportsReuse
            ? JsonSerializer.SerializeToUtf8Bytes(new { Op = PanelOp.Ready, SupportsPreviewReuse = true })
            : JsonSerializer.SerializeToUtf8Bytes(new { Op = PanelOp.Ready });
        BinaryPrimitives.WriteInt32LittleEndian(prefix, ready.Length);
        await peer.WriteAsync(prefix, ct);
        await peer.WriteAsync(ready, ct);
        if ((await host.Receive(ct)).Op != PanelOp.Ready) throw new Exception("Ready handshake failed.");
        int total = 0;
        var scratch = new byte[TrccProtocol.PixelBytes];
        for (int i = 0; i < 16; i++)
        {
            host.Send(Frame(image, i * 125));
            await peer.ReadExactlyAsync(prefix, ct);
            int size = BinaryPrimitives.ReadInt32LittleEndian(prefix);
            int width = BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan(4));
            if (width != (supportsReuse && i > 0 ? -1 : image.PixelWidth))
                throw new Exception("Unexpected repeated frame or missing first frame.");
            await peer.ReadExactlyAsync(scratch.AsMemory(0, size), ct);
            total += prefix.Length + size;
            if (width > 0)
            {
                await peer.ReadExactlyAsync(scratch, ct);
                total += scratch.Length;
            }
        }
        Console.WriteLine($"Preview IPC ({(supportsReuse ? "reuse" : "legacy")}), 16 reports: {total} bytes");
    }
}
