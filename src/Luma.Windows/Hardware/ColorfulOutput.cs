using System.Runtime.InteropServices;
using Luma.Core.Hardware;
using static Luma.Windows.Hardware.NvApi;

namespace Luma.Windows.Hardware;

/// <summary>Only positively identified iGame light controllers use the non-DDC driver extension.</summary>
internal sealed class ColorfulOutput : ILightOutput
{
    bool ILightOutput.ReuseWriteDeadline => true;
    private sealed record Card(PhysicalGpu Gpu, LightDevice Light, byte[] Frame)
    {
        internal Rgb? Last;
    }

    private readonly List<Card> _cards = [];
    private readonly NvApi _api;
    private readonly LedTransfer _read = Resolve<LedTransfer>(0x4D7B0709);
    private readonly LedTransfer _write = Resolve<LedTransfer>(0x283AC65A);
    private bool _disposed;
    public IReadOnlyList<LightDevice> Devices { get; private set; } = [];
    public string Description => $"七彩虹 iGame  ·  {_cards.Count} 张显卡";
    public bool IsAvailable => !_disposed && _cards.All(c => _api.Present(c.Gpu));

    private ColorfulOutput(NvApi api) => _api = api;

    internal static ColorfulOutput Connect(CancellationToken token)
    {
        if (!Environment.Is64BitProcess || Marshal.SizeOf<LedRequest>() != 64)
            throw new IOException("显卡灯效需要 x64 版 NVAPI。");
        var api = NvApi.Open();
        try
        {
            var output = new ColorfulOutput(api);
            output.Identify(token);
            return output;
        }
        catch { api.Dispose(); throw; }
    }

    private void Identify(CancellationToken token)
    {
        string? failure = null;
        foreach (var gpu in _api.Devices(token))
        {
            var length = ColorfulProtocol.FrameLength(gpu.Device, gpu.Subsystem);
            if (length == 0) continue;
            try
            {
                var answer = new byte[ColorfulProtocol.ReplySize];
                Transfer(gpu.Handle, ColorfulProtocol.Identify.ToArray(), false);
                var actual = Transfer(gpu.Handle, answer, true);
                if (!ColorfulProtocol.IsController(answer.AsSpan(0, actual)))
                    throw new IOException("显卡已识别，iGame 灯控芯片未返回有效应答。");
                var key = LightDevice.Key("igame", gpu.Key);
                var label = gpu.Subsystem >> 16 == 0x2000 ? "七彩虹" : "七彩虹 iGame";
                var light = new LightDevice(key, $"{label} {gpu.Name}", "显卡  ·  NVIDIA 驱动直连",
                    length == 11 ? 1 : 38, DeviceClass.Graphics) { PciDevice = gpu.Device, Command = new() };
                _cards.Add(new(gpu, light, new byte[length]));
            }
            catch (IOException e) { failure = e.Message; }
        }
        if (_cards.Count == 0) throw new IOException(failure ?? "没有找到已适配的七彩虹 iGame 显卡。");
        var cadence = new TransferCadence();
        Devices = _cards.Select(c => c.Light with { Cadence = cadence }).ToArray();
    }

    public ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (var card in _cards)
        {
            cancellation.ThrowIfCancellationRequested();
            var target = excluded.Contains(card.Light.Id) ? Rgb.Black : color;
            if (card.Last == target) continue;
            ColorfulProtocol.Encode(card.Frame, target);
            Transfer(card.Gpu.Handle, card.Frame, false);
            card.Light.Command!.Completed(target);
            card.Last = target;
        }
        return ValueTask.CompletedTask;
    }

    // Port 1 is the card's local controller. DDC is always zero. These are V3
    // non-DDC extension calls, not the monitor-facing NvAPI_I2CRead/Write.
    private int Transfer(nint handle, byte[] bytes, bool read)
    {
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var request = new LedRequest
            {
                Version = (3u << 16) | (uint)Marshal.SizeOf<LedRequest>(),
                Address = ColorfulProtocol.LedAddress << 1,
                Data = pinned.AddrOfPinnedObject(), Length = (uint)bytes.Length,
                Speed = 0xFFFF, Port = 1, PortSet = 1
            };
            uint reserved = 0;
            Check((read ? _read : _write)(handle, ref request, ref reserved), read ? "读取灯控" : "写入灯控");
            if (request.Length > bytes.Length || (!read && request.Length != bytes.Length))
                throw new IOException("显卡灯控数据长度异常。");
            return (int)request.Length;
        }
        finally { pinned.Free(); }
    }

    public void Dispose()
    {
        _disposed = true;
        _api.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LedRequest
    {
        public uint Version, DisplayMask;
        public byte Ddc, Address;
        public nint Register;
        public uint RegisterLength;
        public nint Data;
        public uint Length, Speed, Frequency;
        public byte Port;
        public uint PortSet;
    }

    private delegate int LedTransfer(nint gpu, ref LedRequest request, ref uint reserved);
}
