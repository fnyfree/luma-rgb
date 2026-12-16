namespace Luma.Tests;

internal static partial class OpenRgbChecks
{
    private static void RegisterAsusHeaders(Action<string, Action> test, Action<string, Func<Task>> asyncTest)
    {
        const string firmware = "AULA3-AR32-0309";
        asyncTest("An expired SDK write deadline cannot poison a replacement connection's blackout", async () =>
        {
            using var peer = new HeaderPeer(timeoutMs: 9000);
            var settings = new Preferences { Output = OutputKind.OpenRgb, SdkPort = peer.Port };
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var failed = new TaskCompletionSource<DeviceReport>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var worker = new OutputWorker(new SdkFixture(), report =>
            {
                if (report.State == ConnectionState.Ready) ready.TrySetResult();
                if (report.State == ConnectionState.Unavailable) failed.TrySetResult(report);
            });
            async Task EstablishBlack()
            {
                await peer.Accept(BoardOrRam(address: "0x71"), BoardOrRam(address: "0x73"));
                foreach (int id in new[] { 1, 2 })
                {
                    await peer.Expect(id, 1100);
                    True((await peer.Expect(id, 1050)).Skip(6).All(value => value == 0));
                }
            }
            worker.Send(settings, Rgb.Black);
            await EstablishBlack();
            await ready.Task.WaitAsync(peer.Token);
            worker.Send(settings, Rgb.White, animation: Effect.Breathe);
            await peer.Hold(1, 1050);
            await peer.Expect(2, 1050);
            var timeout = await failed.Task.WaitAsync(peer.Token);
            True(timeout.Fault is { Stage: OutputStage.Write, Problem: OutputProblem.BatchTimeout });
            await peer.ExpectClosed();
            worker.Send(settings, Rgb.Black, refresh: true);
            await EstablishBlack();
        });
        asyncTest("SDK write deadline sleeps while idle and disconnect interrupts a missing reply", async () =>
        {
            using var peer = new HeaderPeer(timeoutMs: 8000);
            var settings = new Preferences { Output = OutputKind.OpenRgb, SdkPort = peer.Port };
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new OutputWorker(new SdkFixture(), report =>
                { if (report.State == ConnectionState.Ready) ready.TrySetResult(); });
            try
            {
                worker.Send(settings, Rgb.Black);
                await peer.Accept(AsusPorts([3, 120, 120, 120], fixedFirst: true, firmware: firmware),
                    BoardOrRam(address: "0x71"));
                foreach (int id in new[] { 1, 2 })
                {
                    await peer.Expect(id, 1100);
                    await peer.Expect(id, 1050);
                }
                await ready.Task.WaitAsync(peer.Token);
                // Idle for longer than a write deadline, then leave the
                // new board request unanswered while RAM replies first.
                await Task.Delay(2200, peer.Token);
                worker.Send(settings, Rgb.White, animation: Effect.Breathe);
                Equal((byte)255, (await peer.Hold(1, 1050))[^3]);
                Equal((byte)255, (await peer.Expect(2, 1050))[7]);
            }
            finally { await worker.DisconnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1)); }
            await peer.ExpectClosed();
        });
        asyncTest("An intermediate RAM frame cannot erase a queued board target while a reply is late", async () =>
        {
            using var peer = new HeaderPeer();
            var settings = new Preferences { Output = OutputKind.OpenRgb, SdkPort = peer.Port };
            long tick = 1000;
            var factory = new SdkFixture { ModeClock = () => Volatile.Read(ref tick) };
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var worker = new OutputWorker(factory, r =>
                { if (r.State == ConnectionState.Ready) ready.TrySetResult(); });
            worker.Send(settings, Rgb.White);
            await peer.Accept(AsusPorts([3, 120, 120, 120], fixedFirst: true, firmware: firmware),
                BoardOrRam(address: "0x71"));
            foreach (int id in new[] { 1, 2 })
            {
                await peer.Expect(id, 1100);
                await peer.Expect(id, 1050);
            }
            await ready.Task.WaitAsync(peer.Token);
            Interlocked.Add(ref tick, 83);
            worker.Send(settings, new Rgb(8, 16, 12), animation: Effect.Breathe);
            await peer.Hold(1, 1050);
            await peer.Expect(2, 1050);
            // All of these arrive while the initial board ACK is outstanding.
            // Only the most recent target for each controller should survive.
            Interlocked.Add(ref tick, 83);
            var board = new Rgb(10, 20, 16);
            var ram = new Rgb(11, 22, 17);
            worker.Send(settings, board, animation: Effect.Breathe);
            Interlocked.Add(ref tick, 41);
            worker.Send(settings, ram, animation: new AnimationSample(Effect.Breathe, board));
            await peer.Confirm(1, 1050);
            Equal(board.G, (await peer.Expect(1, 1050))[^3]);
            Equal(ram.G, (await peer.Expect(2, 1050))[7]);
            // Same fast color, new board target. Neither deduplication layer
            // may swallow this final update or resend the other controller.
            Interlocked.Add(ref tick, 83);
            worker.Send(settings, ram, animation: new AnimationSample(Effect.Breathe, ram));
            Equal(ram.G, (await peer.Hold(1, 1050))[^3]);
            // A manual blackout queued during that board-only write must
            // erase both animated targets, with no deferred color on exit.
            worker.Send(settings, Rgb.White, animation: new AnimationSample(Effect.Breathe, board));
            worker.Send(settings, Rgb.Black);
            await peer.Confirm(1, 1050);
            Equal((byte)0, (await peer.Expect(1, 1050))[^3]);
            Equal((byte)0, (await peer.Expect(2, 1050))[7]);
        });
        asyncTest("A long Aura frame can remain in flight while RAM advances, then settles on black or a plateau", async () =>
        {
            using var peer = new HeaderPeer();
            var join = OpenRgbOutput.ConnectAsync(peer.Port, peer.Token);
            await peer.Accept(AsusPorts([3, 120, 120, 120], fixedFirst: true, firmware: firmware),
                BoardOrRam(address: "0x71"));
            using var sdk = await join;
            Equal(83, sdk.Devices[0].BreathWindowMs);
            Equal(0, sdk.Devices[1].BreathWindowMs);
            long now = 1000;
            sdk.ModeClock = () => now;
            string[] enabled = [];
            var initial = sdk.ApplyAsync(Rgb.White, enabled, peer.Token);
            foreach (int id in new[] { 1, 2 })
            {
                await peer.Expect(id, 1100);
                await peer.Expect(id, 1050);
            }
            await initial;
            var mint = new Rgb(11, 20, 13);
            now += 42;
            var fast = sdk.ApplyAnimationAsync(mint, enabled, HeaderPhase.None, peer.Token, Effect.Breathe);
            Equal(mint.R, (await peer.Expect(2, 1050))[6]);
            await fast;
            True(sdk.NeedsWrite && sdk.PendingAt > now && sdk.PendingAt <= now + 42);
            now += 42;
            var settle = sdk.ApplyAnimationAsync(mint, enabled, HeaderPhase.None, peer.Token, Effect.Breathe);
            Equal(mint.R, (await peer.Expect(1, 1050))[6]);
            await settle;
            True(!sdk.NeedsWrite && sdk.PendingAt == 0);
            now += 30;
            var off = sdk.ApplyAnimationAsync(Rgb.Black, enabled, HeaderPhase.None, peer.Token, Effect.Breathe);
            Equal((byte)0, (await peer.Expect(1, 1050))[6]);
            Equal((byte)0, (await peer.Expect(2, 1050))[6]);
            await off;
            var restore = sdk.ApplyAsync(Rgb.White, enabled, peer.Token);
            Equal((byte)255, (await peer.Expect(1, 1050))[6]);
            Equal((byte)255, (await peer.Expect(2, 1050))[6]);
            await restore;
            True(sdk.Devices.All(d => d.Delivery?.Writes == 4));
            now += 30;
            foreach (var effect in new[] { Effect.Fade, Effect.Spectrum })
            {
                var sample = effect == Effect.Fade ? mint : Rgb.White;
                var normal = sdk.ApplyAnimationAsync(sample, enabled, HeaderPhase.None, peer.Token, effect);
                Equal(sample.R, (await peer.Expect(1, 1050))[6]);
                Equal(sample.R, (await peer.Expect(2, 1050))[6]);
                await normal;
                True(!sdk.NeedsWrite);
            }
            // The primary sample stayed white at a turn. Even after the
            // transport gate expires, its next subdivision is RAM-only.
            now += 200;
            var subframe = new AnimationSample(Effect.Breathe, Rgb.White);
            var between = sdk.ApplyAnimationAsync(mint, enabled, HeaderPhase.None, peer.Token, subframe);
            Equal(mint.G, (await peer.Expect(2, 1050))[7]);
            await between;
            True(!sdk.NeedsWrite);
            now += 41;
            var boundary = sdk.ApplyAnimationAsync(mint, enabled, HeaderPhase.None, peer.Token, Effect.Breathe);
            Equal(mint.G, (await peer.Expect(1, 1050))[^3]);
            await boundary;
            True(!sdk.NeedsWrite);

            // If a late send left too little room for the primary, the
            // subsequent subdivision can finish that missed update.
            now += 72;
            var early = sdk.ApplyAnimationAsync(Rgb.White, enabled, HeaderPhase.None, peer.Token, Effect.Breathe);
            Equal((byte)255, (await peer.Expect(2, 1050))[7]);
            await early;
            now += 21;
            var recover = sdk.ApplyAnimationAsync(Rgb.White, enabled, HeaderPhase.None, peer.Token, subframe);
            Equal((byte)255, (await peer.Expect(1, 1050))[^3]);
            await recover;
            True(!sdk.NeedsWrite);
            var dark = sdk.ApplyAnimationAsync(Rgb.Black, enabled, HeaderPhase.None, peer.Token, subframe);
            Equal((byte)0, (await peer.Expect(1, 1050))[^3]);
            Equal((byte)0, (await peer.Expect(2, 1050))[^3]);
            await dark;
            sdk.UseSerialWrites();
            True(sdk.Devices.All(d => d.BreathWindowMs == 0));
        });
        test("Selective updates require an exact, contiguous Aura layout", () =>
        {
            int[] lengths = [3, 120, 120, 120];
            True(OpenRgbController.Parse(AsusPorts(lengths, fixedFirst: true, firmware: firmware), 6).IndependentZones);
            foreach (var raw in new[]
            {
                AsusPorts(lengths, fixedFirst: true),
                AsusPorts(lengths, pid: "19AFA", fixedFirst: true, firmware: firmware),
                AsusPorts(lengths, lastMode: true, fixedFirst: true, firmware: firmware),
                AsusPorts(lengths, lastFlags: 2, fixedFirst: true, firmware: firmware),
                AsusPorts(lengths, lastName: "Addressable RGB Header 2", fixedFirst: true, firmware: firmware),
                AsusPorts([3, 0, 120, 120], fixedFirst: true, firmware: firmware),
                AsusPorts(lengths, fixedFirst: true, extraColor: true, firmware: firmware)
            })
                True(!OpenRgbController.Parse(raw, 6).IndependentZones);
        });
        asyncTest("Animation on lit Aura sections skips black zones, restores all pixels and recovers after refusal", async () =>
        {
            using var peer = new HeaderPeer();
            var join = OpenRgbOutput.ConnectAsync(peer.Port, peer.Token);
            await peer.Accept(AsusPorts([3, 120, 120, 120], fixedFirst: true, firmware: firmware));
            using var sdk = await join;
            var parts = sdk.Devices.Single().Sections;
            string[] muted = [parts[1].Id, parts[2].Id];
            var first = sdk.ApplyAsync(Rgb.White, muted, peer.Token);
            await peer.Expect(1, 1100);
            var pixels = await peer.Expect(1, 1050);
            await first;
            True(pixels.AsSpan(6 + 12, 240 * 4).IndexOfAnyExcept((byte)0) < 0);
            var step = sdk.ApplyAnimationAsync(new Rgb(9, 11, 13), muted, HeaderPhase.None, peer.Token, Effect.Breathe);
            foreach (int i in new[] { 0, 3 })
            {
                var body = await peer.Expect(1, 1051);
                Equal(body.Length, BitConverter.ToInt32(body));
                Equal(i, BitConverter.ToInt32(body, 4));
                Equal((ushort)parts[i].Count, BitConverter.ToUInt16(body, 8));
                Equal(10 + 4 * parts[i].Count, body.Length);
                for (int at = 10; at < body.Length; at += 4)
                    Equal(0x0d0b09, BitConverter.ToInt32(body, at));
            }
            await step;
            async Task<byte[]> Whole(Rgb color, string[] mask, HeaderPhase phase = HeaderPhase.None)
            {
                var send = sdk.ApplyAnimationAsync(color, mask, phase, peer.Token, Effect.Breathe);
                var body = await peer.Expect(1, 1050);
                await send;
                return body;
            }
            var restored = await Whole(Rgb.White, []);
            True(restored[18] == 255 && restored[498] == 255);
            await Whole(Rgb.White, muted);
            await Whole(Rgb.White, muted, HeaderPhase.Colors);
            await Whole(Rgb.White, muted);
            var black = await Whole(Rgb.Black, muted);
            True(black.AsSpan(6).IndexOfAnyExcept((byte)0) < 0);
            await Whole(Rgb.White, muted);
            var reject = sdk.ApplyAnimationAsync(new Rgb(6, 7, 9), muted, HeaderPhase.None, peer.Token, Effect.Breathe);
            await peer.Expect(1, 1051);
            await peer.Expect(1, 1051, status: 2);
            var fallback = await peer.Expect(1, 1050);
            await reject;
            True(fallback[6] == 6 && fallback[18] == 0 && fallback[^4] == 6);
            await Whole(Rgb.White, muted);
            True(sdk.Skipped.Count == 0 && sdk.IsAvailable);
        });
        test("ASUS single-port controllers expose empty connectors without an active output", () =>
        {
            foreach (string pid in new[] { "1867", "1872", "18a3", "18A5", "18F3", "1939", "19af", "1AA6", "1BED" })
            {
                bool legacy = pid is "1867" or "1872" or "18a3" or "18A5";
                var empty = OpenRgbController.Parse(AsusPorts([0], pid, legacy), 6, AsusProduct);
                True(empty.Reason != null && empty.Writes.Length == 0 && empty.Device.LedCount == 0);
                var header = empty.Device.Headers.Single();
                True(header is { Zone: 0, Number: 1, First: 0, Count: 0, Maximum: 240 });
                True(OpenRgbOutput.MatchesHeaders(empty.Device, [new(0, 1, 0, 240)]));
                True(!OpenRgbOutput.MatchesHeaders(empty.Device, [new(0, 1, 0, 241)]));
                var active = OpenRgbController.Parse(AsusPorts([36], pid, legacy), 6, AsusProduct);
                True(active.Reason == null && active.Device.LedCount == 36 && active.Device.Id == empty.Device.Id);
                Equal(header.Section, active.Device.Headers.Single().Section);
                True(active.Writes.Select(w => w.Code).SequenceEqual([1100, 1050]));
            }
        });
        test("ASUS header-only layouts preserve port numbers and pixel offsets across empty sockets", () =>
        {
            var board = OpenRgbController.Parse(AsusPorts([0, 4, 0, 12], activeMode: 2), 6, AsusProduct).Device;
            True(board.Headers.Select(h => h.Number).SequenceEqual([1, 2, 3, 4]));
            True(board.Headers.Select(h => h.First).SequenceEqual([0, 0, 4, 4]));
            True(board.Sections.Select(s => s.Id).SequenceEqual([board.Headers[1].Section, board.Headers[3].Section]));
            Equal(16, board.LedCount);
            Equal(2, board.UnconfiguredZones);
        });
        test("A matching ASUS mainboard with fixed LEDs keeps its original header layout", () =>
        {
            var board = OpenRgbController.Parse(AsusPorts([3, 0, 120, 0], fixedFirst: true), 6, AsusProduct).Device;
            True(board.Headers.Select(h => h.Number).SequenceEqual([1, 2, 3]));
            True(board.Headers.Select(h => h.First).SequenceEqual([3, 3, 123]));
            Equal("Aura Mainboard", board.Sections[0].Name);
            Equal(board.Headers[1].Section, board.Sections[1].Id);
        });
        test("ASUS header-only editing requires matching hardware, every zone and a complete pixel buffer", () =>
        {
            var valid = AsusPorts([0, 2]);
            foreach (var model in new[] { null, "", "Other Board" })
                Equal(0, OpenRgbController.Parse(valid, 6, model).Device.Headers.Length);
            foreach (var bytes in new[]
            {
                AsusPorts([0], "1B29"), AsusPorts([0], "1867"), AsusPorts([2, 0], "19AF0"),
                AsusPorts([2, 0], vid: "0DB0"), AsusPorts([2, 0], vendor: "Other"),
                AsusPorts([2, 0], modeCount: 18), AsusPorts([2, 0], activeMode: 19),
                AsusPorts([2, 0], directFlags: 32 | 512), AsusPorts([2, 0], controllerFlags: 8),
                AsusPorts([2, 0], controllerFlags: 2), AsusPorts([2, 0], lastName: "Addressable RGB Header 1"),
                AsusPorts([2, 0], lastName: "Custom"), AsusPorts([2, 0], lastMaximum: 240),
                AsusPorts([2, 0], lastFlags: 1), AsusPorts([2, 0], lastFlags: 62 | 8192),
                AsusPorts([2, 0], lastMatrix: true), AsusPorts([2, 0], lastMode: true),
                AsusPorts([2, 241]), AsusPorts([0, 0, 0, 0, 0]), AsusPorts([0], extraColor: true)
            }) Equal(0, OpenRgbController.Parse(bytes, 6, AsusProduct).Device.Headers.Length);
        });
        asyncTest("Explicit ASUS single-port changes verify both activation and disabling the last port", async () =>
        {
            using var peer = new HeaderPeer();
            var empty = AsusPorts([0], "1867", true);
            var active = AsusPorts([8], "1867", true);
            var id = OpenRgbController.Parse(empty, 6, AsusProduct).Device.Id;
            var enable = OpenRgbOutput.SetHeaderLengthsAsync(peer.Port, id, [new(0, 1, 0, 8)], peer.Token, AsusProduct);
            await peer.Accept(empty);
            await peer.Resize(0, 8, active);
            await peer.Accept(active);
            await enable;
            await peer.ExpectClosed();
            var disable = OpenRgbOutput.SetHeaderLengthsAsync(peer.Port, id, [new(0, 1, 8, 0)], peer.Token, AsusProduct);
            await peer.Accept(active);
            await peer.Resize(0, 0);
            await peer.Accept(AsusPorts([0], "1867", true, lastFlags: 62 | 4096));
            await disable;
            await peer.ExpectClosed();
        });
    }

    // Independent SDK 6 fixture. Only Direct's mode data is relevant.
}
