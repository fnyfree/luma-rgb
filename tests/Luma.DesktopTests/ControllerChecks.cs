using System.IO;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

// Only in-memory transports. In particular, never call a production Connect
// method, inspect real HID paths, open an SDK or read the user's inventory.
internal static class ControllerChecks
{
    private const string Board = "MPG B850 EDGE TI WIFI (MS-7E62)";
    private static readonly Rgb Color = new(0xA3, 0x14, 0x57);
    private static readonly HidShape Valid = new HidShape(0xFF00, 1, 64, 64, 761)
        { Fields = HidFields.From(761, [(0x50, 8, 289), (0x51, 8, 726), (0xB0, 8, 760)]) };
    private static readonly OutputFactory.EnvironmentState Clear = new(false, false, false, false, false);

    internal sealed class MysticPort : MysticOutput.IPort
    {
        public HidShape Shape { get; init; } = Valid;
        internal readonly List<byte[]> Writes = [];
        internal int Reads;
        internal bool Closed;
        internal byte Mode = 9, Count = 120;
        internal bool Empty, BadId, Fail;
        public void CancelFeature() { }
        public void ReadLayout(byte[] data)
        {
            if (data.Length != 761 || data[0] != 0x50 || data.AsSpan(1).IndexOfAnyExcept((byte)0) >= 0)
                throw new Exception("Unexpected layout request");
            Reads++;
            if (BadId) data[0] = 0x52;
            if (Empty) return;
            for (int row = 0; row < 5; row++)
            {
                data[1 + row * 16] = Mode;
                data[15 + row * 16] = 0x15;
                data[16 + row * 16] = row switch { 0 => Count, 1 => 0, 2 => 240, 3 => 32, _ => 30 };
            }
        }
        public void SendPixels(byte[] packet)
        {
            if (packet.Length != 761 || packet[0] != 0x51) throw new Exception("Unexpected MSI write");
            if (Fail) throw new IOException();
            Writes.Add((byte[])packet.Clone());
        }
        public void Dispose() => Closed = true;
    }

