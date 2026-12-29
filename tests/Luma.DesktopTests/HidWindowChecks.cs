using System.Diagnostics;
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
    // One 120-LED header on a board that needs no initialization packet.
    private static readonly AuraZone Strip = new(0, 0, 120);
    private static readonly AuraInterface Board = new("simulation", 0x18F3, 0xFF72, 0x00A1, 65, 65, 0);

    internal static void Run(Action<bool, string> verify)
    {
        CheckAura(verify);
        CheckReplay(verify).GetAwaiter().GetResult();
        // The sender can synchronously wait for the pipe while our simulated
        // receiver and cancellation timer need a worker. On a single CPU the
        // pool can take longer to add one than the entire 600 ms assertion.
        ThreadPool.GetMinThreads(out int workers, out int io);
        bool raised = workers < 2 && ThreadPool.SetMinThreads(2, io);
        try { CheckBlackout(verify).GetAwaiter().GetResult(); }
        finally { if (raised) ThreadPool.SetMinThreads(workers, io); }
        CheckUndrained(verify).GetAwaiter().GetResult();
        verify(CoolerHid.SupportsWindow(51, 0) && !CoolerHid.SupportsWindow(51, 1) &&
               !CoolerHid.SupportsWindow(52, 0) && !CoolerHid.SupportsWindow(53, 0) && !CoolerHid.SupportsWindow(58, 0),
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

        // A report still pending when the budget of its group ends is one real timeout. It
        // is cancelled and drained, never reported as ERROR_IO_INCOMPLETE or as a refusal.
        // The pipe takes four of the five staged reports and not one byte more.
        using (var stalled = Connect(260, out var full))
        using (full)
        {
            var watch = Stopwatch.StartNew();
            int error = 0;
            try { writer.StageHeader(full, new(0, 0, 120), default, token); }
            catch (IOException e) { error = e.HResult; }
            verify(error == 258 && watch.ElapsedMilliseconds is >= 600 and < 1500 && writer.Usable,
                "an Aura group left pending reports one real timeout and stays reusable after the drain");
        }
        // A token cancelled during a group must not wait for that budget: the issued reports
        // are cancelled and drained at once and the window remains usable.
        using (var stalled = Connect(260, out var full))
        using (full)
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            cancel.CancelAfter(85);
            var watch = Stopwatch.StartNew();
            bool canceled = false;
            try { writer.StageHeader(full, new(0, 0, 120), default, cancel.Token); }
            catch (OperationCanceledException) { canceled = true; }
            verify(canceled && watch.ElapsedMilliseconds < 600 && writer.Usable,
                "a token cancelled inside an Aura group ends the wait at once and keeps the window usable");
        }
        // A byte pipe completes writes in order, so the order some drivers produce is replayed
        // against the policy itself: the last report is done, an earlier one is not.
        var order = new List<int>();
        var done = new[] { false, true, true, true, true };
        HidWriteWindow.Settle(5, 65, Environment.TickCount64 + 650, (slot, wait) =>
        {
            order.Add(slot);
            // The earlier report completes only because it was given the remaining budget.
            if (!done[slot] && wait <= 0) throw new InvalidOperationException("An earlier report was judged without a wait.");
            done[slot] = true;
            return 65;
        });
        bool shortWrite = false, left = false;
        try { HidWriteWindow.Settle(5, 65, Environment.TickCount64 + 650, (slot, _) => slot == 2 ? 64u : 65u); }
        catch (IOException e) { shortWrite = e.HResult == 24; }
        try { HidWriteWindow.Settle(5, 65, Environment.TickCount64 + 650, (_, _) => throw new IOException("pending", 258)); }
        catch (IOException e) { left = e.HResult == 258; }
        verify(order.SequenceEqual(new[] { 0, 1, 2, 3, 4 }) && done.All(flag => flag) && shortWrite && left &&
                HidWriteWindow.IncompleteTransfer(24) && HidWriteWindow.IncompleteTransfer(258) &&
                !HidWriteWindow.RejectsQueuedWrites(24) && !HidWriteWindow.RejectsQueuedWrites(258) &&
                HidWriteWindow.ReplaysSerially(24) && HidWriteWindow.ReplaysSerially(258) &&
                HidWriteWindow.ReplaysSerially(1784) && !HidWriteWindow.ReplaysSerially(995) &&
                !HidWriteWindow.ReplaysSerially(109) && !HidWriteWindow.ReplaysSerially(31),
            "a report completed after a later one is awaited, and short, pending and refused transfers are told apart");
        // One budget covers the group: the time an earlier report takes is taken out of
        // what a later one is still given. The tick clock only moves in steps of about
        // 15 ms, so the two waits are compared with each other instead of with a fixed
        // elapsed time. Sleep never returns early, so the later one is bound to be smaller;
        // the wide budget keeps a collector pause harmless.
        int first = 0, later = 0;
        HidWriteWindow.Settle(2, 65, Environment.TickCount64 + 5000, (slot, wait) =>
        {
            if (slot == 0) { first = wait; Thread.Sleep(100); }
            else later = wait;
            return 65;
        });
        verify(later > 0 && later < first, "a later report only receives the budget left by an earlier one");
        // Both stalled groups were drained. A full group must still match the protocol byte for byte.
        using var again = Connect(65536, out var fresh);
        using (fresh)
        using (var resumed = new FileStream(fresh, FileAccess.Write, 1, isAsync: true))
        {
            AuraZone zone = new(2, 2, 240);
            Rgb color = new(9, 200, 33);
            var expected = new byte[12 * AuraProtocol.Size];
            for (int offset = 0; offset < 240; offset += 20)
                AuraProtocol.Fill(expected.AsSpan(offset / 20 * AuraProtocol.Size, AuraProtocol.Size), zone, offset, color);
            var actual = new byte[expected.Length];
            var read = again.ReadExactlyAsync(actual, token).AsTask();
            int led = writer.StageHeader(resumed.SafeFileHandle, zone, color, token);
            AuraProtocol.Fill(apply, zone, led, color);
            resumed.WriteAsync(apply, token).AsTask().GetAwaiter().GetResult();
            read.GetAwaiter().GetResult();
            verify(led == 220 && expected.AsSpan().SequenceEqual(actual),
                "an Aura window stays byte exact after a timeout and a cancellation");
        }
    }

    // The real output over a private duplex pipe. The receiver answers the handshake and
    // then reads nothing until Drain is called, so a group larger than the pipe's input
    // quota is left pending exactly like a slow controller would leave it.
    private static (NamedPipeServerStream Server, FileStream Stream) HeldPipe(int quota)
    {
        string name = "Luma-Aura-" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, quota, 335);
        var handle = CreateFileW(@"\\.\pipe\" + name, 0xC0000000, FileShare.None, 0, FileMode.Open, 0x40000000, 0);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            server.Dispose();
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        server.WaitForConnection();
        // Unlike a USB handle, this stream has runtime completion callbacks.
        return (server, new FileStream(handle, FileAccess.ReadWrite, 1, isAsync: true));
    }

    // The two replies for a board with one 120-LED header and no initialization packet.
    private static (byte[] Firmware, byte[] Layout) Replies()
    {
        static byte[] Reply(byte response)
        {
            var report = new byte[AuraProtocol.Size];
            report[0] = 0xEC;
            report[1] = response;
            return report;
        }
        var firmware = Reply(0x02);
        "SIMULATION"u8.CopyTo(firmware.AsSpan(2));
        var layout = Reply(0x30);
        layout[6] = 1;
        layout[31] = 0;
        return (firmware, layout);
    }

    // Answers the two queries, then stays silent. The reads end with the caller's token.
    private static Task<byte[]> Answer(NamedPipeServerStream server, CancellationToken token) => Task.Run(async () =>
    {
        var (firmware, layout) = Replies();
        var query = new byte[AuraProtocol.Size * 2];
        await server.ReadExactlyAsync(query.AsMemory(0, AuraProtocol.Size), token);
        await server.WriteAsync(firmware, token);
        await server.ReadExactlyAsync(query.AsMemory(AuraProtocol.Size), token);
        await server.WriteAsync(layout, token);
        return query;
    });

    // Reads `bytes` from the output, but only after `hold` milliseconds. A frame that
    // delivers less ends here with the token instead of waiting for the suite's timeout.
    private static Task<byte[]> Drain(NamedPipeServerStream server, int hold, int bytes, CancellationToken token) =>
        Task.Run(async () =>
        {
            await Task.Delay(hold, token);
            var buffer = new byte[bytes];
            await server.ReadExactlyAsync(buffer, token);
            return buffer;
        });

    // The first `packets` reports of a color on the strip, the last one applying it.
    private static byte[] Reports(Rgb color, int packets)
    {
        var frame = new byte[packets * AuraProtocol.Size];
        for (int offset = 0, i = 0; offset < packets * 20; offset += 20, i++)
            AuraProtocol.Fill(frame.AsSpan(i * AuraProtocol.Size, AuraProtocol.Size), Strip, offset, color);
        return frame;
    }

    // A group that was cut off is not a device verdict. Over the real overlapped stream the
    // frame must still go out, report by report and in the same call, without a disconnect,
    // and the connection keeps that path afterwards.
    private static async Task CheckReplay(Action<bool, string> verify)
    {
        // Room for the mode packet and four of the five staged reports, and not one byte more.
        var (server, stream) = HeldPipe(325);
        using var close = server;
        using var closeStream = stream;
        using var timeout = new CancellationTokenSource(6000);
        var token = timeout.Token;
        var answer = Answer(server, token);
        using var output = await AuraOutput.HandshakeAsync(Board, "Test", stream, new Preferences { HeaderLeds = 120 }, token);
        var color = new Rgb(13, 96, 32);
        int groups = HidWriteWindow.Groups;
        // The receiver leaves the group pending past its budget, then drains the serial replay.
        var drained = Drain(server, 800, 11 * AuraProtocol.Size, token);
        await output.ApplyAsync(color, [], token);
        var (query, tail) = (await answer, await drained);
        bool ok = query[1] == 0x82 && query[65] == 0xEC && query[66] == 0xB0;
        // The mode packet and four staged reports, then the whole frame again report by report.
        ok &= tail.AsSpan(0, AuraProtocol.Size).SequenceEqual(AuraProtocol.DirectMode(Strip));
        ok &= tail.AsSpan(AuraProtocol.Size, 4 * AuraProtocol.Size).SequenceEqual(Reports(color, 4));
        ok &= tail.AsSpan(5 * AuraProtocol.Size).SequenceEqual(Reports(color, 6));
        verify(ok && HidWriteWindow.Groups == groups + 1, "a cut-off Aura group is replayed report by report in the same frame");
        var next = Drain(server, 0, 6 * AuraProtocol.Size, token);
        await output.ApplyAsync(new(250, 20, 90), [], token);
        // The same bytes could come from a second group. One submission in total proves the
        // connection stayed on the report-by-report path.
        verify((await next).AsSpan().SequenceEqual(Reports(new(250, 20, 90), 6)) && HidWriteWindow.Groups == groups + 1,
            "an Aura connection that replayed a cut-off group keeps sending report by report");
        // A receiver that asks for one report more than was sent must stop at its deadline.
        using var brief = new CancellationTokenSource(300);
        var watch = Stopwatch.StartNew();
        bool stopped = false;
        try { await Drain(server, 0, AuraProtocol.Size, brief.Token); }
        catch (OperationCanceledException) { stopped = true; }
        verify(stopped && watch.ElapsedMilliseconds < 2500, "a frame one report short stops the receiver at its deadline");
    }

    // A token cancelled inside a group hands the connection back at once. The blackout that
    // a route change or an exit queues behind that frame must still go out on the same
    // connection once the device drains, without a reconnect delay.
    private static async Task CheckBlackout(Action<bool, string> verify)
    {
        // Room for the mode packet and three of the five staged reports, and not one byte more.
        var (server, stream) = HeldPipe(260);
        using var close = server;
        using var closeStream = stream;
        using var timeout = new CancellationTokenSource(6000);
        var token = timeout.Token;
        var answer = Answer(server, token);
        using var output = await AuraOutput.HandshakeAsync(Board, "Test", stream, new Preferences { HeaderLeds = 120 }, token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancel.CancelAfter(85);
        var watch = Stopwatch.StartNew();
        bool canceled = false;
        int groups = HidWriteWindow.Groups;
        try { await output.ApplyAsync(new(13, 96, 32), [], cancel.Token); }
        catch (OperationCanceledException) { canceled = true; }
        var drained = Drain(server, 400, 11 * AuraProtocol.Size, token);
        await output.ApplyAsync(Rgb.Black, [], token);
        var bytes = await drained;
        await answer;
        // The mode packet and three staged reports of the cancelled frame, then the mode
        // packet, five staged reports and the applying report of the blackout.
        long elapsed = watch.ElapsedMilliseconds;
        bool exact = bytes.AsSpan(0, AuraProtocol.Size).SequenceEqual(AuraProtocol.DirectMode(Strip));
        exact &= bytes.AsSpan(AuraProtocol.Size, 3 * AuraProtocol.Size).SequenceEqual(Reports(new(13, 96, 32), 3));
        exact &= bytes.AsSpan(4 * AuraProtocol.Size, AuraProtocol.Size).SequenceEqual(AuraProtocol.DirectMode(Strip));
        exact &= bytes.AsSpan(5 * AuraProtocol.Size).SequenceEqual(Reports(Rgb.Black, 6));
        // A cancellation is not a verdict on grouping: the blackout is one more group.
        int sent = HidWriteWindow.Groups - groups;
        bool ok = canceled && elapsed < 600 && exact && sent == 2;
        const string title = "a blackout queued behind a cancelled Aura group goes out at once on the same connection";
        verify(ok, ok ? title : $"{title} (canceled={canceled}, elapsed={elapsed} ms, exact={exact}, groups={sent})");
    }

    // What one report of a scripted controller does.
    private enum Outcome { Complete, Short, TimedOut, Stuck, Refused }

    // A controller whose reports complete, stay pending or are refused on script. Its
    // windows keep the real events, so a check can complete the reports afterwards and
    // let Reclaim free the window.
    private sealed class Controller(Func<int, Outcome> script) : HidWriteWindow.ITransport
    {
        private readonly List<nint> _events = [];
        internal IReadOnlyList<nint> Events => _events;
        internal int Cancels { get; private set; }

        public bool Submit(SafeFileHandle file, nint buffer, uint size, ref NativeOverlapped io, out int error)
        {
            _events.Add(io.EventHandle);
            error = 87;
            return script(_events.Count - 1) != Outcome.Refused;
        }

        public bool Result(SafeFileHandle file, ref NativeOverlapped io, out uint bytes, uint milliseconds, out int error)
        {
            bytes = 0;
            error = 996;
            switch (script(_events.IndexOf(io.EventHandle)))
            {
                case Outcome.Complete: bytes = AuraProtocol.Size; return true;
                case Outcome.Short: bytes = AuraProtocol.Size - 1; return true;
                case Outcome.TimedOut: error = 258; return false;
                default: return false;
            }
        }

        public void Cancel(SafeFileHandle file, ref NativeOverlapped io) => Cancels++;
    }

    // A group whose reports could not all be drained leaves the connection to its reset.
    // Nothing of the frame is replayed, no applying report follows and the caller sees
    // the original failure instead of a completed color.
    private static async Task CheckUndrained(Action<bool, string> verify)
    {
        var (firmware, layout) = Replies();
        var scripts = new (Func<int, Outcome> Script, int Error, string Name)[]
        {
            (slot => slot switch { 0 => Outcome.Short, 1 => Outcome.Complete, _ => Outcome.Stuck },
                24, "short"),
            (slot => slot == 0 ? Outcome.TimedOut : Outcome.Stuck, 258, "pending"),
            (slot => slot == 0 ? Outcome.Stuck : Outcome.Refused, 87, "refused")
        };
        foreach (var (script, error, name) in scripts)
        {
            var area = Directory.CreateTempSubdirectory("luma-undrained-");
            Controller? controller = null;
            try
            {
                // An asynchronous file stream takes the two handshake writes and reads in
                // order, then records every managed write. No second thread is involved.
                string path = Path.Combine(area.FullName, "bus");
                var record = new byte[4 * AuraProtocol.Size];
                firmware.CopyTo(record, AuraProtocol.Size);
                layout.CopyTo(record, 3 * AuraProtocol.Size);
                await File.WriteAllBytesAsync(path, record);
                using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.Asynchronous);
                using var timeout = new CancellationTokenSource(6000);
                var scripted = controller = new(script);
                using var output = await AuraOutput.HandshakeAsync(Board, "Test", stream,
                    new Preferences { HeaderLeds = 120 }, timeout.Token, () => new HidWriteWindow(scripted, header: true));
                int groups = HidWriteWindow.Groups, failed = 0;
                try { await output.ApplyAsync(new(13, 96, 32), [], timeout.Token); }
                catch (IOException e) when (e.HResult == error) { failed = 1; }
                stream.Flush();
                // The mode packet alone is on record: no report of the frame and no applying
                // packet. The group was submitted once and its reports were cancelled.
                verify(failed == 1 && stream.Length == 5 * AuraProtocol.Size && HidWriteWindow.Groups == groups + 1 && controller.Cancels > 0,
                    $"an Aura group that could not be drained after a {name} report resets the connection without a replay");
            }
            finally
            {
                // The stuck reports complete only now, which lets Reclaim free the window.
                if (controller != null)
                    foreach (nint signal in controller.Events) SetEvent(signal & ~1);
                HidWriteWindow.Reclaim();
                area.Delete(true);
            }
        }
        // Three retired windows spend the whole Aura limit while their reports stay
        // pending. The LCD keeps its own. Completed reports give the room back.
        using var handle = File.OpenHandle(Path.Combine(Path.GetTempPath(), "luma-" + Guid.NewGuid().ToString("N")),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        var pending = new List<Controller>();
        for (int i = 0; i < 3; i++)
        {
            var controller = new Controller(slot => slot == 0 ? Outcome.TimedOut : Outcome.Stuck);
            pending.Add(controller);
            using var window = new HidWriteWindow(controller, header: true);
            int error = 0;
            try { window.StageHeader(handle, Strip, new(1, 2, 3), default); }
            catch (IOException e) { error = e.HResult; }
            verify(error == 258 && !window.Usable, "a group with a report that never completes retires its window");
        }
        verify(!HidWriteWindow.HasRoom(header: true) && HidWriteWindow.HasRoom(),
            "three retired Aura windows spend only the Aura limit");
        foreach (var controller in pending)
            foreach (nint signal in controller.Events) SetEvent(signal & ~1);
        HidWriteWindow.Reclaim();
        verify(HidWriteWindow.HasRoom(header: true), "completed reports free a retired Aura window");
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
    [DllImport("kernel32.dll")]
    private static extern bool SetEvent(nint handle);
}
