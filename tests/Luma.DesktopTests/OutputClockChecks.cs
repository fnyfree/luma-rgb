using System.Diagnostics;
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
            // A valid window forwards an explicit publish; an expired one stays quiet.
            using (var clock = new OutputClock(router))
            {
                clock.Schedule(settings, state, Stopwatch.GetTimestamp(), HeaderPhase.None, TimeSpan.Zero,
                    Deadline(TimeSpan.FromSeconds(5)));
                clock.Publish(settings, early, false, HeaderPhase.None);
                verify(AwaitWrites(1, 3000) == 1, "a frame inside its validity window reaches the output");

                clock.Schedule(settings, state, Stopwatch.GetTimestamp(), HeaderPhase.None, TimeSpan.Zero,
                    Deadline(TimeSpan.FromMilliseconds(250)));
                Thread.Sleep(600);
                clock.Publish(settings, late, false, HeaderPhase.None);
                Thread.Sleep(400);
                verify(sink.Writes == 1, "an expired snapshot no longer speaks for the user");

                // A fresh schedule from the dispatcher restores delivery.
                clock.Schedule(settings, state, Stopwatch.GetTimestamp(), HeaderPhase.None, TimeSpan.Zero,
                    Deadline(TimeSpan.FromSeconds(5)));
                clock.Publish(settings, late, false, HeaderPhase.None);
                verify(AwaitWrites(2, 3000) == 2, "a rescheduled window delivers again");
            }

            // The animation timer obeys the same bound: it keeps pulsing inside the
            // window and goes silent once the snapshot is stale.
            var animated = settings with { Current = Scene.Default with { Effect = Effect.Breathe, Brightness = 80 } };
            var motion = Automation.Evaluate(animated, DateTime.Now, TimeSpan.Zero, false);
            using (var timer = new OutputClock(router))
            {
                int before = sink.Writes;
                timer.Schedule(animated, motion, Stopwatch.GetTimestamp(), HeaderPhase.None,
                    TimeSpan.FromMilliseconds(15), Deadline(TimeSpan.FromMilliseconds(400)));
                verify(AwaitWrites(before + 3, 3000) >= before + 3, "the timer animates inside its window");
                Thread.Sleep(500);
                int middle = sink.Writes;
                Thread.Sleep(600);
                verify(sink.Writes == middle, "the timer stops replaying an expired animation snapshot");
            }
        }
        finally
        {
            router.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