    internal sealed class Pipe(Func<byte[], byte[]> response) : Stream
    {
        internal readonly List<byte[]> Sent = [];
        internal bool Closed;
        internal int ShortAt = -1;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(Closed, this);
            Sent.Add(buffer.ToArray());
            return ValueTask.CompletedTask;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] data = response(Sent[^1]);
            data.AsMemory().CopyTo(buffer);
            return ValueTask.FromResult(data.Length - (Sent.Count == ShortAt ? 1 : 0));
        }
        protected override void Dispose(bool disposing) { Closed = true; base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class Clock : TimeProvider
    {
        internal int Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private static void Write(ILightOutput output, Rgb color, string[]? muted = null, CancellationToken token = default) =>
        output.ApplyAsync(color, muted ?? [], token).AsTask().GetAwaiter().GetResult();

    internal static void Run(Action<bool, string> check)
    {
        var defaults = new Preferences();
        var msi = defaults.SetUsb(UsbLighting.Mystic, true);
        var current = msi.SetUsb(UsbLighting.Corsair, true);
        var merged = PanelHost.Merge(current, msi, msi.SetUsb(UsbLighting.Nzxt, true));
        check(defaults.DirectUsb == UsbLighting.None && msi.MysticEnabled && msi.ReserveMsiForSdk == true &&
            !msi.SetUsb(UsbLighting.Mystic, false).MysticEnabled &&
            msi.SetUsb(UsbLighting.Mystic, false).PreserveMsiBoard == true &&
            !(msi with { PreserveMsiBoard = true }).MysticEnabled &&
            merged.DirectUsb == (UsbLighting.Mystic | UsbLighting.Corsair | UsbLighting.Nzxt),
            "direct USB is opt-in, panel changes merge independently and vendor reservation wins");
        // Every unassigned bit must fail, even alongside a known opt-in.
        for (int i = 11; i < 32; i++)
            Reject<InvalidDataException>(() => (defaults with { DirectUsb = UsbLighting.Nzxt | (UsbLighting)(1 << i) }).Validate());
        Reject<InvalidDataException>(() => (defaults with { CorsairLeds = 205 }).Validate());
        foreach (var kind in Enum.GetValues<OutputKind>())
        {
            var test = defaults with { Output = kind };
            if (Luma.Windows.Pages.DevicesPage.OutputOptions().Contains(kind)) test.Validate();
            else
            {
                Reject<InvalidDataException>(() => test.Validate());
                if (Luma.Windows.Pages.DevicesPage.OutputOptions(true).Contains(kind))
                    throw new Exception("Packaged UI exposes a private adapter");
            }
        }
        check(!Luma.Windows.Pages.DevicesPage.OutputOptions().Any(k => k is OutputKind.Mystic or
            OutputKind.Nzxt or OutputKind.Kraken or OutputKind.Corsair or OutputKind.Polychrome or OutputKind.Chroma or OutputKind.Logitech or
            OutputKind.UniHub or OutputKind.Wooting or OutputKind.Keychron),
            "Auto-only extensions cannot be selected directly in the user interface or persisted output field");

        var examples = new (string Pair, OutputKind Kind, UsbLighting Flag, string Vendor)[]
        {
            ("0DB0&PID_0076", OutputKind.Mystic, UsbLighting.Mystic, "LEDKeeper2.exe"),
            ("1E71&PID_2001", OutputKind.Nzxt, UsbLighting.Nzxt, "NZXT CAM.exe"),
            ("1E71&PID_2007", OutputKind.Kraken, UsbLighting.Kraken, "NZXT CAM.exe"),
            ("26CE&PID_01A2", OutputKind.Polychrome, UsbLighting.Polychrome, "AsrPolychromeRGB.exe"),
            ("1532&PID_0241&MI_02", OutputKind.Chroma, UsbLighting.Chroma, "Razer Synapse.exe"),
            ("046D&PID_C08B&MI_01", OutputKind.Logitech, UsbLighting.Logitech, "lghub_agent.exe"),
            ("31E3&PID_1401&MI_02", OutputKind.Wooting, UsbLighting.Wooting, "Wootility.exe"),
            ("3434&PID_0310&MI_01", OutputKind.Keychron, UsbLighting.Keychron, "VIA.exe"),
            ("0CF2&PID_A105&MI_01", OutputKind.UniHub, UsbLighting.UniHub, "L-Connect 3.exe"),
            ("1B1C&PID_0C10", OutputKind.Corsair, UsbLighting.Corsair, "iCUE.exe")
        };
        var unsafeScans = new List<string>();
        foreach (var (pair, kind, flag, app) in examples)
        {
            string path = $@"\\?\hid#vid_{pair}#not-for-logs";
            var selected = defaults.SetUsb(flag, true);
            if (flag == UsbLighting.UniHub) selected = selected with { UniFans = new(3, 0, 0, 0) };
            selected.Validate();
            var mask = LightingPort.Requested(selected, Board);
            var apps = new ControllerSnapshot.Matches();
            apps.Add(app, 42);
            var env = Clear with { MysticLight = apps.Apps.MysticLight, OtherUsb = apps.Apps.OtherUsb,
                OtherMemory = apps.Apps.OtherMemory };
            // A temporary engine probes more than the native opt-in. A reserved
            // MSI board is the exception, as its detectors can be disabled.
            if (kind != OutputKind.Mystic)
            {
                foreach (bool? preserve in new bool?[] { null, false, true })
                {
                    try { HardwareEngine.ScanPolicy(env, preserve); unsafeScans.Add(kind.ToString()); }
                    catch (DeviceBusyException) { }
                }
            }
            check(mask == kind.ClaimedBy() && mask != UsbOwner.None &&
                LightingPort.Present([path], mask) == mask && LightingPort.Present([path], UsbOwner.None) == 0 &&
                LampOutput.Claimed(path, mask) && !LampOutput.Claimed(path, ~mask) &&
                OutputFactory.ExtensionConflict(kind, env) != null && OutputFactory.ExtensionConflict(kind, Clear) == null &&
                OutputFactory.Automatic(Clear, false, true, true, memory: true, extensions: mask).Kinds.Contains(kind) &&
                OutputFactory.Automatic(Clear with { OpenRgb = true }, false, true, true, extensions: mask)
                    .Kinds.SequenceEqual([OutputKind.OpenRgb]) &&
                !OutputFactory.Automatic(Clear with { Signal = true }, false, true, true, extensions: mask).Kinds.Any(),
                $"{kind} checks model, opt-in, LampArray exclusion, vendor conflict and SDK handover");
        }
        check(unsafeScans.Count == 0,
            "optional engine refuses conflicting USB scans regardless of MSI policy" +
            (unsafeScans.Count == 0 ? "" : " (allowed: " + string.Join(", ", unsafeScans.Distinct()) + ")"));
        Reject<DeviceBusyException>(() => HardwareEngine.ScanPolicy(Clear with { OtherMemory = true }, null));
        Reject<DeviceBusyException>(() => HardwareEngine.ScanPolicy(Clear with { OtherUsb = UsbOwner.Corsair }, true));
        check(LightingPort.Requested(msi, "unknown (MS-7E62)") == 0 &&
            LightingPort.Owner(new UsbModel(0x1E71, 0x2011)) == 0 &&
            LightingPort.Owner(new UsbModel(0x1B1C, 0x0C1E)) == 0 &&
            LightingPort.Owner(new UsbModel(0x26CE, 0x01A3)) == 0,
            "shared PIDs and unverified protocol revisions do not enter native routes");
        CheckMsi(check);
        CheckAllFamilies(check);
        CheckNzxt(check);
        CheckKraken(check);
        CheckPolychrome(check);
        CheckCorsair(check);
        SteelChecks.Run(check);
        ChromaChecks.Run(check);
        CheckLogitech(check);
        RadeonChecks.Run(check);
        ThermalChecks.Run(check);
        Task.Run(() => MatrixChecks.Run(check)).GetAwaiter().GetResult();
        Task.Run(() => KeychronChecks.Run(check)).GetAwaiter().GetResult();
        Task.Run(() => WledChecks.Run(check)).GetAwaiter().GetResult();
        foreach (var (app, reserve) in new (string, bool)[]
        {
            ("iCUE.exe", true), ("AsrPolychromeRGB.exe", true), ("Corsair.Service.exe", true),
            ("liquidctl.exe", false), ("NZXT CAM.exe", false), ("Corsair.Service.CpuIdRemote64.exe", false)
        })
        {
            var running = new ControllerSnapshot.Matches();
            running.Add(app, 7);
            check(OutputFactory.MemoryConflict(Clear with { OtherMemory = running.Apps.OtherMemory }, false) == reserve,
                $"memory conflict policy for {app} stays separate from USB reservations");
        }
        Task.Run(() => Mixed(check)).GetAwaiter().GetResult();
        Task.Run(() => RoutingChecks.Run(check)).GetAwaiter().GetResult();
    }

    private sealed class MixedFactory : IOutputFactory, IOutputPlanner
    {
        internal readonly MysticPort Msi = new();
        internal readonly Pipe Nzxt = new(NzxtReply), Asrock = new(PolyReply), Corsair = new(NodeReply);
        internal readonly TaskCompletionSource Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Conflict(OutputKind kind) => null;
        public OutputPlan Plan(Preferences settings, bool refresh) => OutputFactory.Automatic(Clear,
            false, false, false, extensions: LightingPort.Requested(settings, Board));

        public async Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken token)
        {
            switch (settings.Output)
            {
                case OutputKind.Mystic:
                    return MysticOutput.Handshake(Board, Msi, token);
                case OutputKind.Polychrome:
                    return await PolychromeOutput.HandshakeAsync(0x01A2, Asrock, token);
                case OutputKind.Corsair:
                    return await CorsairOutput.HandshakeAsync(0x0C10, settings.CorsairLeds, Corsair, new Clock(), token);
                case OutputKind.Nzxt:
                    Entered.TrySetResult();
                    await Hold.Task.WaitAsync(token);
                    return await NzxtOutput.HandshakeAsync(0x2001, Nzxt, token);
                default: throw new Exception("Unexpected hardware request");
            }
        }
    }

    private static async Task Mixed(Action<bool, string> check)
    {
        var settings = new Preferences { DirectUsb = UsbLighting.Mystic | UsbLighting.Polychrome |
            UsbLighting.Corsair | UsbLighting.Nzxt };
        var factory = new MixedFactory();
        var report = DeviceReport.Searching;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task WaitFor(int zones, Rgb value)
        {
            while (true)
            {
                var snapshot = Volatile.Read(ref report);
                if (snapshot.State == ConnectionState.Ready && snapshot.Devices.Count == zones &&
                    snapshot.Devices.All(d => d.Command?.Read() == new CommandValue(CommandKind.Color, value))) return;
                await Task.Delay(2, limit.Token);
            }
        }
        await using (var router = new OutputRouter(factory, r => Volatile.Write(ref report, r)))
        {
            router.Send(settings, Rgb.Black);
            await factory.Entered.Task.WaitAsync(limit.Token);
            await WaitFor(7, Rgb.Black);
            router.Send(settings, Color);
            await WaitFor(7, Color);
            check(Volatile.Read(ref report).Sources.Count(s => s.State == ConnectionState.Ready) == 3,
                "a blocked HUE handshake does not prevent the other three controllers changing color");
            factory.Msi.Fail = true;
            router.Send(settings, Rgb.Black);
            await WaitFor(4, Rgb.Black);
            check(Volatile.Read(ref report).Sources.Any(s => s.Kind == OutputKind.Mystic && s.Fault?.Stage == OutputStage.Write)
                && factory.Msi.Closed, "a failed MSI write closes that transport and the other buses still black out");
            factory.Hold.TrySetResult();
            await WaitFor(6, Rgb.Black);
        }
        check(factory.Asrock.Closed && factory.Corsair.Closed && factory.Nzxt.Closed &&
            factory.Nzxt.Sent.Count == 4 && factory.Nzxt.Sent.Skip(1).Take(2).All(p => p.AsSpan(4).IndexOfAnyExcept((byte)0) < 0),
            "delayed discovery receives only final blackout and every simulated handle is released");
    }

    private static void CheckMsi(Action<bool, string> check)
    {
        foreach (var bad in new[] { Valid with { Error = 5 }, Valid with { Page = 1 }, Valid with { Input = 65 },
            Valid with { Usage = 2 }, Valid with { Feature = 727 }, Valid with { Fields = null },
            Valid with { Fields = HidFields.From(761, [(0x50, 8, 289), (0xB1, 8, 760)]) },
            Valid with { Fields = HidFields.From(761, [(0x50, 8, 289), (0x51, 8, 726), (0x51, 8, 726)]) },
            Valid with { Fields = HidFields.From(761, [(0x50, 8, 289), (0x51, 8, 726), (0x52, 8, 184)]) } })
        {
            var hid = new MysticPort { Shape = bad };
            Reject<OutputIOException>(() => MysticOutput.Handshake(Board, hid, default));
            if (!hid.Closed || hid.Reads != 0 || hid.Writes.Count != 0) throw new Exception("Descriptor guard");
        }
        foreach (var bad in new[] { new MysticPort { Mode = 2 }, new MysticPort { Empty = true },
            new MysticPort { Count = 241 }, new MysticPort { BadId = true } })
        {
            Reject<OutputIOException>(() => MysticOutput.Handshake(Board, bad, default));
            if (!bad.Closed || bad.Reads != 1 || bad.Writes.Count != 0) throw new Exception("Layout guard");
        }
        var port = new MysticPort();
        using var board = MysticOutput.Handshake(Board, port, default);
        check(port.Reads == 1 && port.Writes.Count == 0 && board.Devices.Select(d => d.LedCount)
            .SequenceEqual([120, 240, 32]), "MS-7E62 reads existing lengths, never probes with black and skips the empty header");
        Write(board, Color);
        Write(board, Color);
        check(port.Writes.Count == 3 && port.Writes[0].AsSpan(0, 10).SequenceEqual(new byte[]
            { 0x51, 9, 4, 0, 0, 0, 120, 0xA3, 0x14, 0x57 }) && port.Writes[1][3] == 2 && port.Writes[2][2] == 8 &&
            port.Writes.All(p => p.AsSpan(7 + p[6] * 3).IndexOfAnyExcept((byte)0) < 0 &&
                p[7 + p[6] * 3 - 1] == 0x57), "MSI sends transient RGB only, clears padding and suppresses duplicates");
        Write(board, Color, [board.Devices[0].Id]);
        Write(board, Rgb.Black);
        check(port.Writes.Count == 6 && port.Writes.Skip(3).All(p => p.AsSpan(7).IndexOfAnyExcept((byte)0) < 0),
            "MSI individual and full blackout touch each active zone once");
        port.Fail = true;
        Reject<IOException>(() => Write(board, Color));
        port.Fail = false;
        Write(board, Color);
        check(port.Writes.Count == 9, "MSI transfer failure never caches an unconfirmed color");
        var shield = new MysticPort();
        using var five = MysticOutput.Handshake("MPG X870E EDGE TI WIFI (MS-7E59)", shield, default);
        Write(five, Rgb.Black);
        check(shield.Writes[^1][2] == 6 && shield.Writes[^1][6] == 10 && shield.Writes.Count == 4,
            "the five-zone model includes its fixed IO shield and only configured headers");
    }

    private static void CheckLogitech(Action<bool, string> check)
    {
        var shape = new HidShape(0xFF00, 2, 20, 20);
        check(HidProfile.Logitech.Matches(shape) && !HidProfile.Logitech.Matches(shape with { Input = 7 }) &&
            !HidProfile.Logitech.Matches(shape with { Page = 1 }) && !HidProfile.Logitech.Matches(shape with { Usage = 1 }) &&
            !LogitechProtocol.Supported(0xC52B) && !LogitechProtocol.Supported(0x407F) &&
            !LogitechProtocol.Supported(0xC534), "Logitech receivers, short commands and mouse input never enter HID++ lighting");
        foreach (bool modern in new[] { true, false })
        {
            bool reject = false;
            byte[] Reply(byte[] request)
            {
                if (request.Length != 20 || request[0] != 0x11 || request[1] != 0xFF || (request[3] & 15) == 0)
                    throw new Exception("Invalid HID++ report");
                var reply = request.ToArray();
                int function = request[3] >> 4;
                if (request[2] == 0)
                {
                    if (function != 0 || request[4] != 0x80 || request[5] is not (0x70 or 0x71))
                        throw new Exception("Unexpected root request");
                    reply[4] = (byte)(modern || request[5] == 0x70 ? 0x13 : 0);
                }
                else if (request[2] != 0x13) throw new Exception("Wrong feature index");
                else if (function == (modern ? 1 : 3))
                {
                    if (request.AsSpan(10).IndexOfAnyExcept((byte)0) >= 0)
                        throw new Exception("Persistent operation");
                    if (reject)
                    {
                        reply[2] = 255; reply[3] = 0x13; reply[4] = request[3];
                    }
                }
                else if (function == 0 && (!modern || request[4] == 255))
                    reply[modern ? 6 : 4] = 2;
                else if (modern ? request[5] == 255 && function == 0 : function == 1)
                    reply[modern ? 8 : 7] = 3;
                else if (function == (modern ? 0 : 2))
                {
                    reply[6] = 0;
                    reply[7] = (byte)(request[5] == request[4] + 1 ? 1 : 7);
                }
                else throw new Exception("Unexpected HID++ command");
                return reply;
            }

            var port = new Pipe(Reply);
            using var mouse = LogitechOutput.HandshakeAsync(0xC08B, port, default).GetAwaiter().GetResult();
            int before = port.Sent.Count;
            check(mouse.Devices.Count == 2 && before == (modern ? 9 : 10) &&
                port.Sent[0].AsSpan(0, 6).SequenceEqual(Convert.FromHexString("11FF00018071")) &&
                port.Sent.All(p => p[3] >> 4 != (modern ? 1 : 3) && (p[3] >> 4) <= 2),
                $"HID++ 807{(modern ? 1 : 0)} discovers two independent static effect indices without changing SW control");
            Write(mouse, Color);
            Write(mouse, Color);
            check(port.Sent.Count == before + 2 &&
                port.Sent[before].AsSpan(4, 6).SequenceEqual(new byte[] { 0, 1, 163, 20, 87, 2 }) &&
                port.Sent[before + 1].AsSpan(4, 6).SequenceEqual(new byte[] { 1, 2, 163, 20, 87, 2 }) &&
                port.Sent[before][3] != port.Sent[before + 1][3] && port.Sent[before][3] >> 4 == (modern ? 1 : 3),
                "HID++ uses reported indices, per-request tags, temporary RGB and no duplicate frames");
            Write(mouse, Color, [mouse.Devices[0].Id]);
            Write(mouse, Rgb.Black);
            check(port.Sent.Count == before + 4 &&
                port.Sent.TakeLast(2).All(p => p.AsSpan(6, 3).IndexOfAnyExcept((byte)0) < 0 && p[16] == 0),
                "individual and full blackouts touch only changed zones without flash writes");
            reject = true;
            Reject<OutputIOException>(() => Write(mouse, Color));
            check(mouse.Devices[0].Command?.Read().Color == Rgb.Black && port.Sent.Count == before + 5,
                "HID++ error status aborts the rest of the frame without changing confirmed state");
            var stale = new Pipe(req => { var back = Reply(req); back[3] ^= 1; return back; });
            Reject<OutputIOException>(() => LogitechOutput.HandshakeAsync(0xC08B, stale, default).GetAwaiter().GetResult());
            check(stale.Closed && stale.Sent.Count == 1, "unrelated HID++ replies cannot authorize a color update");
            var bad = new Pipe(req => { var back = Reply(req); if (req[2] == 0x13) back[modern ? 6 : 4] = 9; return back; });
            Reject<OutputIOException>(() => LogitechOutput.HandshakeAsync(0xC08B, bad, default).GetAwaiter().GetResult());
            check(bad.Closed && bad.Sent.Count == (modern ? 2 : 3), "HID++ zone limits stop malformed discovery early");
        }
    }

    private static void CheckAllFamilies(Action<bool, string> check)
    {
        var all = Enum.GetValues<UsbLighting>().Aggregate(UsbLighting.None, (set, flag) => set | flag);
        int checkedMasks = 0;
        for (int subset = (int)all; ; subset = (subset - 1) & (int)all)
        {
            var settings = new Preferences { DirectUsb = (UsbLighting)subset, UniFans = new(0, 0, 3, 0) };
            var mask = LightingPort.Requested(settings, Board);
            var plan = OutputFactory.Automatic(Clear, false, false, true, extensions: mask);
            var expected = new HashSet<OutputKind> { OutputKind.Windows };
            foreach (var (flag, kind) in LightingPort.Independent)
                if ((settings.DirectUsb & flag) != 0) expected.Add(kind);
            if (settings.MysticEnabled) expected.Add(OutputKind.Mystic);
            if ((settings.DirectUsb & UsbLighting.SteelExtra) != 0) expected.Add(OutputKind.SteelSeries);
            if (!expected.SetEquals(plan.Kinds) || expected.Count != plan.Kinds.Length || plan.LampOwners != mask ||
                !OutputFactory.Automatic(Clear with { OpenRgb = true }, false, false, true,
                    extensions: mask, wled: true).Kinds.SequenceEqual([OutputKind.OpenRgb]) ||
                OutputFactory.Automatic(Clear with { Signal = true }, false, false, true,
                    extensions: mask, wled: true).Kinds.Length != 0)
                throw new Exception($"Invalid writer selection for mask {subset}");
            checkedMasks++;
            if (subset == 0) break;
        }
        check(checkedMasks == 2048, "2048 permission combinations route only the requested writers and honor SDK exclusivity");
    }

    private static byte[] NzxtReply(byte[] data)
    {
        if (data.Length != 64 || data[0] != 0x20 || data[1] != 3) throw new Exception("NZXT query");
        byte[] reply = new byte[64];
        reply[0] = 0x21;
        reply[1] = 3;
        reply[14] = 4;
        reply[15] = 4;
        reply[16] = 0x0B;
        reply[27] = 6;
        return reply;
    }

    private static void CheckNzxt(Action<bool, string> check)
    {
        var bus = new Pipe(NzxtReply);
        using var device = NzxtOutput.HandshakeAsync(0x2001, bus, default).GetAwaiter().GetResult();
        check(device.Devices.Select(d => d.LedCount).SequenceEqual([18, 6]) && bus.Sent.Count == 1,
            "HUE 2 reads only lighting info and leaves empty channels alone");
        Write(device, Color);
        Write(device, Color);
        check(bus.Sent.Count == 4 && bus.Sent[1].AsSpan(0, 7).SequenceEqual(new byte[] { 0x22, 16, 5, 0, 20, 163, 87 }) &&
            bus.Sent[2][1] == 17 && bus.Sent[2][63] == 87 && bus.Sent[3][1] == 0xA0 && bus.Sent[3][2] == 5,
            "HUE 2 coalesces identical colors across ports in two GRB banks and one apply");
        Write(device, Color, [device.Devices[1].Id]);
        Write(device, Rgb.Black);
        check(bus.Sent.Count == 10 && bus.Sent[4][2] == 4 && bus.Sent[7][2] == 1 &&
            bus.Sent[7].AsSpan(4).IndexOfAnyExcept((byte)0) < 0 &&
            bus.Sent.Skip(1).All(p => p[0] == 0x22 && p[1] is 16 or 17 or 160), "HUE 2 mutes only changed channels, no fan commands");
        var bad = new Pipe(data => { var r = NzxtReply(data); r[15] = 255; return r; });
        Reject<OutputIOException>(() => NzxtOutput.HandshakeAsync(0x2001, bad, default).GetAwaiter().GetResult());
        check(bad.Closed && bad.Sent.Count == 1, "HUE 2 unknown accessories veto output");
        foreach (int count in new[] { 2, 4, 6 })
        {
            byte[] reply = NzxtReply([0x20, 3, .. new byte[62]]);
            reply[14] = (byte)count;
            reply[15] = reply[16] = reply[17] = 0x15;
            ushort model = (ushort)(count == 4 ? 0x2001 : count == 2 ? 0x2009 : 0x2020);
            Reject<OutputIOException>(() => NzxtProtocol.Parse(model, reply));
        }
    }

    private static void CheckKraken(Action<bool, string> check)
    {
        static byte[] Layout(byte[] data, bool ring, bool strip, int ports)
        {
            var result = NzxtReply(data);
            result.AsSpan(14).Clear();
            result[14] = (byte)ports;
            if (strip) result[15] = 4;
            if (ring) { result[21] = 0x10; result[27] = 0x11; }
            return result;
        }
        foreach (ushort pid in new ushort[] { 0x2007, 0x2014 })
        {
            bool strip = pid == 0x2014;
            var bus = new Pipe(data => Layout(data, true, strip, 3));
            using var cooler = NzxtOutput.HandshakeAsync(pid, bus, default).GetAwaiter().GetResult();
            check(bus.Sent.Count == 1 && cooler.Devices.Select(d => d.LedCount).SequenceEqual(strip
                ? new[] { 10, 8, 1 } : new[] { 8, 1 }) && cooler.Devices[^1].Category == DeviceClass.Cooler,
                $"Kraken {pid:X4} confirms its 8 LED ring and single logo separately");
            Write(cooler, Color);
            Write(cooler, Color);
            Write(cooler, Color, [cooler.Devices[^1].Id]);
            Write(cooler, Rgb.Black);
            int mask = strip ? 7 : 6;
            check(bus.Sent.Count == 10 && bus.Sent[1][2] == mask && bus.Sent[4][2] == 4 &&
                bus.Sent[7][2] == (mask & ~4) && bus.Sent[4].AsSpan(4).IndexOfAnyExcept((byte)0) < 0 &&
                bus.Sent[3].AsSpan(0, 16).SequenceEqual(new byte[]
                    { 0x22, 0xA0, (byte)mask, 0, 1, 0, 0, 8, 0, 0, 128, 0, 50, 0, 0, 1 }) &&
                bus.Sent.Skip(1).All(p => p[0] == 0x22 && p[1] is 16 or 17 or 160),
                "Kraken X3 skips identical frames, mutes only logo and never issues pump or LCD commands");
        }
        foreach (ushort pid in new ushort[] { 0x3008, 0x2012, 0x2021, 0x2009 })
        {
            int count = pid == 0x3008 ? 1 : pid == 0x2009 ? 2 : 3;
            var bus = new Pipe(data => Layout(data, false, true, count));
            using var strip = NzxtOutput.HandshakeAsync(pid, bus, default).GetAwaiter().GetResult();
            Write(strip, Color);
            check(strip.Devices.Single().Category == DeviceClass.Strip && bus.Sent.Count == 4 &&
                bus.Sent[3][7] == (pid == 0x2009 ? 0 : 8) && bus.Sent[3][10] == (pid == 0x2009 ? 100 : 128),
                $"NZXT {pid:X4} uses its own commit format and only the configured external channel");
        }
        foreach (var bad in new Action<byte[]>[]
        {
            r => r[21] = 0x11, r => r[27] = 0, r => r[28] = 1, r => r[15] = 0x10, r => r[14] = 2
        })
        {
            var bus = new Pipe(data => { var r = Layout(data, true, false, 3); bad(r); return r; });
            Reject<OutputIOException>(() => NzxtOutput.HandshakeAsync(0x2007, bus, default).GetAwaiter().GetResult());
            check(bus.Closed && bus.Sent.Count == 1, "invalid Kraken layout cannot receive lighting data");
        }
        Reject<ArgumentException>(() => NzxtProtocol.Apply(new byte[64], 2, 0x3008));
        var opts = new Preferences { DirectUsb = UsbLighting.Nzxt | UsbLighting.Kraken };
        var both = LightingPort.Requested(opts, "");
        var names = new[] { @"\\?\hid#vid_1e71&pid_2007#ring", @"\\?\hid#vid_1e71&pid_2001#hub" };
        check(both == (UsbOwner.Nzxt | UsbOwner.Kraken) && LightingPort.Present(names, both) == both &&
            LightingPort.Present(names.Take(1), UsbOwner.Nzxt) == UsbOwner.None &&
            LightingPort.Present(names.Skip(1), UsbOwner.Kraken) == UsbOwner.None,
            "Kraken and HUE 2 have independent leases and can coexist without broadening a previous opt-in");
    }

    private static byte[] PolyReply(byte[] request)
    {
        if (request.Length != 65 || request[0] != 0 || request[1] is not (0x10 or 0x11 or 0x14))
            throw new Exception("Unexpected ASRock command");
        byte[] packet = new byte[65];
        if (request[1] == 0x11) { packet[4] = request[3]; packet[5] = 1; }
        if (request[1] != 0x14) return packet;
        switch (request[3])
        {
            case 1: packet[5] = 0x0F; break;
            case 2: packet[5] = 0x1E; packet[7] = 36; packet[8] = 100; break;
            case 3: packet[5] = 8; break;
            default: throw new Exception("Table");
        }
        return packet;
    }

    private static void CheckPolychrome(Action<bool, string> check)
    {
        var bus = new Pipe(PolyReply);
        using var device = PolychromeOutput.HandshakeAsync(0x01A2, bus, default).GetAwaiter().GetResult();
        check(bus.Sent.Count == 5 && bus.Sent.All(p => p[1] is 0x11 or 0x14) &&
            device.Devices.Select(d => d.LedCount).SequenceEqual([36, 100]),
            "ASRock reads tables, preserves swap and verifies only the advertised live zones");
        Write(device, Color);
        Write(device, Color);
        check(bus.Sent.Count == 7 && bus.Sent[5].AsSpan(3, 5).SequenceEqual(new byte[] { 2, 1, 20, 163, 87 }) &&
            bus.Sent[6].AsSpan(3, 5).SequenceEqual(new byte[] { 3, 1, 163, 20, 87 }),
            "ASRock preserves per-zone GRB and RGB without committing configuration");
        Write(device, Rgb.Black);
        check(bus.Sent.Count == 9 && bus.Sent.Skip(7).All(p => p[1] == 16 && p.AsSpan(4, 4).IndexOfAnyExcept((byte)0) < 0),
            "ASRock sends nonpersistent off per port");
        var bad = new Pipe(PolyReply) { ShortAt = 4 };
        Reject<OutputIOException>(() => PolychromeOutput.HandshakeAsync(0x01A6, bad, default).GetAwaiter().GetResult());
        check(bad.Closed && bad.Sent.All(p => p[1] != 16), "ASRock rejects an incomplete zone response before any output");
    }

    private static byte[] NodeReply(byte[] data)
    {
        if (data.Length != 65 || data[0] != 0 || data[1] is not (2 or 0x38 or 0x32 or 0x33))
            throw new Exception("Unexpected Corsair command");
        byte[] reply = new byte[17];
        if (data[1] == 2) { reply[3] = 9; reply[4] = 212; }
        return reply;
    }

    private static void CheckCorsair(Action<bool, string> check)
    {
        var bus = new Pipe(NodeReply);
        var clock = new Clock();
        using var device = CorsairOutput.HandshakeAsync(0x0C10, 51, bus, clock, default).GetAwaiter().GetResult();
        check(bus.Sent.Count == 1 && bus.Sent[0][1] == 2 && device.Devices.Count == 2 &&
            device.Devices[0].ControllerFirmware == "0.9.212", "Commander Pro reads firmware only before first color");
        Write(device, Color);
        Write(device, Color);
        check(bus.Sent.Count == 16 && bus.Sent[1][1] == 0x38 && bus.Sent[1][3] == 2 &&
            bus.Sent[2][1] == 0x32 && bus.Sent[2][4] == 50 &&
            bus.Sent[2].AsSpan(6, 50).IndexOfAnyExcept(Color.R) < 0 &&
            bus.Sent[5][3] == 50 && bus.Sent[5][4] == 1 && bus.Sent[5][7] == 0 &&
            bus.Sent[7][5] == 2 && bus.Sent[7][6] == Color.B && bus.Sent[^1][1] == 0x33,
            "Corsair packs RGB planes at the 50-pixel boundary and latches both ports once");
        clock.Seconds = 4;
        check(device.NeedsWrite, "Corsair reuses the global heartbeat for keepalive");
        Write(device, Color);
        check(bus.Sent.Count == 17 && !device.NeedsWrite && bus.Sent[^1][1] == 0x33,
            "an unchanged Corsair frame sends a single keepalive");
        Write(device, Color, [device.Devices[0].Id]);
        Write(device, Rgb.Black);
        check(bus.Sent.Count == 31 && bus.Sent[17][2] == 0 && bus.Sent[24][2] == 1 &&
            bus.Sent.Skip(17).Where(p => p[1] == 0x32).All(p => p.AsSpan(6).IndexOfAnyExcept((byte)0) < 0),
            "Corsair partial and final blackout never resend the other dark channel");
        var bad = new Pipe(NodeReply) { ShortAt = 1 };
        Reject<OutputIOException>(() => CorsairOutput.HandshakeAsync(0x0C1A, 60, bad, clock, default).GetAwaiter().GetResult());
        check(bad.Closed && bad.Sent.Count == 1, "Corsair rejects a truncated firmware report without enabling software mode");
        var one = new Pipe(NodeReply) { ShortAt = 18 };
        using var core = CorsairOutput.HandshakeAsync(0x0C1A, 204, one, clock, default).GetAwaiter().GetResult();
        Reject<OutputIOException>(() => Write(core, Color));
        Write(core, Color);
        check(one.Sent.Count == 35 && one.Sent[18][1] == 0x38 && one.Sent[^1][1] == 0x33,
            "a rejected Corsair latch cannot suppress the next full retry");
        Reject<OperationCanceledException>(() => Write(core, Rgb.Black, token: new CancellationToken(true)));
        check(one.Sent.Count == 35, "cancellation stops before issuing any command");
    }
}
