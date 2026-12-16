using System.Diagnostics;
using System.IO;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

internal static class ScreenBusChecks
{
    private sealed class SimulatedBus : IScreenBus
    {
        internal volatile bool Attached = true, Competing;
        internal int Opens, Active, Writes, MaxActive, OwnerThread;
        internal volatile bool WrongThread;
        internal volatile bool Black;

        public bool Present() => Attached;
        public bool Busy() => Competing;
        public IScreenPanel Connect(CancellationToken token)
        {
            if (!Attached || Competing) throw new IOException();
            Opens++;
            MaxActive = Math.Max(MaxActive, Interlocked.Increment(ref Active));
            return new Panel(this);
        }

        private sealed class Panel(SimulatedBus bus) : IScreenPanel
        {
            public byte Model => 51;
            public void Display(byte[] frame, CancellationToken cancellation)
            {
                int thread = Environment.CurrentManagedThreadId;
                int owner = Interlocked.CompareExchange(ref bus.OwnerThread, thread, 0);
                if (Thread.CurrentThread.IsThreadPoolThread || (owner != 0 && owner != thread))
                    bus.WrongThread = true;
                if (!bus.Attached) throw new IOException("Simulated unplug");
                if (frame.Length != TrccProtocol.FrameBytes || frame[4] != 2)
                    throw new InvalidDataException("Unexpected packet");
                bus.Black = frame.AsSpan(20).IndexOfAnyExcept((byte)0) == -1;
                Interlocked.Increment(ref bus.Writes);
            }
            public void Dispose() => Interlocked.Decrement(ref bus.Active);
        }
    }

    public static async Task Exercise()
    {
        var usb = new SimulatedBus();
        ScreenReport report = ScreenReport.Initial;
        ScreenReport Read() => Volatile.Read(ref report);
        await using var worker = new ScreenRuntime(r => Volatile.Write(ref report, r), usb);
        async Task Until(string what, Func<bool> ready, int budget = 3000)
        {
            long start = Stopwatch.GetTimestamp();
            while (!ready())
            {
                if (Stopwatch.GetElapsedTime(start).TotalMilliseconds > budget)
                    throw new Exception($"{what} timed out. {Read().Message}");
                await Task.Delay(15).ConfigureAwait(false);
            }
        }

        var options = new ScreenSettings { Enabled = true, Face = ScreenFace.Clock };
        var request = new ScreenRequest(options, "", false, true, true, false, 0, 0, 1);
        worker.Update(request);
        await Until("preview", () => Read().Preview is { PixelWidth: 320, PixelHeight: 240 });
        if (usb.Opens != 0 || usb.Writes != 0 || Read().Connected) throw new Exception("Preview used USB");

        request = request with { AllowOutput = true, Observe = false };
        worker.Update(request);
        await Until("live", () => Read().Connected && Read().Preview == null && usb.Writes >= 2);
        if (Read().Diagnostic is not { Area: LogArea.Display, State: LogState.Written })
            throw new Exception("Missing display transfer status");
        if (usb.Black || worker.Renders > 2) throw new Exception("Clock was redrawn unnecessarily");
        worker.Update(request with { LightsOn = false });
        await Until("follow black", () => usb.Black);
        worker.Update(request with { LightsOn = false, Options = options with { FollowPower = false } });
        await Until("independent", () => !usb.Black);
        usb.Competing = true;
        await Until("yield", () => usb.Active == 0 && Read().Message.Contains("TRCC"));
        if (Read().Diagnostic?.State != LogState.Trcc) throw new Exception("TRCC handover not recorded");
        int writes = usb.Writes;
        worker.Update(request);
        await Task.Delay(100).ConfigureAwait(false);
        if (writes != usb.Writes || usb.Active != 0) throw new Exception("Writing during a conflict");
        usb.Competing = false;
        await Until("automatic resume", () => Read().Connected && usb.Active == 1, 4000);
        usb.Attached = false;
        await Until("unplug", () => !Read().Connected && usb.Active == 0);
        if (Read().Diagnostic is not { Area: LogArea.ScreenWrite, State: LogState.Error })
            throw new Exception("A failed transfer was mistaken for a discovery failure");
        usb.Attached = true;
        await Until("automatic reconnect", () => Read().Connected && usb.Active == 1, 6500);

        worker.Update(request with { Options = options with { Enabled = false } });
        await Until("disable", () => !Read().Connected && usb.Active == 0);
        if (!usb.Black) throw new Exception("Disable failed to clear the screen");
        worker.Update(request);
        await Until("enable", () => Read().Connected && !usb.Black);
        // A valid timeline can contain a frame rejected during compositing,
        // after the reusable pixel surface was cleared. Returning to the previous
        // face must redraw it rather than send those partially modified pixels.
        var folder = Directory.CreateTempSubdirectory("LumaInvalidPlayback");
        try
        {
            using var image = new System.Drawing.Bitmap(481, 240);
            using var png = new MemoryStream();
            image.Save(png, System.Drawing.Imaging.ImageFormat.Png);
            var file = Path.Combine(folder.FullName, "screen.lmc");
            using (var writer = new BinaryWriter(File.Create(file)))
            {
                writer.Write("LUMALCD\u0001"u8);
                writer.Write(1);
                writer.Write(100);
                writer.Write(1);
                writer.Write(0);
                writer.Write((int)png.Length);
                writer.Write(png.ToArray());
            }
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
            int before = worker.Renders;
            worker.Update(request with { Folder = folder.FullName,
                Options = options with { Face = ScreenFace.Motion, ClipHash = hash } });
            await Until("invalid motion frame", () => !Read().Connected && Read().Message.Contains("过大"));
            if (Read().Diagnostic is not { Area: LogArea.ScreenMedia, State: LogState.CheckFailed })
                throw new Exception("Bad media was mistaken for a USB failure");
            worker.Update(request);
            await Until("redraw after failed motion", () => Read().Connected && !usb.Black && worker.Renders > before);
        }
        finally { folder.Delete(true); }
        await worker.CloseAsync(true);
        if (!usb.Black || usb.Active != 0 || usb.MaxActive != 1 || usb.Opens != 5)
            throw new Exception("Unexpected owner lifetime or final packet");
        if (usb.WrongThread || usb.OwnerThread == 0)
            throw new Exception("LCD writes moved across workers during a reconnect or shutdown");
    }

