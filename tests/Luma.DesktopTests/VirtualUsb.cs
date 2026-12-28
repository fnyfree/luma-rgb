using System.Diagnostics;
using System.Runtime.InteropServices;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;
using Microsoft.Win32.SafeHandles;

namespace Luma.DesktopTests;

// Only the writer's private completion events are real. The file passed to
// the injected transport must be invalid. No device is enumerated or opened.
internal sealed class VirtualUsb(bool header, bool paced, bool reverse, int depth) : HidWriteWindow.ITransport, IDisposable
{
    private static readonly AuraZone Strip = new(0, 0, 120);
    private static readonly Rgb Color = new(92, 217, 244);
    private readonly int _reports = header ? 5 : TrccProtocol.FrameBytes / TrccProtocol.Block;
    private readonly int _size = header ? AuraProtocol.Size : TrccProtocol.Block + 1;
    private readonly EventWaitHandle?[] _slots = new EventWaitHandle[depth];
    private readonly AutoResetEvent _posted = new(false);
    private readonly byte[] _frame = new byte[TrccProtocol.FrameBytes];
    private readonly byte[] _data = new byte[TrccProtocol.Block + 1];
    private volatile bool _stop;
    private Thread? _endpoint;
    private int _group, _submitted, _settled, _pending;

    internal static void Run()
    {
        foreach (bool header in new[] { false, true })
        {
            int depth = header ? 5 : 32;
            new VirtualUsb(header, false, false, depth).Check(header ? 20000 : 1000);
            new VirtualUsb(header, true, false, depth).Check(header ? 50 : 5);
            new VirtualUsb(header, true, true, depth).Check(header ? 8 : 1);
            if (!header) new VirtualUsb(false, true, false, 16).Check(2);
        }
    }

    private void Check(int n)
    {
        using var dummy = new SafeFileHandle(IntPtr.Zero, false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var writer = new HidWriteWindow(this, header);
        using (this)
        {
            new Random(93).NextBytes(_frame);
            if (paced)
            {
                _endpoint = new Thread(CompleteGroups) { Name = "Virtual USB" };
                _endpoint.Start();
            }
            void Send()
            {
                if (header)
                {
                    if (writer.StageHeader(dummy, Strip, Color, timeout.Token) != 100)
                        throw new Exception("Unexpected simulated apply offset");
                }
                else writer.Send(dummy, _frame, timeout.Token, depth);
            }
            Send();
            _submitted = _settled = _pending = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            long t = Stopwatch.GetTimestamp();
            for (int i = 0; i < n; i++) Send();
            var elapsed = Stopwatch.GetElapsedTime(t);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            if (_submitted != _reports * n || _settled != _submitted || !writer.Usable)
                throw new Exception("Incomplete simulated USB transfer");
            string mode = !paced ? "immediate" : reverse ? "reverse" : "ordered";
            Console.WriteLine(FormattableString.Invariant(
                $"{(header ? "ARGB" : "LCD")}-{depth}-{mode} n={n} reports={_submitted} pending/frame={(double)_pending / n:F2} B/frame={(double)bytes / n:F2} ms/frame={elapsed.TotalMilliseconds / n:F4}"));
        }
    }

    private void CompleteGroups()
    {
        using var alarm = new FrameAlarm();
        while (true)
        {
            _posted.WaitOne();
            if (_stop) return;
            int count = _group;
            for (int i = 0; i < count; i++)
            {
                if (alarm.Start(TimeSpan.FromMilliseconds(.8))) alarm.WaitOne();
                else Thread.Sleep(1);
                if (_stop) return;
                _slots[reverse ? count - 1 - i : i]!.Set();
            }
        }
    }

    public bool Submit(SafeFileHandle file, nint buffer, uint size, ref NativeOverlapped io, out int error)
    {
        if (!file.IsInvalid || size != _size) throw new Exception("Invalid simulated transport");
        int at = _submitted++ % _reports;
        int slot = at % depth;
        if (!paced) { error = 0; return true; }

        Marshal.Copy(buffer, _data, 0, _size);
        if (header)
        {
            Span<byte> expected = stackalloc byte[AuraProtocol.Size];
            AuraProtocol.Fill(expected, Strip, at * 20, Color);
            if (!expected.SequenceEqual(_data.AsSpan(0, _size))) throw new Exception("ARGB packet mismatch");
        }
        else if (_data[0] != 0 || !_frame.AsSpan(at * TrccProtocol.Block, TrccProtocol.Block)
            .SequenceEqual(_data.AsSpan(1))) throw new Exception("LCD packet mismatch");

        var signal = _slots[slot] ??= new EventWaitHandle(false, EventResetMode.ManualReset)
            { SafeWaitHandle = new SafeWaitHandle(io.EventHandle & ~(nint)1, ownsHandle: false) };
        signal.Reset();
        io.OffsetLow = slot;
        if (slot == depth - 1 || at == _reports - 1)
        {
            _group = slot + 1;
            _posted.Set();
        }
        error = 997;
        return true;
    }

    public bool Result(SafeFileHandle file, ref NativeOverlapped io, out uint bytes, uint milliseconds, out int error)
    {
        if (paced && !_slots[io.OffsetLow]!.WaitOne((int)milliseconds))
        {
            _pending++;
            bytes = 0;
            error = 996;
            return false;
        }
        if (paced && io.OffsetLow != _settled % _reports % depth)
            throw new Exception("Writer confirmed reports out of order");
        _settled++;
        bytes = (uint)_size;
        error = 0;
        return true;
    }

    public void Cancel(SafeFileHandle file, ref NativeOverlapped io) { }

    public void Dispose()
    {
        _stop = true;
        _posted.Set();
        _endpoint?.Join();
        _posted.Dispose();
        foreach (var signal in _slots) signal?.Dispose();
    }
}
