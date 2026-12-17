using System.Buffers.Binary;
using System.Text;

namespace Luma.Core.Hardware;

// All bus operations are synchronous and enclosed in a single thread-owned lease.
// No device address, register or command can be supplied by a scene or user file.
internal interface IEneBus : IDisposable
{
    string Name { get; }
    IEneTiming? Timing => null;
    void Enter(CancellationToken token);
    void Leave();
    bool TryTransfer(EneTransfer operation, out byte value);
}

internal interface IEneTiming
{
    (bool Precise, int Transfers, double ElapsedMs) Last { get; }
}

internal enum EneCommand { Probe, Select, Read, Direct, Apply, Pixel }

internal readonly record struct EneTransfer(byte Address, EneCommand Command, ushort Register = 0, Rgb Color = default)
{
    internal bool IsRead => Command is EneCommand.Probe or EneCommand.Read;

    // PawnIO's SMBus interface takes nine 64-bit cells. The word address
    // travels MSB first. Block data has a byte count followed by R, B, G.
    internal void Pack(Span<ulong> fields)
    {
        if (fields.Length != 9 || !EneMemory.IsAddress(Address)) throw new InvalidDataException();
        fields.Clear();
        fields[0] = Address;
        fields[1] = IsRead ? 1UL : 0UL;
        fields[3] = 2; // byte data
        switch (Command)
        {
            case EneCommand.Probe when Register is >= 0xA0 and <= 0xAF:
                fields[2] = Register;
                break;
            case EneCommand.Select when Register is >= 0x1000 and <= 0x100F or >= 0x1030 and <= 0x1035
                or 0x1C02 or 0x8020 or 0x80A0 or >= 0x8000 and <= 0x800E or >= 0x8100 and <= 0x811D:
                fields[3] = 3; // word data
                fields[4] = BinaryPrimitives.ReverseEndianness(Register);
                break;
            case EneCommand.Read:
                fields[2] = 0x81;
                break;
            case EneCommand.Direct or EneCommand.Apply:
                fields[2] = 1;
                fields[4] = 1; // temporary direct mode or latch, never save
                break;
            case EneCommand.Pixel:
                fields[2] = 3;
                fields[3] = 5; // SMBus block data
                fields[4] = 3UL | ((ulong)Color.R << 8) | ((ulong)Color.B << 16) | ((ulong)Color.G << 24);
                break;
            default:
                throw new InvalidDataException("不支持的内存灯控操作。");
        }
    }
}

// A separate firmware profile is required even after the read-only signature
// matches. Motherboards and graphics controllers also use the ENE register map.
internal readonly record struct EneLayout(ushort First, int Count, string Firmware)
{
    internal static bool Known(string name) => name is "AUDA0-E6K5-0101" or "DIMM_LED-0102" or "DIMM_LED-0103";
    internal static EneLayout? Match(string firmware, int count) => (firmware, count) switch
    {
        ("AUDA0-E6K5-0101", 5 or 8 or 10) => new(0x8100, count, firmware),
        ("DIMM_LED-0102" or "DIMM_LED-0103", 5) => new(0x8000, count, firmware),
        _ => null
    };
}

internal sealed class EneMemory : ILightOutput
{
    bool ILightOutput.ReuseWriteDeadline => true;
    // Only the four consumer slot addresses. Never write a slot number,
    // readdress devices, touch SPD memory or probe auxiliary buses.
    private const byte SharedAddress = 0x77;
    internal static ReadOnlySpan<byte> Candidates => [0x70, 0x71, 0x72, 0x73];
    internal static bool IsAddress(byte address) => address == SharedAddress || Candidates.Contains(address);
    internal static bool SupportedSlots(MemoryModule[] memory) => memory.Length is >= 1 and <= 4 &&
        memory.All(d => d.MemoryType is 0x1A or 0x22);

