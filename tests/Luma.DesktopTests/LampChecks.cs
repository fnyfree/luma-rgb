using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

internal static class LampChecks
{
    private sealed class Endpoint : ILampEndpoint
    {
        public bool Ready { get; set; } = true;
        public readonly List<Rgb> Sent = [];
        public void Paint(Rgb color) => Sent.Add(color);
        public void Dispose() => Ready = false;
    }

    private sealed class Factory(LampOutput port) : IOutputFactory
    {
        public string? Conflict(OutputKind kind) => null;
        public Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken cancellation) =>
            Task.FromResult<ILightOutput>(port);
    }

    internal static async Task Run(Action<bool, string> verify)
    {
        // Emulate two OS-approved arrays outside all direct adapter lists.
        const string path = @"\\?\HID#VID_A321&PID_7654&MI_03#private-instance#123";
        var first = LampOutput.Describe(new(path, "secret desk")) with { LedCount = 42 };
        var second = LampOutput.Describe(new("HID: VID_0ABC&PID_D123", "secret user")) with { LedCount = 4 };
        var invalid = LampOutput.Describe(new("unknown#VID_0B05&PID_19AF", "secret"));
        verify(UsbModel.Parse(path) == null && UsbModel.Lamp(path) == null &&
            first.WindowsLamp is { Vendor: 0xA321, Product: 0x7654 } && invalid.WindowsLamp is { Vendor: 0 },
            "Windows lighting IDs are diagnostic only and cannot authorize direct access");

        long now = 1000;
        var slow = new Endpoint();
        var fast = new Endpoint();
        using var output = new LampOutput { Clock = () => Volatile.Read(ref now) };
        output.Add(slow, first, TimeSpan.FromMilliseconds(119.5));
        output.Add(fast, second, TimeSpan.FromMilliseconds(8));
        var breathing = new LightingState(Scene.Default with { Effect = Effect.Breathe }, 33, Reason.Manual, null);
        verify(Session.HardwareInterval(breathing, output.Devices, []) == Effects.Interval(breathing.Scene, 33) &&
            Session.HardwareInterval(breathing, output.Devices, [second.Id]).TotalMilliseconds == 120 &&
            Session.HardwareInterval(breathing, output.Devices, [second.Id, first.Id]) == TimeSpan.Zero,
            "Windows lighting keeps the fastest active clock and sleeps when all zones are muted");
        static Rgb Color(int n) => new((byte)n, 20, 30);
        await output.ApplyAsync(Color(1), [], default);
        for (int i = 2; i <= 4; i++)
        {
            now += 30;
            await output.ApplyAnimationAsync(Color(i), [], HeaderPhase.None, default, Effect.Breathe);
        }
        verify(slow.Sent.SequenceEqual([Color(1)]) && fast.Sent.SequenceEqual([Color(1), Color(2), Color(3), Color(4)]) &&
            output.NeedsWrite && output.PendingAt == 1120, "120 ms LampArray never delays a faster 30 ms stream");
        now = 1120;
        await output.ApplyAnimationAsync(Color(4), [], HeaderPhase.None, default, Effect.Breathe);
        verify(!output.NeedsWrite && slow.Sent.SequenceEqual([Color(1), Color(4)]) && fast.Sent.Count == 4,
            "a quantized plateau flushes just the newest pending LampArray color");
        var details = AdapterReport.LightValues(new(ConnectionState.Ready, "secret", output.Devices));
        verify(details.Contains("A321:7654") && details.Contains("0ABC:D123") &&
            details.Contains("动态照明最短间隔 120 ms") && !details.Contains("secret") &&
            !details.Contains("private-instance") && !details.Contains(first.Id),
            "optional Windows lamp details include model IDs and per-device limits without names or paths");
        now = 1150;
        await output.ApplyAnimationAsync(Color(5), [], HeaderPhase.None, default, Effect.Breathe);
        now = 1180;
        await output.ApplyAnimationAsync(Color(4), [], HeaderPhase.None, default, Effect.Breathe);
        verify(!output.NeedsWrite && slow.Sent.Count == 2 && fast.Sent.Count == 6,
            "returning to the last displayed color cancels a superseded slow frame");
        now = 1238;
        using var limit = new CancellationTokenSource(2000);
        var off = output.ApplyAsync(Rgb.Black, [], limit.Token);
        verify(!off.IsCompleted && fast.Sent[^1] == Rgb.Black && slow.Sent[^1] != Rgb.Black,
            "manual blackout reaches the ready endpoint before waiting for the slower one");
        Volatile.Write(ref now, 1240);
        await off;
        verify(!output.NeedsWrite && slow.Sent[^1] == Rgb.Black &&
            output.Devices.All(d => d.Command!.Read() == new CommandValue(CommandKind.Color, Rgb.Black)),
            "blackout drains all Windows lamps and records only accepted colors");
        for (int i = 1; i <= 8; i++)
        {
            now += 30;
            await output.ApplyAnimationAsync(Color(i), [first.Id], HeaderPhase.None, default, Effect.Breathe);
        }
        verify(slow.Sent.Count == 3 && fast.Sent.Count == 15 && !output.NeedsWrite,
            "muted lamp avoids repeated transfers while another endpoint is animated");
        verify(output.Devices[0].Delivery?.Writes == slow.Sent.Count &&
            output.Devices[1].Delivery?.Writes == fast.Sent.Count &&
            output.Devices[1].Delivery?.Timing() is { Count: > 0 },
            "per-array diagnostics count accepted frames without charging coalesced or unchanged samples");
        now += 1;
        var stop = output.ApplyAsync(Rgb.Black, [], limit.Token);
        limit.Cancel();
        try { await stop; throw new InvalidOperationException("expected cancellation"); }
        catch (OperationCanceledException) { }
        output.Dispose();
        verify(!slow.Ready && !fast.Ready && fast.Sent[^1] != Rgb.Black,
            "cancelling a Windows transfer stops pending writes and releases both arrays");

        // Use an already elapsed gate on the real output clock, while the
        // deterministic lamp clock controls when the simulated port can accept.
        now = 10;
        var routed = new LampOutput { Clock = () => Volatile.Read(ref now) };
        var endpoint = new Endpoint();
        routed.Add(endpoint, first, TimeSpan.FromMilliseconds(120));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prefs = new Preferences { Output = OutputKind.Windows };
        using var timeout = new CancellationTokenSource(4000);
        await using (var router = new OutputRouter(new Factory(routed), report =>
            { if (report.State == ConnectionState.Ready) ready.TrySetResult(); }))
        {
            router.Send(prefs, Color(1));
            await ready.Task.WaitAsync(timeout.Token);
            router.Send(prefs, Color(2), animation: Effect.Breathe);
            while (!router.NeedsRepeat) await Task.Delay(5, timeout.Token);
            Volatile.Write(ref now, 130);
            router.Send(prefs, Color(2), animation: Effect.Breathe);
            while (router.NeedsRepeat) await Task.Delay(5, timeout.Token);
        }
        verify(endpoint.Sent.SequenceEqual([Color(1), Color(2)]) && !endpoint.Ready,
            "Windows pending time crosses the router and drains on an unchanged animation sample");
    }
}
