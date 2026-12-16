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
        using var writer = new CoolerHid.FrameWindow();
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
                writer.Send(sender, frame, default);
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
            // Closing the peer turns the next submission into an immediate refusal. Only
            // a definitive code like this may pin the process to single-report writes;
            // a pending timeout (258/996) or a cancellation (998) must never latch it.
            receiver.Dispose();
            bool refused = false;
            try { writer.Send(sender, frame, default); }
            catch (IOException e) { refused = e.HResult is not (258 or 996 or 998); }
            verify(refused, "a refused LCD write carries a definitive error code, not a timeout");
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
