using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Microsoft.Win32.SafeHandles;

namespace Luma.DesktopTests;

// Exercise the actual Win32 overlapped transport on private byte pipes. No USB
// device, sensor, desktop handle or permanent setting is needed by these tests.
internal static class HidWindowChecks
{
    private const int Report = TrccProtocol.Block + 1;
    private const int Count = TrccProtocol.FrameBytes / TrccProtocol.Block;

    internal static void Run(Action<bool, string> verify)
    {
        CheckAura(verify);
        verify(CoolerHid.SupportsWindow(51, 0) && !CoolerHid.SupportsWindow(51, 1) &&
               !CoolerHid.SupportsWindow(53, 0) && !CoolerHid.SupportsWindow(58, 0),
            "only PM51 variant 0 uses the measured USB submission window");
        // Only definitive refusals may pin the process to single-report writes. Pending
        // waits, cancellations and gone devices recover on their own after sleep, resume
        // or a replug, so none of them may latch the fallback.
        verify(HidWriteWindow.RejectsQueuedWrites(1) && HidWriteWindow.RejectsQueuedWrites(50) &&
               HidWriteWindow.RejectsQueuedWrites(87) && HidWriteWindow.RejectsQueuedWrites(1784) &&
               !HidWriteWindow.RejectsQueuedWrites(258) && !HidWriteWindow.RejectsQueuedWrites(996) &&
               !HidWriteWindow.RejectsQueuedWrites(995) && !HidWriteWindow.RejectsQueuedWrites(1167) &&
               !HidWriteWindow.RejectsQueuedWrites(31) && !HidWriteWindow.RejectsQueuedWrites(55) &&
               !HidWriteWindow.RejectsQueuedWrites(109) && !HidWriteWindow.RejectsQueuedWrites(0),
            "only unsupported-queue and invalid-buffer codes latch the serial LCD fallback");
        using var writer = new HidWriteWindow();
        verify(CoolerHid.ReducedDepth(32, 1784) == 16 && CoolerHid.ReducedDepth(32, 87) == 16 &&
               CoolerHid.ReducedDepth(16, 1784) == 1 && CoolerHid.ReducedDepth(32, 1) == 1 &&
               CoolerHid.ReducedDepth(32, 996) == 32 && CoolerHid.ReducedDepth(16, 258) == 16,
            "larger LCD buffers fall back to the original group size before serial transfers");
        var frame = new byte[TrccProtocol.FrameBytes];
        new Random(96).NextBytes(frame);
        using (var pipe = Connect(1024, out var client))
        using (client)
        {
            bool cancelled = false, invalid = false, stalled = false;
            try { writer.Send(client, frame, new CancellationToken(true)); }
            catch (OperationCanceledException) { cancelled = true; }
            try { writer.Send(client, frame.AsSpan(1), default); }
            catch (InvalidDataException) { invalid = true; }
            verify(cancelled && invalid, "cancellation and incomplete LCD frames stop before writing");
            // The receiver is deliberately not reading. A small buffer forces pending
            // operations, which must all be drained before this window can be reused.
            try { writer.Send(client, frame, default); }
            catch (IOException e) when (e.HResult is 258 or 996) { stalled = true; }
            verify(stalled && writer.Usable,
                "a stalled LCD wait reports a still-pending transfer and stays reusable after the bounded drain");
        }

        using var receiver = Connect(Report * Count * 2, out var sender);
        using (sender)
        {
            var received = new byte[Report * Count];
            for (int pass = 1; pass <= 2; pass++)
            {
                new Random(pass).NextBytes(frame);
                using var timeout = new CancellationTokenSource(3000);
                var read = receiver.ReadExactlyAsync(received, timeout.Token).AsTask();
                writer.Send(sender, frame, default, pass == 1 ? 16 : HidWriteWindow.Depth);
                read.GetAwaiter().GetResult();
                bool match = true;
                for (int i = 0; i < Count; i++)
                {
                    match &= received[Report * i] == 0 &&
                        received.AsSpan(Report * i + 1, TrccProtocol.Block)
                            .SequenceEqual(frame.AsSpan(i * TrccProtocol.Block, TrccProtocol.Block));
                }
                verify(match && Count % HidWriteWindow.Depth != 0,
                    $"LCD frame {pass} preserves every report ID, payload, order and partial final group");
            }
            // Closing the peer turns the next submission into an immediate failure. A gone
            // device (broken pipe) is transient, exactly like a pending timeout: neither
            // may latch the serial fallback, so a reconnect can retry the queued window.
            receiver.Dispose();
            bool transient = false;
            try { writer.Send(sender, frame, default); }
            catch (IOException e) { transient = !HidWriteWindow.RejectsQueuedWrites(e.HResult); }
            verify(transient, "a broken LCD pipe reports a transient error that never latches the fallback");
        }
        // All reusable slots have completed at least once. A signaled event left
        // by the previous group must not satisfy the next pending USB-style write.
        using var blocked = Connect(1024, out var pending);
        using (pending)
        {
            long before = Environment.TickCount64;
            bool timedOut = false;
            try { writer.Send(pending, frame, default); }
            catch (IOException e) when (e.HResult is 258 or 996) { timedOut = true; }
            verify(timedOut && writer.Usable && Environment.TickCount64 - before >= 500,
                "overlapped events wait for the new write after a successful group");
        }
    }

