using System.Runtime.InteropServices;

namespace Luma.Windows.Hardware;

/// <summary>
/// Small projection of the public Windows.Devices.Lights API for both editions.
/// Slots follow the Windows SDK's windows.devices.lights.idl and windows.devices.enumeration.idl.
/// Only the Windows device selector and user-mode, volatile SetColor are used.
/// </summary>
internal static class LampNative
{
    private static readonly Guid ArrayStatics = new("7bb8c98d-5fc1-452d-bb1f-4ad410d398ff");
    private static readonly Guid InfoStatics = new("c17f100e-3a46-4a78-8013-769dc9b97390");
    private static readonly Guid AsyncInfo = new("00000036-0000-0000-c000-000000000046");
    private static readonly Guid Array2 = new("050c181f-60a8-4711-a1af-1b1b4c658ea2");
    private const string LampType = "Windows.Devices.Lights.LampArray";
    private const string InfoType = "Windows.Devices.Enumeration.DeviceInformation";

    internal readonly record struct Descriptor(string Id, string Name);

    // All factory calls and async results are handled on an MTA worker. LampArray objects are agile.
    internal static Descriptor[] Find(CancellationToken token, string? selectorForTest = null)
    {
        token.ThrowIfCancellationRequested();
        using var scope = new Apartment();
        using var lamps = Factory(LampType, ArrayStatics);
        string selector = selectorForTest ?? ReadString(lamps.Value, 6);
        if (string.IsNullOrEmpty(selector)) throw new IOException("系统没有返回照明设备筛选条件。");
        using var devices = Factory(InfoType, InfoStatics);
        using var view = CallAsync(devices, 10, selector, token);
        var size = ReadInt(view.Value, 7); // IVectorView<DeviceInformation>.Size
        if (size is < 0 or > 512) throw new IOException("Windows 照明设备列表异常。");
        var list = new List<Descriptor>(size);
        var get = Method<GetAt>(view.Value, 6);
        for (int i = 0; i < size; i++)
        {
            token.ThrowIfCancellationRequested();
            Check(get(view.Value, i, out var pointer));
            using var item = new Reference(pointer);
            string id = ReadString(pointer, 6);
            if (id.Length > 0) list.Add(new(id, ReadString(pointer, 7)));
        }
        return list.ToArray();
    }

    internal static Lamp Open(string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var scope = new Apartment();
        using var factory = Factory(LampType, ArrayStatics);
        var pointer = CallAsync(factory, 7, id, token);
        try { return new Lamp(pointer); }
        catch { pointer.Dispose(); throw; }
    }

    internal sealed class Lamp : ILampEndpoint
    {
        private readonly Reference _lamp;
        private readonly Reference? _availability;
        private readonly ColorCall _set;
        internal int Kind { get; }
        internal int Count { get; }
        internal TimeSpan Interval { get; }
        public bool Ready => ReadBool(_lamp.Value, 18) &&
            (_availability == null || ReadBool(_availability.Value, 6));

        internal Lamp(Reference pointer)
        {
            _lamp = pointer;
            Kind = ReadInt(pointer.Value, 10);
            Count = ReadInt(pointer.Value, 11);
            Check(Method<GetLong>(pointer.Value, 12)(pointer.Value, out long interval));
            Interval = TimeSpan.FromTicks(Math.Clamp(interval, 0, TimeSpan.TicksPerSecond));
            _set = Method<ColorCall>(pointer.Value, 23);
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
                _availability = Query(pointer, Array2);
        }
        public void Paint(Rgb rgb) => Check(_set(_lamp.Value, ColorWord(rgb)));
        public void Dispose() { _availability?.Dispose(); _lamp.Dispose(); }
    }

    // Windows.UI.Color has byte fields A, R, G, B in memory on the Windows x64 ABI.
    internal static uint ColorWord(Rgb rgb) => 255u | (uint)rgb.R << 8 | (uint)rgb.G << 16 | (uint)rgb.B << 24;

    internal readonly struct Apartment : IDisposable
    {
        public Apartment() => Check(RoInitialize(1));
        public void Dispose() => RoUninitialize();
    }

    internal sealed class Reference(nint value) : IDisposable
    {
        private nint _value = value != 0 ? value : throw new IOException("Windows 没有授予设备访问权限。");
        internal nint Value => _value;
        public void Dispose()
        {
            nint pointer = Interlocked.Exchange(ref _value, 0);
            if (pointer != 0) Marshal.Release(pointer);
        }
    }

    private static Reference Factory(string name, Guid iid)
    {
        Check(WindowsCreateString(name, name.Length, out nint text));
        try
        {
            Check(RoGetActivationFactory(text, iid, out var factory));
            return new(factory);
        }
        finally { WindowsDeleteString(text); }
    }

    private static Reference Query(Reference source, Guid iid)
    {
        Check(Marshal.QueryInterface(source.Value, in iid, out var pointer));
        return new(pointer);
    }

    private static Reference CallAsync(Reference instance, int slot, string value, CancellationToken token)
    {
        Check(WindowsCreateString(value, value.Length, out nint text));
        nint pending;
        try { Check(Method<Begin>(instance.Value, slot)(instance.Value, text, out pending)); }
        finally { WindowsDeleteString(text); }
        using var op = new Reference(pending);
        using var info = Query(op, AsyncInfo);
        var status = Method<GetInt>(info.Value, 7);
        while (true)
        {
            Check(status(info.Value, out int state));
            if (state != 0) break;
            if (token.IsCancellationRequested)
            {
                _ = Method<NoArgs>(info.Value, 9)(info.Value); // IAsyncInfo.Cancel
                token.ThrowIfCancellationRequested();
            }
            // A short synchronous wait on the discovery worker avoids COM callbacks and
            // prevents passing an apartment-specific IAsyncOperation to a continuation.
            Thread.Sleep(10);
        }
        Check(Method<GetPointer>(op.Value, 8)(op.Value, out var result)); // IAsyncOperation<T>.GetResults
        return new(result);
    }

    private static int ReadInt(nint obj, int slot)
    {
        Check(Method<GetInt>(obj, slot)(obj, out var value));
        return value;
    }

    private static bool ReadBool(nint obj, int slot)
    {
        Check(Method<GetBool>(obj, slot)(obj, out var value));
        return value != 0;
    }

    private static string ReadString(nint obj, int slot)
    {
        Check(Method<GetPointer>(obj, slot)(obj, out var value));
        try
        {
            var raw = WindowsGetStringRawBuffer(value, out int count);
            return count <= 0 ? "" : Marshal.PtrToStringUni(raw, count);
        }
        finally { WindowsDeleteString(value); }
    }

    private static void Check(int result)
    {
        if (result < 0) throw new COMException("Windows 动态照明不可用，检查设备权限与控制优先级。", result);
    }

    private static T Method<T>(nint obj, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size));
    private delegate int GetInt(nint obj, out int result);
    private delegate int GetBool(nint obj, out byte result);
    private delegate int GetLong(nint obj, out long result);
    private delegate int GetPointer(nint obj, out nint result);
    private delegate int GetAt(nint obj, int index, out nint result);
    private delegate int Begin(nint obj, nint input, out nint result);
    private delegate int ColorCall(nint obj, uint color);
    private delegate int NoArgs(nint obj);
    [DllImport("combase.dll")] private static extern int RoInitialize(int type);
    [DllImport("combase.dll")] private static extern void RoUninitialize();
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint name, in Guid iid, out nint value);
    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string text, int length, out nint value);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint value);
    [DllImport("combase.dll")] private static extern nint WindowsGetStringRawBuffer(nint value, out int length);
}
