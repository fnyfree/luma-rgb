using System.Collections.Concurrent;

namespace Luma.Tests;

internal static class Worker
{
    private sealed class FakeTime : TimeProvider
    {
        private long _seconds;
        internal int Reads;
        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Increment(ref Reads);
            return DateTimeOffset.UnixEpoch.AddSeconds(Interlocked.Read(ref _seconds));
        }
        public void Advance(int seconds) => Interlocked.Add(ref _seconds, seconds);
    }

    private sealed class Backend : IOutputFactory
    {
        internal volatile bool Busy, Fail, Block, WaitForConnection, AbortAsIoError, BatchTimeout, AbortAsInvalidData,
            FailDisposal, FailDisposalAsCom, FailDisposalAsTimeout, ReservedBoard;
        internal int Opens, Disposals, Conflicts;
        internal bool BoardCadence;
        internal int DuplicateChecks;
        internal bool Reusable;
        internal bool UnsupportedMemory;
        internal Action<CancellationToken>? OnToken;
        internal readonly ConcurrentQueue<Rgb> Colors = [];
        internal readonly ConcurrentQueue<HeaderPhase> Phases = [];
        internal readonly TaskCompletionSource Wait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentQueue<DeviceReport> Reports = [];
        internal readonly FakeTime Time = new();

        public string? Conflict(OutputKind kind)
        {
            Interlocked.Increment(ref Conflicts);
            return Busy ? "in use" : null;
        }
        public async Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken cancellation)
        {
            Interlocked.Increment(ref Opens);
            if (UnsupportedMemory)
                throw new OutputIOException(OutputProblem.MemoryUnsupported, "unrecognized firmware")
                {
                    Skipped = [SkippedLight.Known(new("ene-71", "ENE", "", 9, DeviceClass.Memory),
                        SkipCause.MemoryLayout)]
                };
            if (WaitForConnection)
            {
                Entered.TrySetResult();
                await Wait.Task.WaitAsync(cancellation);
            }
            return new Output(this);
        }

        private sealed class Output(Backend parent) : IHeaderOutput
        {
            public IReadOnlyList<LightDevice> Devices { get; } = parent.ReservedBoard ? [] :
                [new("a", "Test", "Mock", 2) { Cadence = parent.BoardCadence ? new(board: true) : null }];
            public bool NeedsWrite { get { Interlocked.Increment(ref parent.DuplicateChecks); return false; } }
            public IReadOnlyList<SkippedLight> Skipped { get; } = parent.ReservedBoard ?
                [SkippedLight.Known(new("b", "Board", "MSI", 0, DeviceClass.Motherboard), SkipCause.ReservedMsi)] : [];
            public string Description => "Mock";
            public bool ReuseWriteDeadline => parent.Reusable;
            public bool IsAvailable => true;
            public ValueTask ApplyAsync(Rgb color, string[] excluded, HeaderPhase phase, CancellationToken cancellation)
            {
                parent.Phases.Enqueue(phase);
                return ApplyAsync(color, excluded, cancellation);
            }
            public async ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
            {
                parent.OnToken?.Invoke(cancellation);
                if (parent.BatchTimeout) throw new OpenRgbOutput.BatchTimeout(new OperationCanceledException());
                if (parent.Fail) throw new IOException("connection unavailable");
                if (parent.Block)
                {
                    parent.Entered.TrySetResult();
                    try { await parent.Wait.Task.WaitAsync(cancellation); }
                    catch (OperationCanceledException) when (parent.AbortAsIoError)
                    {
                        throw new IOException("The I/O operation has been aborted.");
                    }
                    catch (OperationCanceledException) when (parent.AbortAsInvalidData)
                    {
                        throw new InvalidDataException("device layout changed during shutdown");
                    }
                }
                parent.Colors.Enqueue(excluded.Contains("a") ? Rgb.Black : color);
            }

            public void Dispose()
            {
                Interlocked.Increment(ref parent.Disposals);
                // A cancelled worker disposes its backend from the pump's finally clause, so
                // these surface through DisconnectAsync on the router's teardown path.
                if (parent.FailDisposal) throw new InvalidDataException("teardown lost the layout");
                if (parent.FailDisposalAsCom) throw new System.Runtime.InteropServices.COMException("native teardown failed");
                if (parent.FailDisposalAsTimeout) throw new TimeoutException("native teardown timed out");
            }
        }
    }

    private static async Task Until(Func<bool> check)
    {
        using var timeout = new CancellationTokenSource(3000);
        while (!check()) await Task.Delay(5, timeout.Token);
    }

    private sealed class Routes : IOutputFactory, IOutputPlanner
    {
        internal readonly Backend Board = new(), Gpu = new();
        internal readonly ConcurrentQueue<DeviceReport> Reports = [];
        internal volatile bool Signal, SkipBoard;
        internal Action? Scanning;
        internal int Scans;
        private Backend Select(OutputKind kind) => kind == OutputKind.Colorful ? Gpu : Board;
        public string? Conflict(OutputKind kind) => Select(kind).Conflict(kind);
        public Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken token) =>
            Select(settings.Output).ConnectAsync(settings, token);
        public OutputPlan Plan(Preferences settings, bool refresh)
        {
            Interlocked.Increment(ref Scans);
            Scanning?.Invoke();
            return Signal ? OutputPlan.Paused("SignalRGB") :
                SkipBoard ? new([OutputKind.Colorful]) : new([OutputKind.Aura, OutputKind.Colorful]);
        }
    }

    private sealed class FilteredRoutes : IOutputFactory, IOutputPlanner
    {
        internal readonly Backend Lamp = new(), Receiver = new();
        internal volatile bool Native;
        public string? Conflict(OutputKind kind) => null;
        public OutputPlan Plan(Preferences settings, bool refresh) => Native ?
            new([OutputKind.Windows, OutputKind.SteelSeries]) : new([OutputKind.Windows]);
        internal bool Overlap;
        public Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken token)
        {
            bool radio = settings.Output == OutputKind.SteelSeries;
            if (radio && Lamp.Disposals == 0 || !radio && Lamp.Opens == 2 && Receiver.Disposals == 0)
                Overlap = true;
            return (radio ? Receiver : Lamp).ConnectAsync(settings, token);
        }
    }

    public static void Register(Action<string, Func<Task>> test)
    {
        var settings = new Preferences();
        test("Recognized incompatible ENE layouts are reported once and retried only on explicit reconnect", async () =>
        {
            var transport = new Backend { UnsupportedMemory = true };
            var target = settings with { Output = OutputKind.Ene };
            await using var worker = new OutputWorker(transport, transport.Reports.Enqueue, transport.Time);
            worker.Send(target, Rgb.Black);
            await Until(() => transport.Reports.Any(r => r.Fault is
                { Problem: OutputProblem.MemoryUnsupported, RetrySeconds: 0 } &&
                r.Skipped.Single().Cause == SkipCause.MemoryLayout));
            transport.Time.Advance(600);
            int reads = transport.Time.Reads;
            worker.Send(target, Rgb.White);
            await Until(() => transport.Time.Reads > reads);
            transport.UnsupportedMemory = false;
            worker.Send(target, Rgb.Black, refresh: true);
            await Until(() => transport.Colors.Count == 1);
            True(transport.Opens == 2 && transport.Colors.Single() == Rgb.Black);
        });
        test("Slow ENE first-frame verification can finish beyond the normal write timeout and still end dark", async () =>
        {
            var memory = new Backend { Block = true, Reusable = true };
            var target = settings with { Output = OutputKind.Ene };
            await using var worker = new OutputWorker(memory, memory.Reports.Enqueue, memory.Time);
            worker.Send(target, Rgb.Black);
            await memory.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(2150);
            memory.Wait.TrySetResult();
            await Until(() => memory.Reports.Any(r => r.State == ConnectionState.Ready));
            var activity = memory.Reports.Last(r => r.State == ConnectionState.Ready).Activity!;
            True(activity.ConnectTime != null && activity.FirstWriteTime?.TotalSeconds >= 2 &&
                activity.Failures == 0 && memory.Colors.Single() == Rgb.Black);
        });
        test("Write deadlines are isolated by default and reused only inside opted-in live connections", async () =>
        {
            foreach (bool reuse in new[] { false, true })
            {
                var tokens = new ConcurrentQueue<CancellationToken>();
                var transport = new Backend { Reusable = reuse, OnToken = tokens.Enqueue };
                var target = settings with { Output = OutputKind.Ene };
                await using var worker = new OutputWorker(transport, transport.Reports.Enqueue, transport.Time);
                worker.Send(target, Rgb.Black);
                await Until(() => transport.Colors.Count == 1);
                worker.Send(target, Rgb.White);
                await Until(() => transport.Colors.Count == 2);
                worker.Send(target, Rgb.Black, refresh: true);
                await Until(() => transport.Colors.Count == 3);
                var writes = tokens.ToArray();
                Equal(reuse, writes[0] == writes[1]);
                True(writes[2] != writes[1] && writes.All(t => t.CanBeCanceled));
            }
        });
        test("LampArray leases are released before adopting or returning a direct USB receiver", async () =>
        {
            var routes = new FilteredRoutes();
            var time = new FakeTime();
            await using var router = new OutputRouter(routes, _ => { }, time);
            router.Send(settings, Rgb.Black);
            await Until(() => routes.Lamp.Colors.Count == 1);
            routes.Native = true;
            time.Advance(4);
            router.Send(settings, Rgb.White);
            await Until(() => routes.Lamp.Colors.Count == 2 && routes.Receiver.Colors.Count == 1);
            routes.Native = false;
            time.Advance(4);
            router.Send(settings, Rgb.Black);
            await Until(() => routes.Lamp.Colors.Count == 3);
            True(!routes.Overlap && routes.Lamp.Opens == 3 && routes.Lamp.Disposals == 2 &&
                routes.Receiver.Disposals == 1);
        });
        test("An intentionally reserved MSI-only connection stays idle without polling the board, flashing or retrying", async () =>
        {
            var b = new Backend { ReservedBoard = true };
            var reserved = settings with { Output = OutputKind.OpenRgb, PreserveMsiBoard = true };
            await using (var worker = new OutputWorker(b, b.Reports.Enqueue, b.Time))
            {
                worker.Send(reserved, Rgb.Black);
                await Until(() => b.Reports.Any(r => r is { State: ConnectionState.Paused, Fault: null } &&
                    r.Skipped.Single().Cause == SkipCause.ReservedMsi));
                b.Time.Advance(30);
                worker.Send(reserved, new(1, 3, 5), animation: Effect.Breathe);
                await Until(() => b.Conflicts == 2);
                worker.Send(reserved, Rgb.Black);
            }
            Equal(1, b.Opens);
            Equal(1, b.Disposals);
            True(b.Colors.IsEmpty && b.Reports.All(r => r.Fault == null));
        });
        test("Repeated board windows still honor fast colors, periodic checks, edits, diagnostics and final off", async () =>
        {
            var routes = new Routes();
            var board = routes.Board;
            board.BoardCadence = true;
            var time = new FakeTime();
            var target = new Rgb(51, 82, 60);
            var sample = new AnimationSample(Effect.Breathe, target);
            var regular = settings with { Output = OutputKind.Auto };
            await using (var router = new OutputRouter(routes, routes.Reports.Enqueue, time))
            {
                router.Send(regular, Rgb.White);
                await Until(() => routes.Reports.Any(r => r.Devices.Count == 2));
                for (byte g = 1; g <= 8; g++)
                {
                    router.Send(regular, new(5, g, 12), animation: sample);
                    await Until(() => routes.Gpu.Colors.Count == g + 1 && board.Colors.Count >= 2);
                }
                Equal(target, board.Colors.Last());
                Equal(0, board.DuplicateChecks);
                time.Advance(1);
                router.Send(regular, new(5, 9, 12), animation: sample);
                await Until(() => board.DuplicateChecks == 1);
                router.Send(regular, Rgb.Black, animation: sample);
                await Until(() => board.Colors.Last() == Rgb.Black);
                router.Send(regular, new(5, 10, 12), animation: sample);
                await Until(() => board.Colors.Last() == target);
                router.Send(regular with { Excluded = ["a"] }, new(5, 11, 12), animation: sample);
                await Until(() => board.Colors.Last() == Rgb.Black);
                router.Send(regular, target, phase: HeaderPhase.Colors);
                await Until(() => board.Phases.Last() == HeaderPhase.Colors);
                router.Send(regular, new(5, 12, 12), animation: sample);
                await Until(() => board.Phases.Last() == HeaderPhase.None);
                router.Send(regular, Rgb.Black);
            }
            Equal(Rgb.Black, board.Colors.Last());
            Equal(Rgb.Black, routes.Gpu.Colors.Last());
            Equal(1, board.Opens);
        });
        test("A stable animated route observes timed conflict checks, refresh, pause, preview and the last blackout", async () =>
        {
            var routes = new Routes { SkipBoard = true };
            var time = new FakeTime();
            var router = new OutputRouter(routes, routes.Reports.Enqueue, time);
            try
            {
                router.Send(settings, Rgb.White);
                await Until(() => routes.Gpu.Colors.Count == 1);
                for (byte i = 1; i <= 12; i++)
                {
                    router.Send(settings, new Rgb(i, 0, 12), animation: Effect.Breathe);
                    await Until(() => routes.Gpu.Colors.Count == i + 1);
                }
                Equal(1, routes.Scans);
                Equal(1, routes.Gpu.Opens);
                var previous = routes.Gpu.Colors.Count;
                routes.Signal = true;
                time.Advance(3);
                router.Send(settings, Rgb.White, animation: Effect.Breathe);
                await Until(() => routes.Gpu.Disposals == 1);
                Equal(previous, routes.Gpu.Colors.Count);
                routes.Signal = false;
                time.Advance(1);
                router.Send(settings, Rgb.White, animation: Effect.Breathe);
                await Until(() => routes.Gpu.Colors.Count == previous + 1);
                using (await router.PauseAsync("pause", default))
                {
                    router.Send(settings, new Rgb(15, 22, 33), animation: Effect.Breathe);
                    Equal(previous + 1, routes.Gpu.Colors.Count);
                }
                await Until(() => routes.Gpu.Colors.Count == previous + 2);
                Equal(new Rgb(15, 22, 33), routes.Gpu.Colors.Last());
                router.Send(settings, Rgb.White, refresh: true);
                await Until(() => routes.Gpu.Opens == 4 && routes.Gpu.Colors.Count == previous + 3);
                var preview = settings with { Output = OutputKind.Preview };
                router.Send(preview, Rgb.Black);
                router.Send(preview, Rgb.White, animation: Effect.Breathe);
                await Until(() => routes.Gpu.Disposals == 4);
                Equal(previous + 3, routes.Gpu.Colors.Count);
                router.Send(settings, Rgb.White);
                await Until(() => routes.Gpu.Colors.Count == previous + 4);
                for (int i = 0; i < 5000; i++) router.Send(settings, new Rgb((byte)i, 123, 76), animation: Effect.Breathe);
                router.Send(settings, Rgb.Black);
            }
            finally { await router.DisposeAsync(); }
            Equal(0, routes.Board.Opens);
            Equal(Rgb.Black, routes.Gpu.Colors.Last());
        });
        test("A stable group fans out until the route changes and never reuses a retired writer", async () =>
        {
            var routes = new Routes();
            var time = new FakeTime();
            var router = new OutputRouter(routes, routes.Reports.Enqueue, time);
            try
            {
                router.Send(settings, Rgb.Black);
                await Until(() => routes.Board.Colors.Count == 1 && routes.Gpu.Colors.Count == 1);
                for (byte i = 1; i <= 8; i++)
                {
                    router.Send(settings, new Rgb(0, 0, i), animation: Effect.Breathe);
                    await Until(() => routes.Gpu.Colors.Count == i + 1 && routes.Board.Colors.Count == i + 1);
                }
                Equal(1, routes.Scans);
                routes.SkipBoard = true;
                time.Advance(3);
                router.Send(settings, Rgb.White, animation: Effect.Breathe);
                await Until(() => routes.Board.Disposals == 1 && routes.Gpu.Colors.Count == 10);
                Equal(9, routes.Board.Colors.Count);
                routes.SkipBoard = false;
                time.Advance(3);
                router.Send(settings, new Rgb(10, 20, 30), animation: Effect.Breathe);
                await Until(() => routes.Board.Colors.Count == 10 && routes.Gpu.Colors.Count == 11);
                Equal(2, routes.Board.Opens);
                Equal(1, routes.Gpu.Opens);
                using (await router.PauseAsync("switch", default))
                {
                    router.Send(settings, new Rgb(1, 2, 3), animation: Effect.Breathe);
                    Equal(2, routes.Board.Disposals);
                    Equal(1, routes.Gpu.Disposals);
                }
                await Until(() => routes.Board.Colors.Count == 11 && routes.Gpu.Colors.Count == 12);
                for (int n = 0; n < 2500; n++) router.Send(settings, new Rgb(1, 2, (byte)n), animation: Effect.Fade);
                router.Send(settings, Rgb.Black);
            }
            finally { await router.DisposeAsync(); }
            Equal(Rgb.Black, routes.Gpu.Colors.Last());
            Equal(Rgb.Black, routes.Board.Colors.Last());
        });
        test("Direct ARGB receives diagnostic phases while the independent GPU keeps its color", async () =>
        {
            var routes = new Routes();
            await using var router = new OutputRouter(routes, routes.Reports.Enqueue, new FakeTime());
            router.Send(settings, Rgb.White);
            await Until(() => routes.Board.Colors.Count == 1 && routes.Gpu.Colors.Count == 1);
            int writes = 1;
            foreach (var phase in new[] { HeaderPhase.Colors, HeaderPhase.Dark, HeaderPhase.None, HeaderPhase.Colors })
            {
                router.Send(settings, Rgb.White, phase: phase);
                writes++;
                await Until(() => routes.Board.Colors.Count == writes);
                Equal(phase, routes.Board.Phases.Last());
            }
            Equal(1, routes.Gpu.Colors.Count);
            Equal(HeaderPhase.None, routes.Gpu.Phases.Single());
            Equal(1, routes.Board.Opens);
            using (await router.PauseAsync("切换设备", default)) { }
            await Until(() => routes.Board.Colors.Count == writes + 1);
            Equal(HeaderPhase.None, routes.Board.Phases.Last());
        });
        test("An SDK-only route forwards both fan test phases and restores a static scene", async () =>
        {
            var sdk = new Backend();
            await using var router = new OutputRouter(sdk, sdk.Reports.Enqueue, new FakeTime());
            var current = settings with { Output = OutputKind.OpenRgb };
            int frames = 0;
            foreach (var phase in new[] { HeaderPhase.None, HeaderPhase.Colors, HeaderPhase.Dark, HeaderPhase.None })
            {
                router.Send(current, Rgb.White, phase: phase);
                frames++;
                await Until(() => sdk.Colors.Count == frames);
                Equal(phase, sdk.Phases.Last());
            }
            Equal(1, sdk.Opens);
            True(sdk.Colors.All(c => c == Rgb.White));
        });
        test("Engine startup waits for both transports to drain and replays only the latest intent", async () =>
        {
            var routes = new Routes();
            await using var router = new OutputRouter(routes, routes.Reports.Enqueue, new FakeTime());
            router.Send(settings, Rgb.White);
            await Until(() => routes.Board.Colors.Count == 1 && routes.Gpu.Colors.Count == 1);
            using (await router.PauseAsync("切换设备", default))
            {
                Equal(1, routes.Board.Disposals);
                Equal(1, routes.Gpu.Disposals);
                await ThrowsAsync<InvalidOperationException>(() => router.PauseAsync("重复", default));
                for (int i = 0; i < 100; i++) router.Send(settings, new Rgb((byte)i, 99, 18));
                router.Send(settings, Rgb.Black);
                await Task.Delay(20);
                Equal(1, routes.Board.Opens);
                Equal(1, routes.Gpu.Opens);
            }
            await Until(() => routes.Gpu.Colors.Count == 2 && routes.Board.Colors.Count == 2);
            Equal(Rgb.Black, routes.Board.Colors.Last());
            Equal(Rgb.Black, routes.Gpu.Colors.Last());
        });
        test("A cancelled pause and a pause before the first frame do not strand the router", async () =>
        {
            var routes = new Routes();
            await using var router = new OutputRouter(routes, routes.Reports.Enqueue);
            await ThrowsAsync<OperationCanceledException>(() => router.PauseAsync("取消", new CancellationToken(true)));
            using (await router.PauseAsync("切换设备", default))
            {
                router.Send(settings, Rgb.White);
                await Task.Delay(20);
                Equal(0, routes.Gpu.Opens);
            }
            await Until(() => routes.Gpu.Colors.Count == 1);
        });
        test("An animation changing during discovery reuses the scan and only sends the latest color", async () =>
        {
            var routes = new Routes();
            await using var router = new OutputRouter(routes, routes.Reports.Enqueue, new FakeTime());
            routes.Scanning = () =>
            {
                routes.Scanning = null;
                router.Send(settings, Rgb.Black);
            };
            router.Send(settings, Rgb.White, true);
            await Until(() => routes.Board.Colors.Count > 0 && routes.Gpu.Colors.Count > 0);
            Equal(1, routes.Scans);
            Equal(Rgb.Black, routes.Board.Colors.Single());
            Equal(Rgb.Black, routes.Gpu.Colors.Single());
        });
        test("A handshake finishing while the router checks a new blackout never flashes white", async () =>
        {
            var routes = new Routes();
            routes.Board.WaitForConnection = true;
            var time = new FakeTime();
            await using var router = new OutputRouter(routes, routes.Reports.Enqueue, time);
            router.Send(settings, Rgb.White);
            await Until(() => routes.Board.Entered.Task.IsCompleted);
            var scanning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            routes.Scanning = () =>
            {
                scanning.TrySetResult();
                if (!release.Wait(2500)) throw new TimeoutException();
            };
            time.Advance(3);
            router.Send(settings, Rgb.Black);
            try
            {
                await scanning.Task.WaitAsync(TimeSpan.FromSeconds(2));
                routes.Board.Wait.SetResult();
                await Task.Delay(40);
            }
            finally { release.Set(); }
            await Until(() => routes.Board.Colors.Contains(Rgb.Black));
            Equal(Rgb.Black, routes.Board.Colors.Single());
        });
        test("SignalRGB exit replays an unchanged scene to all available outputs", async () =>
        {
            var routes = new Routes();
            var time = new FakeTime();
            await using var router = new OutputRouter(routes, routes.Reports.Enqueue, time);
            router.Send(settings, Rgb.White);
            await Until(() => routes.Reports.Any(r => r.Devices.Count == 2));
            routes.Signal = true;
            time.Advance(3);
            router.Send(settings, Rgb.White);
            await Until(() => routes.Board.Disposals == 1 && routes.Gpu.Disposals == 1);
            Equal(ConnectionState.Paused, routes.Reports.Last().State);
            routes.Signal = false;
            time.Advance(1);
            router.Send(settings, Rgb.White);
            await Until(() => routes.Board.Colors.Count == 2 && routes.Gpu.Colors.Count == 2);
            True(routes.Gpu.Colors.All(x => x == Rgb.White));
            Equal(2, routes.Board.Opens);
        });
        test("Only the failed output retries while the remaining lights stay live", async () =>
        {
            var routes = new Routes();
            routes.Gpu.Fail = true;
            var time = new FakeTime();
            await using var router = new OutputRouter(routes, routes.Reports.Enqueue, time);
            router.Send(settings, Rgb.White);
            await Until(() => routes.Reports.Any(r => r.State == ConnectionState.Ready && r.Devices.Count == 1 &&
                r.Sources.Any(s => s.Kind == OutputKind.Colorful && s.State == ConnectionState.Unavailable)));
            var partial = routes.Reports.Last();
            True(partial.Sources.Single(s => s.Kind == OutputKind.Colorful) is
                { Devices: 0, Activity: { Writes: 0, Failures: 1 },
                    Fault: { Stage: OutputStage.Write, Problem: OutputProblem.Io, RetrySeconds: 8 } });
            True(partial.Sources.Single(s => s.Kind == OutputKind.Aura) is { Devices: 1, Fault: null });
            router.Send(settings, Rgb.Black);
            await Until(() => routes.Board.Colors.Count == 2);
            Equal(Rgb.Black, routes.Board.Colors.Last());
            routes.Gpu.Fail = false;
            time.Advance(9);
            router.Send(settings, Rgb.Black);
            await Until(() => routes.Reports.Any(r => r.Devices.Count == 2));
            True(routes.Reports.Last().Sources.All(s => s is { Fault: null, Devices: 1 }));
            True(routes.Reports.Last().Sources.Single(s => s.Kind == OutputKind.Colorful).Activity is { Writes: 1, Failures: 1 });
            Equal(1, routes.Board.Opens);
            Equal(Rgb.Black, routes.Gpu.Colors.Single());
        });
        test("Route change cancels a stalled handshake without a stale color or disconnecting its peer", async () =>
        {
            var routes = new Routes();
            routes.Board.WaitForConnection = true;
            var time = new FakeTime();
            await using var router = new OutputRouter(routes, routes.Reports.Enqueue, time);
            router.Send(settings, Rgb.White);
            await Until(() => routes.Board.Entered.Task.IsCompleted && routes.Gpu.Colors.Count == 1);
            routes.SkipBoard = true;
            time.Advance(3);
            router.Send(settings, Rgb.Black);
            await Until(() => routes.Gpu.Colors.Count == 2);
            Equal(0, routes.Board.Colors.Count);
            Equal(1, routes.Gpu.Opens);
            Equal(Rgb.Black, routes.Gpu.Colors.Last());
        });
        test("Removing several outputs at once tears every one down and the route continues", async () =>
        {
            var routes = new Routes();
            routes.Board.Block = true;
            var time = new FakeTime();
            await using var router = new OutputRouter(routes, routes.Reports.Enqueue, time);
            router.Send(settings, Rgb.White);
            await routes.Board.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Until(() => routes.Gpu.Colors.Count == 1);
            router.Send(settings with { Output = OutputKind.Preview }, Rgb.Black);
            await Until(() => routes.Board.Disposals == 1 && routes.Gpu.Disposals == 1);
            routes.Board.Wait.SetResult();
            routes.SkipBoard = false;
            time.Advance(3);
            var fresh = new Rgb(30, 200, 90);
            router.Send(settings, fresh);
            // The board's blocked first frame was cancelled by the teardown, so only the
            // fresh frame reaches it after the whole route was rebuilt.
            await Until(() => routes.Board.Colors.Count == 1 && routes.Gpu.Colors.Count == 2);
            Equal(fresh, routes.Board.Colors.Last());
            Equal(fresh, routes.Gpu.Colors.Last());
        });
        test("Refreshing a live route survives a driver error while releasing its old connection", async () =>
        {
            var b = new Backend { FailDisposalAsCom = true };
            await using var worker = new OutputWorker(b, b.Reports.Enqueue, b.Time);
            worker.Send(settings, Rgb.White);
            await Until(() => b.Colors.Count == 1);
            worker.Send(settings, Rgb.Black, refresh: true);
            await Until(() => b.Colors.Count == 2);
            Equal(2, b.Opens);
            Equal(1, b.Disposals);
            Equal(Rgb.Black, b.Colors.Last());
            b.FailDisposalAsCom = false;
        });
        test("A failed write followed by a failed release still reports the write and retries", async () =>
        {
            var b = new Backend { Fail = true, FailDisposalAsTimeout = true };
            await using var worker = new OutputWorker(b, b.Reports.Enqueue, b.Time);
            worker.Send(settings, Rgb.White);
            await Until(() => b.Reports.Any(r => r.State == ConnectionState.Unavailable));
            Equal("connection unavailable", b.Reports.Last().Message);
            Equal(1, b.Disposals);
            b.Fail = b.FailDisposalAsTimeout = false;
            b.Time.Advance(8);
            worker.Send(settings, Rgb.Black);
            await Until(() => b.Colors.Count == 1);
            Equal(Rgb.Black, b.Colors.Single());
            Equal(2, b.Opens);
        });
        test("A teardown timeout on one route never stops the remaining lights", async () =>
        {
            var routes = new Routes();
            routes.Board.FailDisposalAsTimeout = true;
            var time = new FakeTime();
            await using var router = new OutputRouter(routes, routes.Reports.Enqueue, time);
            router.Send(settings, Rgb.White);
            await Until(() => routes.Board.Colors.Count == 1 && routes.Gpu.Colors.Count == 1);
            routes.SkipBoard = true;
            time.Advance(3);
            router.Send(settings, Rgb.Black);
            await Until(() => routes.Gpu.Colors.Count == 2);
            Equal(Rgb.Black, routes.Gpu.Colors.Last());
            True(routes.Board.Disposals >= 1);
            routes.SkipBoard = false;
            routes.Board.FailDisposalAsTimeout = false;
            time.Advance(5);
            var fresh = new Rgb(30, 90, 200);
            router.Send(settings, fresh);
            await Until(() => routes.Board.Colors.Count == 2 && routes.Gpu.Colors.Count == 3);
            Equal(fresh, routes.Board.Colors.Last());
            Equal(fresh, routes.Gpu.Colors.Last());
        });
        test("Preview releases all active outputs and shutdown drains the last blackout", async () =>
        {
            var routes = new Routes();
            var router = new OutputRouter(routes, routes.Reports.Enqueue);
            router.Send(settings, Rgb.White);
            await Until(() => routes.Reports.Any(r => r.Devices.Count == 2));
            router.Send(settings with { Output = OutputKind.Preview }, Rgb.White);
            await Until(() => routes.Gpu.Disposals == 1 && routes.Board.Disposals == 1);
            Equal(ConnectionState.Preview, routes.Reports.Last().State);
            router.Send(settings, Rgb.White);
            await Until(() => routes.Board.Colors.Count == 2 && routes.Gpu.Colors.Count == 2);
            router.Send(settings, Rgb.Black);
            await router.DisposeAsync();
            Equal(Rgb.Black, routes.Gpu.Colors.Last());
            Equal(Rgb.Black, routes.Board.Colors.Last());
        });
        test("Shutdown bounds hung IO and tolerates native cancellation errors", async () =>
        {
            var b = new Backend { Block = true, AbortAsIoError = true };
            var worker = new OutputWorker(b, b.Reports.Enqueue, b.Time);
            worker.Send(settings, Rgb.White);
            await b.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await worker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Equal(1, b.Disposals);
            Equal(0, b.Colors.Count);
        });
        test("A layout notice thrown during cancellation shuts the worker down without faulting the pump", async () =>
        {
            var b = new Backend { Block = true, AbortAsInvalidData = true };
            var worker = new OutputWorker(b, b.Reports.Enqueue, b.Time);
            worker.Send(settings, Rgb.White);
            await b.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await worker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Equal(1, b.Disposals);
            Equal(0, b.Colors.Count);
        });
        test("A transport failing its teardown neither strands the route nor the other lights", async () =>
        {
            var routes = new Routes();
            routes.Board.FailDisposal = true;
            var time = new FakeTime();
            await using var router = new OutputRouter(routes, routes.Reports.Enqueue, time);
            router.Send(settings, Rgb.White);
            await Until(() => routes.Board.Colors.Count == 1 && routes.Gpu.Colors.Count == 1);
            routes.SkipBoard = true;
            time.Advance(3);
            router.Send(settings, Rgb.Black);
            await Until(() => routes.Gpu.Colors.Count == 2);
            Equal(Rgb.Black, routes.Gpu.Colors.Last());
            True(routes.Board.Disposals >= 1);
            routes.SkipBoard = false;
            routes.Board.FailDisposal = false;
            time.Advance(5);
            router.Send(settings, new Rgb(30, 90, 200));
            await Until(() => routes.Board.Colors.Count == 2);
            Equal(new Rgb(30, 90, 200), routes.Board.Colors.Last());
        });
        test("Shutdown isolates a backend whose native teardown throws beyond IOException", async () =>
        {
            var routes = new Routes();
            routes.Gpu.FailDisposalAsCom = true;
            var router = new OutputRouter(routes, routes.Reports.Enqueue, new FakeTime());
            router.Send(settings, Rgb.White);
            await Until(() => routes.Gpu.Colors.Count == 1 && routes.Board.Colors.Count == 1);
            await router.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            True(routes.Gpu.Disposals >= 1 && routes.Board.Disposals >= 1);
        });
        test("Switching to preview during connection never lights the old device", async () =>
        {
            var b = new Backend { WaitForConnection = true };
            await using (var worker = new OutputWorker(b, b.Reports.Enqueue, b.Time))
            {
                worker.Send(settings, Rgb.White);
                await b.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                worker.Send(settings with { Output = OutputKind.Preview }, Rgb.Black);
                b.Wait.SetResult();
            }
            Equal(0, b.Colors.Count);
            Equal(1, b.Disposals);
        });
        test("Blackout supersedes stale color while a slow device connects", async () =>
        {
            var b = new Backend { WaitForConnection = true };
            await using (var worker = new OutputWorker(b, b.Reports.Enqueue, b.Time))
            {
                worker.Send(settings, Rgb.White);
                await b.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                worker.Send(settings, Rgb.Black);
                b.Wait.SetResult();
            }
            Equal(Rgb.Black, b.Colors.Single());
            True(b.Reports.Any(s => s.State == ConnectionState.Ready));
        });
        test("Preview makes no connection, even with refresh", async () =>
        {
            var b = new Backend();
            await using (var worker = new OutputWorker(b, b.Reports.Enqueue, b.Time))
            {
                worker.Send(settings with { Output = OutputKind.Preview }, Rgb.White, true);
                await Until(() => b.Reports.Any(s => s.State == ConnectionState.Preview));
            }
            Equal(0, b.Opens);
            Equal(0, b.Colors.Count);
        });
        test("Constant scene deduplicates writes, refresh sends the same color", async () =>
        {
            var b = new Backend();
            await using (var worker = new OutputWorker(b, b.Reports.Enqueue, b.Time))
            {
                worker.Send(settings, Rgb.White);
                await Until(() => b.Colors.Count == 1);
                for (int i = 0; i < 250; i++) worker.Send(settings, Rgb.White);
                worker.Send(settings, Rgb.White, true);
                await Until(() => b.Colors.Count == 2);
                worker.Send(settings with { Excluded = ["a"] }, Rgb.White);
            }
            True(b.Colors.SequenceEqual(new[] { Rgb.White, Rgb.White, Rgb.Black }));
            Equal(2, b.Opens);
            Equal(2, b.Disposals);
        });
        test("Busy protection, recovery and loss of access while running", async () =>
        {
            var b = new Backend { Busy = true };
            await using var worker = new OutputWorker(b, b.Reports.Enqueue, b.Time);
            worker.Send(settings, Rgb.White);
            await Until(() => b.Reports.Any(s => s.State == ConnectionState.Paused));
            True(b.Reports.Last().Fault is { Stage: OutputStage.Conflict, Problem: OutputProblem.Busy, RetrySeconds: 2 });
            Equal(0, b.Opens);
            b.Busy = false;
            b.Time.Advance(9);
            worker.Send(settings, Rgb.White);
            await Until(() => b.Reports.Any(s => s.State == ConnectionState.Ready));
            Equal(1, b.Colors.Count);
            b.Busy = true;
            b.Time.Advance(5);
            worker.Send(settings, Rgb.Black);
            await Until(() => b.Disposals == 1);
            Equal(1, b.Colors.Count);
        });
        test("An interrupted SDK batch gets one early reconnect with only the latest color", async () =>
        {
            var b = new Backend();
            var scene = settings with { Output = OutputKind.OpenRgb };
            await using (var worker = new OutputWorker(b, b.Reports.Enqueue, b.Time))
            {
                worker.Send(scene, Rgb.White);
                await Until(() => b.Reports.Any(r => r.State == ConnectionState.Ready));
                b.BatchTimeout = true;
                worker.Send(scene, new Rgb(25, 50, 75));
                await Until(() => b.Reports.Any(r => r.State == ConnectionState.Unavailable));
                True(b.Reports.Last().Fault is { Stage: OutputStage.Write, Problem: OutputProblem.BatchTimeout, RetrySeconds: 1 });
                b.Time.Advance(1);
                b.BatchTimeout = false;
                worker.Send(scene, Rgb.Black);
                await Until(() => b.Colors.Count == 2);
                Equal(2, b.Opens);
                True(b.Colors.SequenceEqual(new[] { Rgb.White, Rgb.Black }));
                b.Fail = true;
                worker.Send(scene, Rgb.White);
                await Until(() => b.Reports.Count(r => r.State == ConnectionState.Unavailable) == 2);
                b.Time.Advance(7);
                b.Fail = false;
                worker.Send(scene, Rgb.Black);
            }
            // Dispose delivers the final blackout once despite the retry cooldown, so the
            // hardware ends dark; the earlier failure cannot trigger another early retry.
            Equal(3, b.Opens);
            True(b.Colors.SequenceEqual(new[] { Rgb.White, Rgb.Black, Rgb.Black }));
        });
        test("Failed writes back off and recover after eight seconds", async () =>
        {
            var b = new Backend { Fail = true };
            await using var worker = new OutputWorker(b, b.Reports.Enqueue, b.Time);
            worker.Send(settings, Rgb.White);
            await Until(() => b.Reports.Any(s => s.State == ConnectionState.Unavailable));
            Equal(1, b.Opens);
            for (int i = 0; i < 100; i++) worker.Send(settings, Rgb.White);
            b.Fail = false;
            b.Time.Advance(9);
            worker.Send(settings, Rgb.White);
            await Until(() => b.Reports.Any(s => s.State == ConnectionState.Ready));
            Equal(2, b.Opens);
            Equal(1, b.Colors.Count);
        });
        test("Slow device coalesces 10,000 stale frames and drains final blackout on exit", async () =>
        {
            var b = new Backend { Block = true };
            await using (var worker = new OutputWorker(b, b.Reports.Enqueue, b.Time))
            {
                worker.Send(settings, Rgb.White);
                await b.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                for (var i = 0; i < 10_000; i++) worker.Send(settings, new Rgb((byte)i, 15, 20));
                worker.Send(settings, Rgb.Black);
                b.Wait.SetResult();
            }
            True(b.Colors.SequenceEqual(new[] { Rgb.White, Rgb.Black }));
            Equal(1, b.Disposals);
        });
        test("A shutdown blackout inside the retry cooldown still reaches the device once", async () =>
        {
            var b = new Backend { Fail = true };
            var scene = settings with { Output = OutputKind.OpenRgb };
            var worker = new OutputWorker(b, b.Reports.Enqueue, b.Time);
            worker.Send(scene, Rgb.White);
            await Until(() => b.Reports.Any(r => r.State == ConnectionState.Unavailable));
            b.Fail = false;
            worker.Send(scene, Rgb.Black);
            await worker.DisposeAsync();
            True(b.Colors.SequenceEqual(new[] { Rgb.Black }));
            Equal(2, b.Opens);
        });
        test("Leaving for preview never revives a cooldown-parked frame at exit", async () =>
        {
            var b = new Backend { Fail = true };
            var worker = new OutputWorker(b, b.Reports.Enqueue, b.Time);
            worker.Send(settings, Rgb.White);
            await Until(() => b.Reports.Any(r => r.State == ConnectionState.Unavailable));
            b.Fail = false;
            // This frame is parked by the cooldown. Wait until the pump has consumed it
            // before switching: the bounded queue would otherwise drop it outright and
            // the check below would pass without ever exercising the parking path.
            int consumed = b.Time.Reads;
            worker.Send(settings, new Rgb(60, 120, 180));
            await Until(() => b.Time.Reads > consumed);
            worker.Send(settings with { Output = OutputKind.Preview }, Rgb.Black);
            await Until(() => b.Reports.Any(r => r.State == ConnectionState.Preview));
            await worker.DisposeAsync();
            Equal(0, b.Colors.Count);
            Equal(1, b.Opens);
        });
        test("A shutdown revive never connects while a conflicting app owns the device", async () =>
        {
            var b = new Backend { Busy = true };
            var worker = new OutputWorker(b, b.Reports.Enqueue, b.Time);
            worker.Send(settings, Rgb.White);
            await Until(() => b.Reports.Any(r => r.State == ConnectionState.Paused));
            // The parked blackout must be refused by the conflict check on exit, not
            // delivered through a side door that skips it. The clock counter only moves
            // once a frame has passed the last-frame decision, so the blackout is parked
            // before disposal; the second conflict probe proves the revive ran the
            // normal delivery path.
            int consumed = b.Time.Reads;
            worker.Send(settings, Rgb.Black);
            await Until(() => b.Time.Reads > consumed);
            await worker.DisposeAsync();
            Equal(0, b.Opens);
            Equal(0, b.Colors.Count);
            Equal(2, b.Conflicts);
            True(b.Reports.Any(r => r.State == ConnectionState.Paused));
        });
    }
}
