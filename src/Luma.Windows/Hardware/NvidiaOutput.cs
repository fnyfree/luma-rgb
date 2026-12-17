using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Luma.Core.Hardware;

namespace Luma.Windows.Hardware;

/// <summary>
/// NV_GPU_CLIENT_ILLUM_ZONE_CONTROL_PARAMS_V1, x64. Header of three uints and 64 reserved
/// bytes, then 32 zone records of 200 bytes each. Only the active configuration is requested.
/// Never sends an OEM transfer or changes a driver's default configuration.
/// </summary>
internal sealed class NvidiaOutput : ILightOutput
{
    bool ILightOutput.ReuseWriteDeadline => true;
    internal const int Header = 76, Record = 200, Limit = 32, Size = Header + Record * Limit;
    private const uint Version = (1u << 16) | Size;
    private readonly NvApi _api;
    private readonly SetControl _set = NvApi.Resolve<SetControl>(0x197D065E);
    private readonly List<Card> _cards = [];
    private readonly List<LightDevice> _lights = [];
    private bool _disposed;
    public IReadOnlyList<LightDevice> Devices => _lights;
    public string Description => $"NVIDIA  ·  {_lights.Count} 个显卡灯区";
    public bool IsAvailable => !_disposed && _cards.All(c => _api.Present(c.Gpu));
    private sealed record Zone(int Index, int Type, LightDevice Light)
    {
        internal Rgb? Last;
    }
    private sealed record Card(PhysicalGpu Gpu, byte[] Control, List<Zone> Zones);

    private NvidiaOutput(NvApi api) => _api = api;

    internal static NvidiaOutput Connect(CancellationToken token)
    {
        var api = NvApi.Open();
        try
        {
            var output = new NvidiaOutput(api);
            var cadence = new TransferCadence();
            foreach (var gpu in api.Devices(token))
            {
                // The iGame provider already owns exactly these controllers.
                if (ColorfulProtocol.FrameLength(gpu.Device, gpu.Subsystem) != 0) continue;
                var status = Read(gpu, out var bytes);
                if (status != 0) continue;
                var count = Count(bytes);
                var zones = new List<Zone>(count);
                for (int i = 0; i < count; i++)
                {
                    var type = TypeAt(bytes, i);
                    if (type is < 1 or > 4) continue;
                    var name = count == 1 ? gpu.Name : $"{gpu.Name}  ·  灯区 {i + 1}";
                    var detail = type switch { 1 => "RGB", 3 => "RGBW", _ => "固定颜色，仅同步亮度" };
                    var light = new LightDevice(LightDevice.Key("nv", $"{gpu.Key}:{i}"), name,
                        $"NVIDIA  ·  {detail}", 1, DeviceClass.Graphics) { PciDevice = gpu.Device, Cadence = cadence, Command = new() };
                    zones.Add(new(i, type, light));
                    output._lights.Add(light);
                }
                if (zones.Count > 0) output._cards.Add(new(gpu, bytes, zones));
            }
            if (output._cards.Count == 0) throw new OutputIOException(OutputProblem.NoDevices,
                "NVIDIA 驱动没有提供可控灯区，可检查本机 OpenRGB。");
            return output;
        }
        catch { api.Dispose(); throw; }
    }

    internal static int Read(PhysicalGpu gpu, out byte[] data)
    {
        data = NewControl();
        return NvApi.Resolve<SetControl>(0x3DBF5764)(gpu.Handle, data);
    }

    internal static byte[] NewControl()
    {
        var control = new byte[Size];
        BinaryPrimitives.WriteUInt32LittleEndian(control, Version);
        return control;
    }

    internal static int Count(ReadOnlySpan<byte> data)
    {
        if (data.Length != Size || BinaryPrimitives.ReadUInt32LittleEndian(data) != Version ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != 0) return 0;
        int count = BinaryPrimitives.ReadInt32LittleEndian(data[8..]);
        return count is > 0 and <= Limit ? count : 0;
    }

    private static int TypeAt(ReadOnlySpan<byte> data, int index) =>
        BinaryPrimitives.ReadInt32LittleEndian(data[(Header + Record * index)..]);

    internal static void Update(Span<byte> bytes, int index, int type, Rgb rgb)
    {
        if (index < 0 || index >= Count(bytes) || type is < 1 or > 4 || TypeAt(bytes, index) != type)
            throw new InvalidDataException("NVIDIA 灯区信息已变化。");
        var row = bytes.Slice(Header + index * Record, Record);
        BinaryPrimitives.WriteInt32LittleEndian(row[4..], 0); // manual mode
        if (type is 2 or 4)
        {
            row[8] = (byte)((Math.Max(rgb.R, Math.Max(rgb.G, rgb.B)) * 100 + 127) / 255);
            return;
        }
        row[8] = rgb.R;
        row[9] = rgb.G;
        row[10] = rgb.B;
        if (type == 3) row[11] = 0;
        row[type == 3 ? 12 : 11] = rgb == Rgb.Black ? (byte)0 : (byte)100;
    }

    public ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (var card in _cards)
        {
            cancellation.ThrowIfCancellationRequested();
            var changed = false;
            foreach (var zone in card.Zones)
            {
                var target = excluded.Contains(zone.Light.Id) ? Rgb.Black : color;
                if (zone.Last == target) continue;
                Update(card.Control, zone.Index, zone.Type, target);
                zone.Last = target;
                changed = true;
            }
            if (!changed) continue;
            NvApi.Check(_set(card.Gpu.Handle, card.Control), "发送显卡灯效");
            foreach (var zone in card.Zones)
            {
                if (zone.Type is 2 or 4) zone.Light.Command!.Brightness(card.Control[Header + Record * zone.Index + 8]);
                else if (zone.Last is { } target) zone.Light.Command!.Completed(target);
            }
        }
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        _disposed = true;
        _api.Dispose();
    }

    private delegate int SetControl(nint gpu,
        [In, Out, MarshalAs(UnmanagedType.LPArray, SizeConst = Size)] byte[] control);
}
