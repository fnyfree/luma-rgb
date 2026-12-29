using System.ComponentModel;
using System.Runtime.InteropServices;
using Luma.Core.Hardware;
using Microsoft.Win32.SafeHandles;
using Model = Luma.Core.Hardware.ChromaProtocol.Model;

namespace Luma.Windows.Hardware;

// Single-color Chroma only. Staging the sends ahead of the reads lets all
// accessories share one response delay. A failure retires just that model.
internal sealed class ChromaOutput(LightingPort.ChromaScan? scan) : ILightOutput
{
    bool ILightOutput.ReuseWriteDeadline => true;
    internal interface IPort : IFeaturePort
    {
        HidShape Shape { get; }
        void Send(byte[] report);
        void Read(byte[] reply);
    }

    private sealed class Endpoint(Model model, IPort port, LightDevice device, byte[] firmwareReply)
    {
        internal readonly Model Model = model;
        internal readonly IPort Port = port;
        internal readonly LightDevice Device = device;
        internal readonly byte[] Packet = new byte[ChromaProtocol.Bytes];
        internal byte[]? FirmwareReply = firmwareReply;
        internal Rgb? Confirmed;
        internal Rgb? Pending;
        internal bool Failed;
    }

    private readonly List<Endpoint> _active = [];
    private readonly List<SkippedLight> _ignored = [];
    private readonly byte[] _reply = new byte[ChromaProtocol.Bytes];
    private UsbPause? _delay;
    private bool _starting = true, _retryStartup;
    // OutputWorker checks this on its existing conflict cadence before
    // deduplicating a static colour. Check the original handle, not a new
    // handle to a path that could now refer to a reinserted device.
    public bool IsAvailable
    {
        get
        {
            if (_disposed || _active.Count == 0) return false;
            try
            {
                foreach (var endpoint in _active)
                    if (!Suitable(endpoint.Model, endpoint.Port.Shape)) return false;
                return true;
            }
            catch (Exception e) when (DeviceFailure(e)) { return false; }
        }
    }
    private bool _disposed;
    public string Description => $"Razer Chroma  ·  {_active.Count} 个设备";
    public IReadOnlyList<LightDevice> Devices { get; private set; } = [];
    public IReadOnlyList<SkippedLight> Skipped { get; private set; } = [];

    internal static bool Candidate(string path) =>
        UsbModel.Parse(path) is { Vendor: ChromaProtocol.Vendor, Product: var id } &&
        ChromaProtocol.Find(id) is { } model && UsbInterface.InterfaceNumber(path) == model.Interface;

    internal static bool Suitable(Model model, HidShape shape) =>
        shape is { Error: 0, Feature: ChromaProtocol.Bytes } &&
        (shape is { Page: 1, Usage: 2 } || (model.Product == 0x0F1F && shape.Page >= 0xFF00 && shape.Usage != 0));

    internal static Task<ChromaOutput> ConnectAsync(CancellationToken token, LightingPort.ChromaScan scan) =>
        HandshakeAsync(AuraHid.PresentPaths(), AuraHid.Shape, (model, path) => new NativePort(model, path), token, scan);

    private static bool DeviceFailure(Exception e) => e is IOException or InvalidDataException or
        UnauthorizedAccessException or Win32Exception or System.Security.SecurityException;