    // Some cold boots leave identical modules listening on a single address.
    // A shared reply can identify a group, never the number of responders.
    internal static bool CanGroup(MemoryModule[] memory) => SupportedSlots(memory) &&
        memory[0].Megabytes > 0 && !string.IsNullOrWhiteSpace(memory[0].Part) &&
        memory.All(m => m.MemoryType == memory[0].MemoryType && m.Megabytes == memory[0].Megabytes &&
            string.Equals(m.Part, memory[0].Part, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(m.Manufacturer, memory[0].Manufacturer, StringComparison.OrdinalIgnoreCase));

    private sealed class Dimm(byte address, EneLayout layout, string transport)
    {
        internal readonly byte Address = address;
        internal readonly EneLayout Layout = layout;
        internal readonly LightDevice Light = new($"ene-{address:x2}", address == SharedAddress ? "ENE 内存组" : "ENE DRAM",
            transport, layout.Count, DeviceClass.Memory)
            { MemoryAddress = address, ControllerFirmware = layout.Firmware, Command = new() };
        internal Rgb? Last;
    }

    private readonly IEneBus _bus;
    private readonly Dimm[] _modules;
    private bool _disposed;

    private EneMemory(IEneBus bus, Dimm[] modules)
    {
        _bus = bus;
        _modules = modules;
        var cadence = new TransferCadence();
        Devices = modules.Select(m => m.Light with { Cadence = cadence, MemoryTiming = bus.Timing }).ToArray();
        Description = $"ENE 内存直连  ·  {bus.Name}  ·  " +
            (modules[0].Address == SharedAddress ? "共享灯区" : $"{modules.Length} 条");
    }

    public IReadOnlyList<LightDevice> Devices { get; }
    public IReadOnlyList<SkippedLight> Skipped { get; private init; } = [];
    public string Description { get; }
    public bool IsAvailable => !_disposed;

    internal static EneMemory Connect(IEneBus bus, int slots, CancellationToken token, bool allowGroup = false)
    {
        try
        {
            if (slots is < 1 or > 4) throw Unsupported();
            var modules = new List<Dimm>(slots);
            var skipped = new List<SkippedLight>();
            bus.Enter(token);
            try
            {
                foreach (byte address in Candidates)
                {
                    token.ThrowIfCancellationRequested();
                    if (Identify(bus, address, token, skipped) is { } layout)
                        modules.Add(new(address, layout, bus.Name));
                    if (modules.Count == slots) break;
                }
                if (modules.Count == 0 && skipped.Count == 0 && allowGroup &&
                    Identify(bus, SharedAddress, token, skipped) is { } group)
                    modules.Add(new(SharedAddress, group, bus.Name));
            }
            finally { bus.Leave(); }
            if (modules.Count == 0 && skipped.Count > 0)
                throw new OutputIOException(OutputProblem.MemoryUnsupported, skipped[0].Reason) { Skipped = skipped.ToArray() };
            if (modules.Count == 0) throw Unsupported();
            return new(bus, modules.ToArray()) { Skipped = skipped.ToArray() };
        }
        catch { bus.Dispose(); throw; }
    }

    private static OutputIOException Unsupported() =>
        new(OutputProblem.MemoryUnsupported, "未匹配支持的 ENE 内存灯控，请核对内存型号和灯控软件。");

    private static EneLayout? Identify(IEneBus bus, byte address, CancellationToken token, List<SkippedLight> skipped)
    {
        for (ushort i = 0; i < 16; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!bus.TryTransfer(new(address, EneCommand.Probe, (ushort)(0xA0 + i)), out byte value) || value != i)
                return null;
        }
        Span<byte> firmware = stackalloc byte[16];
        for (int i = 0; i < firmware.Length; i++)
            firmware[i] = Read(bus, address, (ushort)(0x1000 + i), token);
        string name = Encoding.ASCII.GetString(firmware).TrimEnd('\0', ' ');
        byte count = Read(bus, address, 0x1C02, token);
        var layout = EneLayout.Match(name, count);
        // Do not let an arbitrary 16-byte firmware response escape into
        // device reports, panel IPC, diagnostics or persisted configuration.
        void Omit(SkipCause reason) => skipped.Add(SkippedLight.Known(
            new($"ene-{address:x2}", "ENE 灯控", bus.Name, count, DeviceClass.Memory)
            {
                MemoryAddress = address,
                ControllerFirmware = EneLayout.Known(name) ? name : null
            }, reason));
        if (layout == null)
        {
            Omit(EneLayout.Known(name) ? SkipCause.MemoryLayout : SkipCause.MemoryFirmware);
            return null;
        }
        ReadOnlySpan<byte> otherVendor = "Micron"u8;
        for (int i = 0; i < otherVendor.Length; i++)
            if (Read(bus, address, (ushort)(0x1030 + i), token) != otherVendor[i]) return layout;
        Omit(SkipCause.MemoryProtocol);
        return null;
    }