    private static void CheckAura(Action<bool, string> verify)
    {
        using var writer = new HidWriteWindow(header: true);
        using var receiver = Connect(65536, out var sender);
        // Unlike the LCD, this handle has runtime I/O completion callbacks.
        // Interleave regular FileStream writes and native groups on that handle.
        using var stream = new FileStream(sender, FileAccess.Write, 1, isAsync: true);
        using var timeout = new CancellationTokenSource(5000);
        var token = timeout.Token;
        byte[] apply = new byte[AuraProtocol.Size];
        bool cancelled = false, invalid = false;
        try { writer.StageHeader(sender, new(0, 0, 120), default, new CancellationToken(true)); }
        catch (OperationCanceledException) { cancelled = true; }
        try { writer.StageHeader(sender, new(0, 4, 120), default, token); }
        catch (InvalidOperationException) { invalid = true; }
        verify(cancelled && invalid, "Aura cancellation and unsupported zones stop before any report");
        foreach (int length in new[] { 41, 60, 61, 99, 101, 120, 121, 201, 240 })
        {
            AuraZone zone = new(2, 2, length);
            Rgb color = new(14, (byte)length, 81);
            var expected = new byte[((length + 19) / 20) * AuraProtocol.Size];
            for (int offset = 0; offset < length; offset += 20)
                AuraProtocol.Fill(expected.AsSpan(offset / 20 * AuraProtocol.Size, AuraProtocol.Size), zone, offset, color);
            var actual = new byte[expected.Length];
            var read = receiver.ReadExactlyAsync(actual, token).AsTask();
            int led = writer.StageHeader(stream.SafeFileHandle, zone, color, token);
            int tail = AuraProtocol.Fill(apply, zone, led, color);
            stream.WriteAsync(apply, token).AsTask().GetAwaiter().GetResult();
            read.GetAwaiter().GetResult();
            if (led + tail != length || apply[2] != 0x82 || !expected.AsSpan().SequenceEqual(actual))
                throw new Exception("Aura missing, reordered or premature apply report.");
        }
        verify(writer.Usable, "Aura grouped writes, including partial groups, match the serial protocol byte for byte");
    }

    private static NamedPipeServerStream Connect(int capacity, out SafeFileHandle sender)
    {
        string name = "Luma-LCD-" + Guid.NewGuid().ToString("N");
        var receiver = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, capacity, 0);
        // A raw handle keeps the .NET thread-pool IO completion port off our OVERLAPPEDs.
        sender = CreateFileW(@"\\.\pipe\" + name, 0x40000000, FileShare.None, 0, FileMode.Open, 0x40000000, 0);
        try
        {
            if (sender.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            receiver.WaitForConnection();
            return receiver;
        }
        catch { sender.Dispose(); receiver.Dispose(); throw; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        FileMode mode, uint flags, nint template);
}
