using System.Runtime.InteropServices;
using Microsoft.Win32;
using Luma.Core.Hardware;

namespace Luma.Windows.Hardware;

/// <summary>Optional ASUS Aura Sync COM provider. The SDK owns its own hardware arbitration.</summary>
internal sealed class AuraSdkOutput : ILightOutput
{
    private sealed record Zone(object Device, object[] Lights, LightDevice Info)
    {
        public Rgb? Last;
    }

    private static readonly SemaphoreSlim Access = new(1);
    private readonly List<Zone> _zones = [];
    private readonly List<SkippedLight> _skipped = [];
    private readonly List<object> _references = [];
    private object? _sdk;
    private bool _ownsMode;
    private bool _disposed;
    public IReadOnlyList<LightDevice> Devices { get; private set; } = [];
    public IReadOnlyList<SkippedLight> Skipped => _skipped;
    public string Description => $"ASUS Aura Sync  ·  {_zones.Count} 个灯区";
    public bool IsAvailable => !_disposed;
    internal static bool InUse => Access.CurrentCount == 0;

    private AuraSdkOutput() { }

    internal static async Task<AuraSdkOutput> ConnectAsync(CancellationToken cancellation)
    {
        if (!Access.Wait(0)) throw new DeviceBusyException("正在等待上一次 Aura SDK 会话结束。");
        var pending = Task.Run(() =>
        {
            var output = new AuraSdkOutput();
            try
            {
                output.Open(cancellation);
                return output;
            }
            catch (Exception e)
            {
                output.Dispose();
                if (e is IOException or OperationCanceledException) throw;
                throw new IOException($"Aura SDK 未能取得控制权（0x{e.HResult:X8}）。请检查 Aura Sync。", e);
            }
        });
        try { return await pending.WaitAsync(cancellation).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            // Some vendor HALs block inside Enumerate. Let the UI move on and retain the
            // exclusive lease until the native call has actually returned and been released.
            _ = pending.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully) t.Result.Dispose();
                else _ = t.Exception;
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            throw;
        }
    }

    private object Keep(object value)
    {
        _references.Add(value);
        return value;
    }

    private void Open(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var type = Type.GetTypeFromProgID("aura.sdk.1");
        if (type == null || type.GUID != new Guid("05921124-5057-483E-A037-E9497B523590"))
            throw new OutputIOException(OutputProblem.SdkMissing, "未检测到 ASUS Aura SDK。可选择 USB 直连或 OpenRGB。");
        var server = @"CLSID\{" + type.GUID + @"}\InprocServer32";
        using var machine = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Classes\" + server);
        using var active = Registry.ClassesRoot.OpenSubKey(server);
        var path = active?.GetValue("") as string;
        if (string.IsNullOrWhiteSpace(path) || !string.Equals(path, machine?.GetValue("") as string,
                StringComparison.OrdinalIgnoreCase) || !Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new OutputIOException(OutputProblem.SdkRegistration, "Aura SDK 的系统注册信息不完整。");
        _sdk = Keep(Activator.CreateInstance(type)!);
        dynamic sdk = _sdk;
        sdk.SwitchMode();
        _ownsMode = true;
        cancellation.ThrowIfCancellationRequested();
        dynamic devices = Keep((object)sdk.Enumerate(0u));
        int count = checked((int)devices.Count);
        if (count is < 1 or > 128)
            throw new OutputIOException(OutputProblem.NoDevices, "Aura SDK 没有提供可控灯区。请在 Aura Sync 中确认设备同步，或使用本机 OpenRGB。");
        var unique = new Dictionary<string, int>();
        foreach (dynamic item in devices)
        {
            cancellation.ThrowIfCancellationRequested();
            if (_zones.Count + _skipped.Count >= count) break;
            object device = Keep((object)item);
            string name = ((string?)item.Name)?.Trim() ?? "";
            uint kind = (uint)item.Type;
            var category = Category(kind);
            if (name.Length == 0) name = category == DeviceClass.Memory ? "Aura 内存" : "Aura 设备";
            if (name.Length > 120) name = name[..120];
            dynamic group = Keep((object)item.Lights);
            int size = checked((int)group.Count);
            void Skip(SkipCause cause) => _skipped.Add(SkippedLight.Known(
                new($"asus-skip-{_skipped.Count}", name, "ASUS Aura SDK", 0, category), cause));
            if (size is < 1 or > 4096 || _references.Count + size > 16_384)
            {
                Skip(size == 0 ? SkipCause.NoLights : SkipCause.InvalidLayout);
                continue;
            }
            var lights = new List<object>(size);
            foreach (object light in group)
            {
                if (lights.Count >= size) break;
                lights.Add(Keep(light));
            }
            if (lights.Count == 0) { Skip(SkipCause.NoLights); continue; }
            var key = $"{kind:X8}|{name}";
            int index = unique.GetValueOrDefault(key) + 1;
            unique[key] = index;
            string label = index == 1 ? name : $"{name} {index}";
            var info = new LightDevice(LightDevice.Key("asus", $"{key}|{index}"), label, "ASUS Aura SDK", lights.Count, category)
                    { Command = new() };
            _zones.Add(new(device, lights.ToArray(), info));
        }
        if (_zones.Count == 0 && _skipped.Count == 0)
            throw new OutputIOException(OutputProblem.NoDevices, "Aura SDK 没有可写入的 LED。");
        var cadence = new TransferCadence();
        Devices = _zones.Select(z => z.Info with { Cadence = cadence }).ToArray();
    }

    internal static DeviceClass Category(uint type) => type switch
    {
        0x10000 => DeviceClass.Motherboard, 0x11000 => DeviceClass.Strip,
        0x20000 => DeviceClass.Graphics, 0x70000 => DeviceClass.Memory,
        0x40000 or 0x50000 or >= 0x80000 and <= 0x91000 => DeviceClass.Peripheral, _ => DeviceClass.Other
    };

    internal static uint Bgr(Rgb color) => (uint)(color.R | color.G << 8 | color.B << 16);

    public ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            foreach (var zone in _zones)
            {
                var next = excluded.Contains(zone.Info.Id) ? Rgb.Black : color;
                if (zone.Last == next) continue;
                var value = Bgr(next);
                foreach (dynamic light in zone.Lights)
                {
                    cancellation.ThrowIfCancellationRequested();
                    light.Color = value;
                }
                ((dynamic)zone.Device).Apply();
                zone.Info.Command!.Completed(next);
                zone.Last = next;
            }
            return ValueTask.CompletedTask;
        }
        catch (COMException e) { throw new IOException($"Aura SDK 写入失败（0x{e.HResult:X8}）。", e); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_ownsMode && _sdk != null)
            {
                try { ((dynamic)_sdk).ReleaseControl(0u); }
                catch (Exception) { /* Older SDKs release control when their last reference is dropped. */ }
            }
            for (int i = _references.Count - 1; i >= 0; i--)
            {
                var item = _references[i];
                try { if (Marshal.IsComObject(item)) Marshal.FinalReleaseComObject(item); }
                catch (InvalidComObjectException) { }
            }
            _references.Clear();
            _sdk = null;
        }
        finally { Access.Release(); }
    }
}
