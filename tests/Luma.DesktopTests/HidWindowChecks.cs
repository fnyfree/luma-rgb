using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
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
        verify(CoolerHid.SupportsWindow(51, 0) && !CoolerHid.SupportsWindow(51, 1) &&
               !CoolerHid.SupportsWindow(53, 0) && !CoolerHid.SupportsWindow(58, 0),
            "only PM51 variant 0 uses the measured USB submission window");
        // Only definitive refusals may pin the process to single-report writes. Pending
        // waits, cancellations and gone devices recover on their own after sleep, resume
        // or a replug, so none of them may latch the fallback.
        verify(CoolerHid.RejectsQueuedWrites(1) && CoolerHid.RejectsQueuedWrites(50) &&
               CoolerHid.RejectsQueuedWrites(87) && CoolerHid.RejectsQueuedWrites(1784) &&
               !CoolerHid.RejectsQueuedWrites(258) && !CoolerHid.RejectsQueuedWrites(996) &&
               !CoolerHid.RejectsQueuedWrites(995) && !CoolerHid.RejectsQueuedWrites(1167) &&
               !CoolerHid.RejectsQueuedWrites(31) && !CoolerHid.RejectsQueuedWrites(55) &&
               !CoolerHid.RejectsQueuedWrites(109) && !CoolerHid.RejectsQueuedWrites(0),
            "only unsupported-queue and invalid-buffer codes latch the serial LCD fallback");
        using var writer = new CoolerHid.FrameWindow();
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
                writer.Send(sender, frame, default, pass == 1 ? 16 : CoolerHid.FrameWindow.Depth);
                read.GetAwaiter().GetResult();
                bool match = true;
                for (int i = 0; i < Count; i++)
                {
                    match &= received[Report * i] == 0 &&
                        received.AsSpan(Report * i + 1, TrccProtocol.Block)
                            .SequenceEqual(frame.AsSpan(i * TrccProtocol.Block, TrccProtocol.Block));
                }
                verify(match && Count % CoolerHid.FrameWindow.Depth != 0,
                    $"LCD frame {pass} preserves every report ID, payload, order and partial final group");
            }
            // Closing the peer turns the next submission into an immediate failure. A gone
            // device (broken pipe) is transient, exactly like a pending timeout: neither
            // may latch the serial fallback, so a reconnect can retry the queued window.
            receiver.Dispose();
            bool transient = false;
            try { writer.Send(sender, frame, default); }
            catch (IOException e) { transient = !CoolerHid.RejectsQueuedWrites(e.HResult); }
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
