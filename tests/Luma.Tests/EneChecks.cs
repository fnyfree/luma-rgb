using System.Text;

namespace Luma.Tests;

internal static class EneChecks
{
    private sealed class Chip
    {
        public string Name = "AUDA0-E6K5-0101", Brand = "Gloway";
        public byte Size = 8;
        public readonly byte[] Data = new byte[30];
        public ushort Cursor;
        public bool Activated, Applied;
        public int Start => Name.StartsWith("DIMM_LED", StringComparison.Ordinal) ? 0x8000 : 0x8100;
        public bool WrongId, Corrupt;
        public byte Read() => Cursor switch
        {
            >= 0x1000 and <= 0x100F => Encoding.ASCII.GetBytes(Name.PadRight(16, '\0'))[Cursor - 0x1000],
            >= 0x1030 and <= 0x1035 => Encoding.ASCII.GetBytes(Brand)[Cursor - 0x1030],
            0x1C02 => Size,
            0x8020 => Activated ? (byte)1 : (byte)0,
            _ => (byte)(Data[Cursor - Start] ^ (Corrupt ? 1 : 0))
        };
    }

    // Emulate register pointer and block transfers, with independent state per DIMM.
    // This code cannot open Windows handles, a network endpoint or a physical bus.
    private sealed class Bus : IEneBus
    {
        public string Name => "Simulated";
        public readonly Dictionary<byte, Chip> Slots = new() { [0x71] = new(), [0x73] = new() };
        public readonly List<EneTransfer> Trace = [];
        public int Leases, Leaves, Disposals;
        public bool Busy;
        public Func<EneTransfer, bool>? Fails;
        private int _owner;
        public void Enter(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Busy) throw new DeviceBusyException("busy", OutputProblem.MemoryConflict);
            True(_owner == 0 && Disposals == 0);
            _owner = Environment.CurrentManagedThreadId;
            Leases++;
        }
        public void Leave()
        {
            Equal(Environment.CurrentManagedThreadId, _owner);
            _owner = 0;
            Leaves++;
        }
        public void Dispose() { True(_owner == 0); Disposals++; }
        public bool TryTransfer(EneTransfer op, out byte value)
        {
            Equal(Environment.CurrentManagedThreadId, _owner);
            Span<ulong> packed = stackalloc ulong[9];
            op.Pack(packed);
            Trace.Add(op);
            value = 0;
            if (Fails?.Invoke(op) == true || !Slots.TryGetValue(op.Address, out var c)) return false;
            switch (op.Command)
            {
                case EneCommand.Probe:
                    value = c.WrongId ? (byte)0 : (byte)(op.Register - 0xA0);
                    break;
                case EneCommand.Select: c.Cursor = op.Register; break;
                case EneCommand.Read: value = c.Read(); break;
                case EneCommand.Direct:
                    Equal(0x8020, (int)c.Cursor);
                    c.Activated = true;
                    break;
                case EneCommand.Apply:
                    True(c.Activated && c.Cursor == 0x80A0);
                    c.Applied = true;
                    break;
                case EneCommand.Pixel:
                    int offset = c.Cursor - c.Start;
                    True(offset >= 0 && offset % 3 == 0 && offset < c.Size * 3);
                    for (int i = 0; i < 3; i++) c.Data[offset + i] = (byte)(packed[4] >> (8 + i * 8));
                    break;
                default: throw new InvalidDataException();
            }
            return true;
        }
    }

    private static void Send(EneMemory output, Rgb color, string[]? excluded = null, CancellationToken token = default)
    {
        var task = output.ApplyAsync(color, excluded ?? [], token);
        True(task.IsCompletedSuccessfully);
        task.GetAwaiter().GetResult();
    }

    private static void Fails(OutputProblem problem, Action run)
    {
        try { run(); }
        catch (OutputIOException e) { Equal(problem, e.Problem); return; }
        throw new InvalidOperationException("Unexpected success.");
    }

    internal static void Register(Action<string, Action> check)
    {
        check("Shared DIMM exclusions survive split, partial re-enable and re-group without affecting other lights", () =>
        {
            string[] off = ["ene-77", "other"];
            True(ZoneSelection.Muted("ene-71", off) && !ZoneSelection.Muted("keyboard", off));
            var one = ZoneSelection.SetEnabled("ene-71", off, true);
            True(!ZoneSelection.Muted("ene-71", one) && ZoneSelection.Muted("ene-73", one));
            True(ZoneSelection.Muted("ene-77", one) && ZoneSelection.Muted("other", one));
            True(ZoneSelection.SetEnabled("ene-77", one, true).SequenceEqual(new[] { "other" }));
            True(ZoneSelection.SetEnabled("other", off, true).SequenceEqual(new[] { "ene-77" }));
            True(!ZoneSelection.Muted("ene-77", ["ene-private"]));
        });
        check("ENE uses bounded 9-cell messages, MSB-first pointers and RBG blocks", () =>
        {
            var cells = Enumerable.Repeat(ulong.MaxValue, 9).ToArray();
            new EneTransfer(0x71, EneCommand.Probe, 0xAA).Pack(cells);
            True(cells.SequenceEqual(new ulong[] { 0x71, 1, 0xAA, 2, 0, 0, 0, 0, 0 }));
            new EneTransfer(0x73, EneCommand.Select, 0x8106).Pack(cells);
            True(cells.SequenceEqual(new ulong[] { 0x73, 0, 0, 3, 0x681, 0, 0, 0, 0 }));
            new EneTransfer(0x72, EneCommand.Pixel, Color: new(1, 2, 3)).Pack(cells);
            True(cells.SequenceEqual(new ulong[] { 0x72, 0, 3, 5, 0x02030103, 0, 0, 0, 0 }));
            new EneTransfer(0x70, EneCommand.Read).Pack(cells);
            True(cells.SequenceEqual(new ulong[] { 0x70, 1, 0x81, 2, 0, 0, 0, 0, 0 }));
            foreach (var mode in new[] { EneCommand.Direct, EneCommand.Apply })
            {
                new EneTransfer(0x73, mode).Pack(cells);
                True(cells.SequenceEqual(new ulong[] { 0x73, 0, 1, 2, 1, 0, 0, 0, 0 }));
            }
            foreach (byte bad in new byte[] { 0, 0x50, 0x57, 0x4E, 0x7F, 0xFF })
                Throws<InvalidDataException>(() => new EneTransfer(bad, EneCommand.Direct).Pack(cells));
            foreach (ushort bad in new ushort[] { 0, 0x80F8, 0x80F9, 0x8010, 0x811E, 0xFFFF })
                Throws<InvalidDataException>(() => new EneTransfer(0x71, EneCommand.Select, bad).Pack(cells));
            Throws<InvalidDataException>(() => new EneTransfer(0x71, EneCommand.Probe, 0xB0).Pack(cells));
            Throws<InvalidDataException>(() => new EneTransfer(0x71, EneCommand.Read).Pack(new ulong[8]));
        });

        check("ENE recognizes known memory and rejects blind scans and unsupported layouts", () =>
        {
            var ram = new MemoryModule("Example", "kit-1", "A2", 32768, 0x22);
            True(EneMemory.CanGroup([ram, ram with { Slot = "B2" }]) && !EneMemory.CanGroup([]));
            True(!EneMemory.CanGroup([ram, ram with { Part = "other" }]));
            True(!EneMemory.CanGroup([ram with { Part = "" }]) && !EneMemory.CanGroup([ram, ram with { Megabytes = 8192 }]));
            True(!EneMemory.SupportedSlots([ram with { MemoryType = 0x18 }]));
            True(!EneMemory.SupportedSlots([ram, ram, ram, ram, ram]));
            foreach (int count in new[] { -1, 0, 5 })
            {
                var bus = new Bus();
                Fails(OutputProblem.MemoryUnsupported, () => EneMemory.Connect(bus, count, default));
                True(bus.Disposals == 1 && bus.Leases == 0 && bus.Trace.Count == 0);
            }
            foreach (var chip in new[] { new Chip { WrongId = true }, new Chip { Name = "AUMA0-E6K5-0106" },
                         new Chip { Size = 0 }, new Chip { Size = 11 }, new Chip { Brand = "Micron" } })
            {
                var bus = new Bus();
                bus.Slots.Clear();
                bus.Slots.Add(0x71, chip);
                Fails(OutputProblem.MemoryUnsupported, () => EneMemory.Connect(bus, 2, default));
                True(bus.Trace.All(x => x.IsRead || x.Command == EneCommand.Select && x.Register < 0x8000));
                if (chip.WrongId) True(bus.Trace.All(x => x.Command == EneCommand.Probe));
                True(bus.Disposals == 1 && bus.Leases == bus.Leaves);
            }
        });

        check("ENE discovery writes no color, blackout is staged before volatile direct mode", () =>
        {
            var bus = new Bus();
            foreach (var chip in bus.Slots.Values) Array.Fill(chip.Data, (byte)255);
            using var output = EneMemory.Connect(bus, 2, default);
            True(output.Devices.Count == 2 && output.Devices.All(d => d.LedCount == 8 && d.Category == DeviceClass.Memory));
            True(bus.Trace.All(x => x.IsRead || x.Command == EneCommand.Select));
            True(output.Devices.All(d => d.Command?.Read().Kind == CommandKind.None));
            bus.Trace.Clear();
            Send(output, Rgb.Black);
            True(output.Devices.All(d => d.Command!.Read() == new CommandValue(CommandKind.VerifiedBuffer, Rgb.Black)));
            True(bus.Trace.FindLastIndex(x => x.Command == EneCommand.Apply) <
                bus.Trace.FindIndex(x => x.Command == EneCommand.Read));
            foreach (var (address, chip) in bus.Slots)
            {
                var ops = bus.Trace.Where(x => x.Address == address).ToList();
                int direct = ops.FindIndex(x => x.Command == EneCommand.Direct);
                Equal(8, ops.Take(direct).Count(x => x.Command == EneCommand.Pixel && x.Color == Rgb.Black));
                True(ops.Count(x => x.Command == EneCommand.Read) >= 24);
                True(chip.Applied && chip.Data.Take(24).All(v => v == 0));
            }
            int leases = bus.Leases;
            bus.Trace.Clear();
            for (int i = 0; i < 10000; i++) Send(output, Rgb.Black);
            True(bus.Trace.Count == 0 && bus.Leases == leases && bus.Leaves == leases);
        });

        check("ENE updates only changed modules, keeps excluded ones dark and verifies power-off", () =>
        {
            var bus = new Bus();
            using var output = EneMemory.Connect(bus, 2, default);
            Send(output, Rgb.Black);
            bus.Trace.Clear();
            Send(output, new(1, 2, 3), [output.Devices[1].Id]);
            True(output.Devices[0].Command!.Read() == new CommandValue(CommandKind.Color, new Rgb(1, 2, 3)));
            True(output.Devices[1].Command!.Read() == new CommandValue(CommandKind.VerifiedBuffer, Rgb.Black));
            True(bus.Trace.Count == 16 && bus.Trace.All(x => x.Address == 0x71));
            True(bus.Slots[0x71].Data.Take(3).SequenceEqual(new byte[] { 1, 3, 2 }));
            True(bus.Slots[0x73].Data.All(v => v == 0));
            bus.Trace.Clear();
            Send(output, new(1, 2, 3));
            True(bus.Trace.Count == 16 && bus.Trace.All(x => x.Address == 0x73));
            bus.Trace.Clear();
            Send(output, Rgb.Black);
            True(bus.Trace.Count(x => x.Command == EneCommand.Read) >= 48);
            True(bus.Trace.All(x => x.Command is not (EneCommand.Apply or EneCommand.Direct)));
        });

        check("ENE blackout reaches every changed slot before readback and retries each unconfirmed buffer", () =>
        {
            var bus = new Bus();
            bus.Slots.Add(0x70, new() { Name = "DIMM_LED-0103", Size = 5 });
            bus.Slots.Add(0x72, new() { Size = 10 });
            using var output = EneMemory.Connect(bus, 4, default);
            Send(output, Rgb.White);
            bus.Trace.Clear();
            bus.Slots[0x70].Corrupt = true;
            Fails(OutputProblem.MemoryReadback, () => Send(output, Rgb.Black));
            True(bus.Slots.Values.All(chip => chip.Data.All(value => value == 0)));
            True(bus.Trace.FindLastIndex(x => x.Command == EneCommand.Pixel) <
                bus.Trace.FindIndex(x => x.Command == EneCommand.Read));
            True(output.Devices.All(d => d.Command!.Read().Color == Rgb.White));
            True(bus.Leaves == bus.Leases);
            bus.Slots[0x70].Corrupt = false;
            bus.Trace.Clear();
            Send(output, Rgb.White, ["ene-71", "ene-72"]);
            foreach (var (address, chip) in bus.Slots)
            {
                var sent = output.Devices.Single(d => d.MemoryAddress == address).Command!.Read();
                var color = address is 0x71 or 0x72 ? Rgb.Black : Rgb.White;
                True(sent == new CommandValue(CommandKind.VerifiedBuffer, color));
                True(chip.Data.Take(chip.Size * 3).All(b => b == color.R));
                True(bus.Trace.Count(x => x.Address == address && x.Command == EneCommand.Read) == chip.Size * 3);
            }
            True(bus.Leases == bus.Leaves);
        });

        check("ENE variable colors for one to four modules allocate no per-frame buffer or journal entries", () =>
        {
            for (int sticks = 1; sticks <= 4; sticks++)
            {
                var bus = new Bus();
                bus.Slots.Clear();
                for (byte i = 0; i < sticks; i++) bus.Slots.Add((byte)(0x70 + i), new() { Size = 10 });
                using var output = EneMemory.Connect(bus, sticks, default);
                Send(output, Rgb.Black);
                var enabled = Array.Empty<string>();
                string[] mute = [output.Devices[0].Id];
                void Frame(int index)
                {
                    bus.Trace.Clear();
                    Send(output, new((byte)(index & 255), 2, 33), (index & 31) == 0 ? mute : enabled);
                    True(bus.Trace.Count <= sticks * 80 && bus.Leases == bus.Leaves);
                }
                for (int i = 0; i < 128; i++) Frame(i);
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 1024; i++) Frame(i);
                Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
                Send(output, Rgb.Black);
                True(output.Devices.All(d => d.Command!.Read().Kind == CommandKind.VerifiedBuffer));
            }
        });

        check("ENE handles a partial inventory and keeps v1 and v2 addresses separate", () =>
        {
            var bus = new Bus();
            bus.Slots.Remove(0x71);
            bus.Slots[0x73] = new Chip { Name = "DIMM_LED-0103", Size = 5 };
            using var output = EneMemory.Connect(bus, 2, default);
            True(output.Devices.Count == 1 && output.Devices[0].LedCount == 5);
            Send(output, new(0, 8, 7));
            True(bus.Slots[0x73].Data[2] == 8 && bus.Slots[0x73].Data[15] == 0);
        });

        check("ENE explains unsupported chip layouts without leaking data, scanning a second group or writing to them", () =>
        {
            var bus = new Bus();
            bus.Slots[0x71].Name = "privateABCDEFG";
            using var active = EneMemory.Connect(bus, 2, default, true);
            True(active.Devices.Count == 1 && active.Skipped.Count == 1);
            Equal(SkipCause.MemoryFirmware, active.Skipped[0].Cause);
            True(active.Skipped[0].Device.ControllerFirmware == null);
            bus.Trace.Clear();
            Send(active, Rgb.Black);
            True(bus.Trace.All(x => x.Address == 0x73));

            var mismatch = new Bus();
            mismatch.Slots[0x71].Size = 9;
            mismatch.Slots[0x73].Brand = "Micron";
            mismatch.Slots.Add(0x77, new());
            try
            {
                using var ignored = EneMemory.Connect(mismatch, 2, default, true);
                throw new InvalidOperationException();
            }
            catch (OutputIOException e)
            {
                Equal(OutputProblem.MemoryUnsupported, e.Problem);
                True(e.Skipped.Count == 2 && e.Skipped[0].Device.LedCount == 9);
                Equal(SkipCause.MemoryLayout, e.Skipped[0].Cause);
                Equal(SkipCause.MemoryProtocol, e.Skipped[1].Cause);
            }
            True(mismatch.Trace.All(x => x.Address != 0x77 &&
                x.Command is EneCommand.Probe or EneCommand.Select or EneCommand.Read));
        });

        check("ENE cold-start fallback treats a shared reply as one group, never readdresses chips", () =>
        {
            var unsupported = new Bus();
            unsupported.Slots.Clear();
            unsupported.Slots.Add(0x77, new());
            Fails(OutputProblem.MemoryUnsupported, () => EneMemory.Connect(unsupported, 2, default));
            True(unsupported.Trace.All(o => o.Address != 0x77));
            var partial = new Bus();
            partial.Slots.Remove(0x71);
            partial.Slots.Add(0x77, new());
            using var split = EneMemory.Connect(partial, 2, default, allowGroup: true);
            True(partial.Trace.All(o => o.Address != 0x77));
            Send(split, Rgb.White, ["ene-77"]);
            True(partial.Slots[0x73].Data.All(b => b == 0));

            var common = new Bus();
            common.Slots.Clear();
            common.Slots.Add(0x77, new());
            using var group = EneMemory.Connect(common, 2, default, allowGroup: true);
            True(group.Devices.Count == 1 && group.Devices[0].Id == "ene-77");
            Send(group, Rgb.White, ["ene-71"]);
            True(common.Slots[0x77].Data.All(b => b == 0));
            Send(group, new(254, 128, 42));
            True(common.Slots[0x77].Data.Take(3).SequenceEqual(new byte[] { 254, 42, 128 }));
            True(common.Trace.All(op => op.Register is not (0x80F8 or 0x80F9)));
        });

        check("ENE discovery covers four slots, three firmware variants and multiple capacities", () =>
        {
            var bus = new Bus();
            bus.Slots.Add(0x70, new() { Name = "DIMM_LED-0102", Size = 5 });
            bus.Slots.Add(0x72, new() { Name = "DIMM_LED-0103", Size = 5 });
            bus.Slots[0x73].Size = 10;
            using var output = EneMemory.Connect(bus, 4, default, true);
            True(output.Devices.Select(d => d.LedCount).SequenceEqual(new[] { 5, 8, 5, 10 }));
            True(bus.Trace.All(op => op.Address != 0x77));
            Send(output, new(4, 20, 10));
            True(bus.Slots.Values.All(c => c.Applied && c.Data[c.Size * 3 - 1] == 20));
            Send(output, Rgb.Black);
            True(bus.Slots.Values.All(c => c.Data.All(v => v == 0)));
        });

        check("ENE bus contention, cancellation and discovery failure always release ownership", () =>
        {
            var busy = new Bus { Busy = true };
            Throws<DeviceBusyException>(() => EneMemory.Connect(busy, 2, default));
            True(busy.Disposals == 1 && busy.Leaves == 0);
            var fault = new Bus { Fails = op => op.Command == EneCommand.Read };
            Fails(OutputProblem.MemoryBus, () => EneMemory.Connect(fault, 2, default));
            True(fault.Disposals == 1 && fault.Leaves == 1 && fault.Leases == 1);
            var bus = new Bus();
            var output = EneMemory.Connect(bus, 2, default);
            using var stop = new CancellationTokenSource();
            bus.Fails = op => { if (op.Command == EneCommand.Pixel) stop.Cancel(); return false; };
            Throws<OperationCanceledException>(() => Send(output, Rgb.Black, token: stop.Token));
            True(bus.Leaves == bus.Leases && bus.Slots.Values.All(c => !c.Activated));
            output.Dispose();
            output.Dispose();
            Equal(1, bus.Disposals);
            Throws<ObjectDisposedException>(() => Send(output, Rgb.Black));
        });

        check("ENE fails closed on transfer/readback errors and retries the unfinished target", () =>
        {
            var bus = new Bus();
            using var output = EneMemory.Connect(bus, 2, default);
            bus.Fails = op => op.Command == EneCommand.Pixel;
            Fails(OutputProblem.MemoryBus, () => Send(output, Rgb.Black));
            True(!bus.Slots[0x71].Activated);
            bus.Fails = null;
            bus.Slots[0x71].Corrupt = true;
            Fails(OutputProblem.MemoryReadback, () => Send(output, Rgb.Black));
            True(output.Devices[0].Command!.Read().Kind == CommandKind.None);
            bus.Slots[0x71].Corrupt = false;
            bus.Trace.Clear();
            Send(output, Rgb.Black);
            True(bus.Trace.Count(x => x.Command == EneCommand.Pixel) == 16 && bus.Leaves == bus.Leases);
        });
    }
}