    private static byte Transfer(IEneBus bus, EneTransfer operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bus.TryTransfer(operation, out byte value)) return value;
        throw new OutputIOException(OutputProblem.MemoryBus, "内存灯控传输失败，已释放总线。");
    }

    private static byte Read(IEneBus bus, byte address, ushort register, CancellationToken token)
    {
        Transfer(bus, new(address, EneCommand.Select, register), token);
        return Transfer(bus, new(address, EneCommand.Read), token);
    }

    private void Write(Dimm module, Rgb target, bool enable, CancellationToken token)
    {
        byte address = module.Address;
        var layout = module.Layout;
        // Stage the entire requested color before enabling direct mode. In
        // particular a blackout must not briefly recall a stale bright buffer.
        for (int i = 0; i < layout.Count; i++)
        {
            Transfer(_bus, new(address, EneCommand.Select, (ushort)(layout.First + i * 3)), token);
            Transfer(_bus, new(address, EneCommand.Pixel, Color: target), token);
        }
        if (enable)
        {
            Transfer(_bus, new(address, EneCommand.Select, 0x8020), token);
            Transfer(_bus, new(address, EneCommand.Direct), token);
            Transfer(_bus, new(address, EneCommand.Select, 0x80A0), token);
            Transfer(_bus, new(address, EneCommand.Apply), token);
        }
    }

    private void Verify(Dimm module, Rgb target, CancellationToken token)
    {
        // This verifies the controller's volatile buffer, not emitted light.
        var layout = module.Layout;
        for (int i = 0; i < layout.Count * 3; i++)
        {
            byte expected = (i % 3) switch { 0 => target.R, 1 => target.B, _ => target.G };
            if (Read(_bus, module.Address, (ushort)(layout.First + i), token) != expected)
                throw new OutputIOException(OutputProblem.MemoryReadback, "内存灯控颜色回读不一致，已暂停写入。");
        }
    }

    public ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        bool acquired = false;
        int verify = 0;
        Span<Rgb> targets = stackalloc Rgb[4];
        try
        {
            for (int i = 0; i < _modules.Length; i++)
            {
                var module = _modules[i];
                // Retain blackout when a cold boot groups previously separate
                // DIMMs or when the group becomes individually addressable.
                bool off = ZoneSelection.Muted(module.Light.Id, excluded);
                var target = off ? Rgb.Black : color;
                if (module.Last == target) continue;
                if (!acquired)
                {
                    _bus.Enter(cancellation);
                    acquired = true;
                }
                bool first = module.Last == null;
                // A failed write, cancellation or failed readback must not leave a
                // valid deduplication key for a partially changed buffer.
                module.Last = null;
                Write(module, target, first, cancellation);
                if (first || target == Rgb.Black)
                {
                    targets[i] = target;
                    verify |= 1 << i;
                }
                else
                {
                    module.Light.Command!.Completed(target);
                    module.Last = target;
                }
            }
            // All changed slots receive the new frame before the first readback.
            // A slow check on slot one must not keep the other slots lit.
            for (int i = 0; verify != 0; i++)
            {
                if ((verify & (1 << i)) == 0) continue;
                var module = _modules[i];
                Verify(module, targets[i], cancellation);
                module.Light.Command!.Completed(targets[i], CommandKind.VerifiedBuffer);
                module.Last = targets[i];
                verify &= ~(1 << i);
            }
        }
        finally { if (acquired) _bus.Leave(); }
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _bus.Dispose();
    }
}