    // A controller wedged inside its driver must not hang the shutdown: the closing wait
    // is bounded and leaves the stuck worker to process teardown. No real USB involved.
    public static async Task WedgedExit()
    {
        using var gate = new ManualResetEventSlim(false);
        int entered = 0;
        var wedged = new WedgedBus(() => Interlocked.Increment(ref entered), gate);
        try
        {
            var closing = default(ScreenReport);
            await using var worker = new ScreenRuntime(r => Volatile.Write(ref closing, r), wedged);
            var options = new ScreenSettings { Enabled = true, Face = ScreenFace.Clock };
            worker.Update(new ScreenRequest(options, "", true, true, false, false, 0, 0, 1));
            var watch = Stopwatch.StartNew();
            while (Volatile.Read(ref entered) == 0)
            {
                if (watch.ElapsedMilliseconds > 3000) throw new Exception("The wedged panel never received a frame.");
                await Task.Delay(15).ConfigureAwait(false);
            }
            watch.Restart();
            // The outer bound turns a regression into a failure instead of a hung suite.
            await worker.CloseAsync(true).AsTask().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            if (watch.ElapsedMilliseconds > 8000)
                throw new Exception($"Closing waited {watch.ElapsedMilliseconds} ms on a wedged LCD transfer.");
        }
        finally
        {
            // Always let the deliberately wedged worker unwind so the pool thread returns.
            gate.Set();
        }
    }

    private sealed class WedgedBus(Action enter, ManualResetEventSlim gate) : IScreenBus
    {
        public bool Present() => true;
        public bool Busy() => false;
        public IScreenPanel Connect(CancellationToken token) => new Panel(enter, gate);

        private sealed class Panel(Action enter, ManualResetEventSlim gate) : IScreenPanel
        {
            public byte Model => 51;
            // Deliberately ignores the cancellation, like a driver stuck in kernel space.
            public void Display(byte[] frame, CancellationToken cancellation)
            {
                enter();
                gate.Wait();
            }
            public void Dispose() { }
        }
    }
}