    internal static async Task<ChromaOutput> HandshakeAsync(IEnumerable<string> paths, Func<string, HidShape> describe,
        Func<Model, string, IPort> open, CancellationToken token, LightingPort.ChromaScan? scan = null)
    {
        var result = new ChromaOutput(scan);
        try
        {
            var eligible = new Dictionary<Model, string?>();
            var blocked = new HashSet<Model>();
            List<string>? candidates = null;
            foreach (string path in paths)
            {
                token.ThrowIfCancellationRequested();
                if (!Candidate(path) || UsbModel.Parse(path) is not { } usb ||
                    ChromaProtocol.Find(usb.Product) is not { } model) continue;
                if (scan != null) (candidates ??= []).Add(path);
                var shape = describe(path);
                if (shape.Error == 0 && !Suitable(model, shape)) continue;
                if (shape.Error != 0) blocked.Add(model);
                if (shape.Error != 0 || !eligible.TryAdd(model, path)) eligible[model] = null;
            }
            // A duplicate may exist only during the handshake, even replacing
            // another path. Include candidates skipped by shape or model above.
            HashSet<ushort>? missingModels = null;
            bool retry = scan?.DiffersFromInventory(candidates, out missingModels) == true;
            var cadence = new TransferCadence();
            foreach (var (model, path) in eligible)
            {
                token.ThrowIfCancellationRequested();
                var device = new LightDevice($"chroma-{model.Product:x4}", $"Razer Chroma · {model.Product:X4}",
                    "Chroma USB", 1, model.Category) { Command = new(), Cadence = cadence, UniformColor = true,
                        DirectUsb = new(ChromaProtocol.Vendor, model.Product, model.Led) };
                if (path == null || missingModels?.Contains(model.Product) == true)
                {
                    bool rejected = blocked.Contains(model);
                    retry |= rejected;
                    result._ignored.Add(SkippedLight.Known(device, rejected
                        ? SkipCause.FeatureRejected : SkipCause.DuplicateModel));
                    continue;
                }
                IPort? port = null;
                try
                {
                    port = open(model, path);
                    var live = port.Shape;
                    if (!Suitable(model, live))
                    {
                        retry |= live.Error != 0;
                        throw ChromaProtocol.Invalid();
                    }
                    byte[] request = new byte[ChromaProtocol.Bytes];
                    ChromaProtocol.Firmware(request, model);
                    port.Transfer(request, token, static (p, data) => p.Send(data));
                    for (int attempt = 0; ; attempt++)
                    {
                        await Task.Delay(5, token).ConfigureAwait(false);
                        Array.Clear(result._reply);
                        port.Transfer(result._reply, token, static (p, data) => p.Read(data));
                        if (ChromaProtocol.Complete(result._reply, request)) break;
                        if (attempt >= 4)
                        {
                            retry = true; // still busy at the end of the firmware query
                            throw ChromaProtocol.Invalid();
                        }
                    }
                    string firmware = $"Chroma-{result._reply[9]:X2}.{result._reply[10]:X2}";
                    // Reuse the finished request buffer to remember only this
                    // endpoint's validated response until the first RGB echo.
                    result._reply.CopyTo(request, 0);
                    result._active.Add(new(model, port, device with { ControllerFirmware = firmware }, request));
                    port = null;
                }
                catch (Exception ex) when (DeviceFailure(ex))
                {
                    // Retry transport errors, not unsupported collections or
                    // malformed responses from a device that answered.
                    retry |= ex is Win32Exception or UnauthorizedAccessException or (IOException and not OutputIOException);
                    result._ignored.Add(SkippedLight.Known(device, SkipCause.FeatureRejected));
                }
                finally { port?.Dispose(); }
            }
            token.ThrowIfCancellationRequested();
            result.Rebuild();
            result._retryStartup = retry;
            // With no surviving device ApplyAsync will never run. Register
            // transient failures now, without retrying unsupported descriptors.
            if (result._active.Count == 0 && retry) scan?.RetryOnScan();
            if (result._active.Count == 0 && result._ignored.Count == 0)
                throw new OutputIOException(OutputProblem.NoDevices, "未找到匹配的 Chroma 特征报告。");
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private void Rebuild()
    {
        Devices = _active.Select(p => p.Device).ToArray();
        Skipped = _ignored.ToArray();
    }

    private void Fail(Endpoint endpoint)
    {
        endpoint.Failed = true;
        endpoint.Pending = null;
        _ignored.Add(SkippedLight.Known(endpoint.Device, SkipCause.FeatureRejected));
        endpoint.Port.Dispose();
    }

    public async ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        bool pending = false;
        foreach (var endpoint in _active)
        {
            cancellation.ThrowIfCancellationRequested();
            var value = ZoneSelection.Muted(endpoint.Device.Id, excluded) ? Rgb.Black : color;
            if (endpoint.Confirmed == value) continue;
            ChromaProtocol.Static(endpoint.Packet, endpoint.Model, value);
            endpoint.Confirmed = null;
            try
            {
                endpoint.Port.Transfer(endpoint.Packet, cancellation, static (p, data) => p.Send(data));
                endpoint.Pending = value;
                pending = true;
            }
            catch (Exception e) when (DeviceFailure(e)) { Fail(endpoint); }
        }
        for (int pass = 0; pending; pass++)
        {
            await (_delay ??= new()).Wait(2, cancellation).ConfigureAwait(false);
            pending = false;
            foreach (var endpoint in _active)
            {
                if (endpoint.Pending is not { } value) continue;
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    Array.Clear(_reply);
                    endpoint.Port.Transfer(_reply, cancellation, static (p, data) => p.Read(data));
                    // Some firmware repeats the last query response. Poll
                    // without resending only for an exact, previously verified echo.
                    bool stale = endpoint.FirmwareReply is { } firmware && _reply.AsSpan().SequenceEqual(firmware);
                    if (stale || !ChromaProtocol.Complete(_reply, endpoint.Packet))
                    {
                        if (pass >= 4) throw ChromaProtocol.Invalid();
                        pending = true;
                        continue;
                    }
                    endpoint.FirmwareReply = null;
                    endpoint.Confirmed = value;
                    endpoint.Pending = null;
                    endpoint.Device.Command!.Completed(value);
                }
                catch (Exception e) when (DeviceFailure(e)) { Fail(endpoint); }
            }
        }
        bool lost = _active.RemoveAll(static p => p.Failed) > 0;
        if (lost) Rebuild();
        if (_active.Count == 0)
            throw new OutputIOException(OutputProblem.Protocol, "Chroma 灯控未确认颜色，请重新连接。")
                { Skipped = Skipped };
        // A successful firmware query doesn't prove that the first colour
        // was accepted. Count at most once per attempt, even if different
        // devices failed in the two phases. Later writes to surviving
        // endpoints must not replenish the budget for an absent sibling.
        if (_starting || lost)
        {
            if (lost || _retryStartup) scan?.RetryOnScan();
            else scan?.ResetRetries();
            _starting = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _delay?.Dispose();
        foreach (var endpoint in _active)
            if (!endpoint.Failed) endpoint.Port.Dispose();
    }

    private sealed class NativePort(Model model, string path) : IPort
    {
        private readonly SafeFileHandle _handle = AuraHid.OpenFeatureZero(path, ChromaProtocol.Bytes);
        public HidShape Shape => AuraHid.Metadata(_handle);
        public void Send(byte[] report)
        {
            if (!ChromaProtocol.Allowed(report, model)) throw ChromaProtocol.Invalid();
            if (!HidD_SetFeature(_handle, report, report.Length)) throw new Win32Exception();
        }
        public void Read(byte[] reply)
        {
            if (reply.Length != ChromaProtocol.Bytes || reply[0] != 0) throw ChromaProtocol.Invalid();
            if (!HidD_GetFeature(_handle, reply, reply.Length)) throw new Win32Exception();
        }
        public void CancelFeature() => HidFeature.Cancel(_handle);
        public void Dispose() => _handle.Dispose();

        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_SetFeature(SafeFileHandle file, [In] byte[] data, int length);
        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_GetFeature(SafeFileHandle file, [In, Out] byte[] data, int length);
    }
}
