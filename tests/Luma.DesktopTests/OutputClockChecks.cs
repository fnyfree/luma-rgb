using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

// A blocked tray dispatcher cannot re-evaluate rules or the header-test window. The
// clock itself must stop replaying a snapshot once its countdown has passed, then
// resume when the dispatcher schedules a fresh one. No hardware is opened.
internal static class OutputClockChecks
{
    private static long Deadline(TimeSpan fromNow) =>
        Stopwatch.GetTimestamp() + (long)Math.Ceiling(fromNow.TotalSeconds * Stopwatch.Frequency);

    internal static void Run(Action<bool, string> verify)
    {
        var sink = new Performance();
        var router = new OutputRouter(sink, _ => { });
        var settings = new Preferences { IdleEnabled = false };
        var state = Automation.Evaluate(settings, DateTime.Now, TimeSpan.Zero, false);
        var early = new Rgb(10, 20, 30);
        var late = new Rgb(200, 100, 50);

        int AwaitWrites(int count, int budget)
        {
            var watch = Stopwatch.StartNew();
            while (sink.Writes < count && watch.ElapsedMilliseconds < budget) Thread.Sleep(10);
            return sink.Writes;
        }

        try
        {
            // The deadline only bounds the background timer. An explicit publish from a
            // user action always goes through, even when the window has just closed —
            // a manual blackout must never be swallowed by the gate.
            using (var clock = new OutputClock(router))
            {
                clock.Schedule(settings, state, Stopwatch.GetTimestamp(), HeaderPhase.None, TimeSpan.Zero,
                    Deadline(TimeSpan.FromSeconds(-1)));
                clock.Publish(settings, early, false, HeaderPhase.None);
                verify(AwaitWrites(1, 3000) == 1, "an explicit publish is never swallowed by an expired window");
                clock.Publish(settings, late, false, HeaderPhase.None);
                verify(AwaitWrites(2, 3000) == 2, "consecutive explicit publishes keep flowing");
            }

            // The animation timer obeys the bound instead: it keeps pulsing inside the
            // window, goes silent once the snapshot is stale, and still forwards an
            // explicit user frame while stale.
            var animated = settings with { Current = Scene.Default with { Effect = Effect.Breathe, Brightness = 80 } };
            var motion = Automation.Evaluate(animated, DateTime.Now, TimeSpan.Zero, false);
            using (var timer = new OutputClock(router))
            {
                int before = sink.Writes;
                long origin = Stopwatch.GetTimestamp();
                timer.Schedule(animated, motion, origin, HeaderPhase.None,
                    TimeSpan.FromMilliseconds(15), Deadline(TimeSpan.FromMilliseconds(400)));
                verify(AwaitWrites(before + 3, 3000) >= before + 3, "the timer animates inside its window");
                Thread.Sleep(500);
                int middle = sink.Writes;
                Thread.Sleep(600);
                verify(sink.Writes == middle, "the timer stops replaying an expired animation snapshot");
                timer.Publish(animated, late, true, HeaderPhase.None);
                verify(AwaitWrites(middle + 1, 2000) == middle + 1,
                    "an explicit user frame still passes an expired timer snapshot");
                timer.Schedule(animated, motion, origin, HeaderPhase.None, TimeSpan.FromMilliseconds(15));
                verify(AwaitWrites(middle + 3, 2000) >= middle + 3,
                    "an expired alarm resumes with the same scene, origin and interval");

                foreach (var effect in new[] { Effect.Spectrum, Effect.Breathe, Effect.Fade })
                {
                    var next = animated with { Current = animated.Current with
                        { Effect = effect, Speed = 80, Secondary = new Rgb(5, 7, 9) } };
                    var playing = Automation.Evaluate(next, DateTime.Now, TimeSpan.Zero, false);
                    int initial = sink.Writes;
                    timer.Schedule(next, playing, Stopwatch.GetTimestamp(), HeaderPhase.None,
                        Effects.Interval(next.Current, playing.Level), windowMs: effect == Effect.Breathe ? 83 : 0);
                    verify(AwaitWrites(initial + 4, 2500) >= initial + 4, $"clock resumes on {effect} after a timer handover");
                }
                timer.Schedule(settings, state, Stopwatch.GetTimestamp(), HeaderPhase.None, TimeSpan.Zero);
                Thread.Sleep(120);
                int paused = sink.Writes;
                Thread.Sleep(200);
                verify(sink.Writes == paused, "a released animation timer cannot publish into a paused scene");
            }
        }
        finally
        {
            router.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    // A real session whose tray dispatcher stops being pumped after connecting: the
    // heartbeat can no longer expire the sleep timer, so the clock itself must stop
    // replaying the scene once the sleep window closes.
    internal static void SessionDeadlines(Action<bool, string> verify)
    {
        var folder = Directory.CreateTempSubdirectory("luma-clock-");
        Session? session = null;
        try
        {
            var sink = new Performance();
            var settings = new Preferences
            {
                Current = Scene.Default with { Effect = Effect.Spectrum, Brightness = 50, Speed = 16 },
                SleepAt = DateTimeOffset.Now.AddMilliseconds(2000), IdleEnabled = false
            };
            session = new Session(settings, new SettingsStore(folder.FullName), sink);
            var loop = new DispatcherFrame();
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            timeout.Tick += (_, _) => loop.Continue = false;
            session.DevicesChanged += () =>
            {
                if (session.Report.State == ConnectionState.Ready) loop.Continue = false;
            };
            var watch = Stopwatch.StartNew();
            session.Start();
            timeout.Start();
            Dispatcher.PushFrame(loop);
            timeout.Stop();
            verify(session.Report.State == ConnectionState.Ready && sink.Writes >= 1,
                "the session connects and animates through the simulated output");

            // From here the dispatcher is deliberately never pumped again.
            while (watch.ElapsedMilliseconds < 2600) Thread.Sleep(25);
            int middle = sink.Writes;
            Thread.Sleep(600);
            verify(sink.Writes == middle,
                "a blocked tray stops replaying the scene once the sleep timer closes");

            // A scheduled blackout has no SleepAt or manual override. The old
            // scene must still expire while the tray dispatcher is blocked.
            var start = DateTime.Now.AddSeconds(1.5);
            var off = new ScheduleRule(Guid.NewGuid(), "熄灯", true, ScheduleRule.Daily,
                TimeOnly.FromDateTime(start), TimeOnly.FromDateTime(start.AddMinutes(1)), null);
            session.Set(settings with { SleepAt = null, Rules = [off] });
            watch.Restart();
            while (sink.Writes < middle + 3 && watch.ElapsedMilliseconds < 1100) Thread.Sleep(10);
            verify(sink.Writes >= middle + 3, "the animation resumes before a scheduled blackout");
            while (watch.ElapsedMilliseconds < 1900) Thread.Sleep(20);
            middle = sink.Writes;
            Thread.Sleep(450);
            verify(sink.Writes == middle, "a scheduled blackout bounds the background animation snapshot");
            session.Tick();
            verify(session.State.Reason == Reason.ScheduledOff && session.NextChange == start.AddMinutes(1),
                "the first resumed tick applies the blackout and advances the schedule");
        }
        finally
        {
            session?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            foreach (var file in folder.GetFiles("settings.json*")) file.Delete();
            folder.Delete();
        }
    }

    // Starting and stopping the fan header test must publish the diagnostic phase and
    // return to the normal phase through the real serving session, without hardware.
    internal static void HeaderTestFrames(Action<bool, string> verify)
    {
        var folder = Directory.CreateTempSubdirectory("luma-fans-");
        Session? session = null;
        try
        {
            var sink = new HeaderSink();
            var settings = new Preferences
            {
                Output = OutputKind.Aura, IdleEnabled = false, Current = Scene.Default with { Brightness = 60 }
            };
            session = new Session(settings, new SettingsStore(folder.FullName), sink);
            var loop = new DispatcherFrame();
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            timeout.Tick += (_, _) => loop.Continue = false;
            session.DevicesChanged += () =>
            {
                if (session.Report.State == ConnectionState.Ready) loop.Continue = false;
            };
            session.Start();
            timeout.Start();
            Dispatcher.PushFrame(loop);
            timeout.Stop();
            verify(session.Report.State == ConnectionState.Ready, "the fan test session connected");

            session.TestHeaders(true);
            verify(sink.AwaitSequence(HeaderPhase.None, HeaderPhase.Colors, 3000),
                "starting the fan test publishes the diagnostic phase");
            session.TestHeaders(false);
            verify(sink.AwaitSequence(HeaderPhase.Colors, HeaderPhase.None, 3000),
                "stopping the fan test restores the normal phase");

            // Do not pump the dispatcher. Its old Ready report can outlive the
            // console session and a late panel command can arrive in this gap.
            session.TestHeaders(true);
            verify(session.HeaderTest == HeaderPhase.Colors, "the synthetic fan test is active before detach");
            session.PauseDesktop(true);
            session.TestHeaders(true);
            verify(session.Report.State == ConnectionState.Ready && !session.CanTestHeaders &&
                session.HeaderTest == HeaderPhase.None && session.CanRetire,
                "desktop pause cancels a header test and refuses late commands before the Ready report drains");
            session.Set(settings with { Output = OutputKind.Auto });
            verify(!session.CanConfigureHeaders, "a paused desktop cannot edit SDK headers using a stale report");
            session.PauseDesktop(false);
            verify(!session.DesktopPaused && session.HeaderTest == HeaderPhase.None,
                "returning to the console does not resume the interrupted header test");
        }
        finally
        {
            session?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            foreach (var file in folder.GetFiles("settings.json*")) file.Delete();
            folder.Delete();
        }
    }

    // After an override lapses but before any tick re-evaluates the state, a Ready
    // report or preview toggle reschedules the still-overridden snapshot. The clock
    // must keep the lapsed bound instead of running unbounded.
    internal static void LapsedOverride(Action<bool, string> verify)
    {
        var folder = Directory.CreateTempSubdirectory("luma-lapse-");
        Session? session = null;
        try
        {
            var sink = new Performance();
            var settings = new Preferences
            {
                Current = Scene.Default with { Effect = Effect.Spectrum, Brightness = 50, Speed = 16 },
                ScheduleEnabled = true,
                Rules =
                [
                    new ScheduleRule(Guid.NewGuid(), "上午", true, 127, new(0, 0), new(12, 0), null),
                    new ScheduleRule(Guid.NewGuid(), "午后", true, 127, new(12, 0), new(0, 0), null)
                ],
                // This case exercises an active override. IdleOverride below
                // covers inactivity with its own deterministic input source.
                IdleEnabled = false
            };
            session = new Session(settings, new SettingsStore(folder.FullName), sink);
            var loop = new DispatcherFrame();
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            timeout.Tick += (_, _) => loop.Continue = false;
            session.DevicesChanged += () =>
            {
                if (session.Report.State == ConnectionState.Ready) loop.Continue = false;
            };
            session.Start();
            timeout.Start();
            Dispatcher.PushFrame(loop);
            timeout.Stop();
            // Start the short override only after connection, so dispatcher
            // startup on a busy runner cannot consume the test window.
            int before = sink.Writes;
            var watch = Stopwatch.StartNew();
            session.Set(settings with { OverrideUntil = DateTime.Now.AddMilliseconds(800) });
            while (sink.Writes <= before && watch.ElapsedMilliseconds < 1200) Thread.Sleep(10);
            verify(session.Report.State == ConnectionState.Ready &&
                session.State is { Reason: Reason.ManualOverride, Animated: true } && sink.Writes > before,
                "the override holds with an animated scene");

            // Let the override lapse; the dispatcher stays unpumped, so no tick
            // re-evaluates the state and the snapshot is still the overridden one.
            while (watch.ElapsedMilliseconds < 1500) Thread.Sleep(25);
            Thread.Sleep(300);
            // A preview show/hide pair reschedules without any re-evaluation; the show
            // itself publishes one explicit frame, so start counting after it settles.
            session.SetPreviewVisible(true);
            session.SetPreviewVisible(false);
            Thread.Sleep(300);
            int middle = sink.Writes;
            Thread.Sleep(600);
            verify(sink.Writes == middle,
                "a reschedule after the override lapsed keeps the stale snapshot bounded");
        }
        finally
        {
            session?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            foreach (var file in folder.GetFiles("settings.json*")) file.Delete();
            folder.Delete();
        }
    }

    // A manual override dimmed to a non-zero idle brightness keeps animating with
    // Reason Idle; the override deadline must still bound that snapshot.
    internal static void IdleOverride(Action<bool, string> verify)
    {
        var folder = Directory.CreateTempSubdirectory("luma-idle-");
        Session? session = null;
        try
        {
            var sink = new Performance();
            var settings = new Preferences
            {
                Current = Scene.Default with { Effect = Effect.Spectrum, Brightness = 50, Speed = 16 },
                ScheduleEnabled = true,
                // Two complementary rules cover every minute of the day, whatever the
                // local clock is when the check runs (23:59's exclusive end would not).
                Rules =
                [
                    new ScheduleRule(Guid.NewGuid(), "上午", true, 127, new(0, 0), new(12, 0), null),
                    new ScheduleRule(Guid.NewGuid(), "午后", true, 127, new(12, 0), new(0, 0), null)
                ],
                OverrideUntil = DateTime.Now.AddMilliseconds(2000),
                IdleEnabled = true,
                IdleBrightness = 30
            };
            session = new Session(settings, new SettingsStore(folder.FullName), sink,
                idle: () => TimeSpan.FromMinutes(30));
            var loop = new DispatcherFrame();
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            timeout.Tick += (_, _) => loop.Continue = false;
            session.DevicesChanged += () =>
            {
                if (session.Report.State == ConnectionState.Ready) loop.Continue = false;
            };
            var watch = Stopwatch.StartNew();
            session.Start();
            timeout.Start();
            Dispatcher.PushFrame(loop);
            timeout.Stop();
            verify(session.State is { Reason: Reason.Idle, Animated: true } && sink.Writes >= 1,
                "idle dimming keeps the overridden scene animated");

            // The dispatcher is deliberately never pumped again, so nothing expires the
            // override: only the clock's own deadline can stop the replay.
            while (watch.ElapsedMilliseconds < 2600) Thread.Sleep(25);
            int middle = sink.Writes;
            Thread.Sleep(600);
            verify(sink.Writes == middle, "an idle override stops replaying once its window closes");
        }
        finally
        {
            session?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            foreach (var file in folder.GetFiles("settings.json*")) file.Delete();
            folder.Delete();
        }
    }

    private sealed class HeaderSink : IOutputFactory, IHeaderOutput
    {
        private readonly Lock _gate = new();
        private readonly List<HeaderPhase> _phases = [];
        public IReadOnlyList<LightDevice> Devices { get; } = [new("aura-1", "灯带", "", 12, DeviceClass.Strip)];
        public string Description => "Header sink";
        public bool IsAvailable => true;
        public string? Conflict(OutputKind kind) => null;
        public Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken cancellation) =>
            Task.FromResult<ILightOutput>(this);

        public ValueTask ApplyAsync(Rgb color, string[] excluded, HeaderPhase phase, CancellationToken cancellation)
        {
            lock (_gate) _phases.Add(phase);
            return ValueTask.CompletedTask;
        }

        public ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation) =>
            ApplyAsync(color, excluded, HeaderPhase.None, cancellation);

        // Startup frames already carry None, so a later phase must be matched as a
        // sequence: only a sample observed after the earlier one counts.
        internal bool AwaitSequence(HeaderPhase earlier, HeaderPhase later, int milliseconds)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < milliseconds)
            {
                lock (_gate)
                {
                    int seen = -1;
                    for (int i = 0; i < _phases.Count; i++)
                    {
                        if (_phases[i] == earlier) seen = i;
                        else if (seen >= 0 && _phases[i] == later) return true;
                    }
                }
                Thread.Sleep(10);
            }
            return false;
        }

        public void Dispose() { }
    }
}
