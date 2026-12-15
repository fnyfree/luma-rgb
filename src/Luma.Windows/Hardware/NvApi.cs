using System.Runtime.InteropServices;
using System.Text;

namespace Luma.Windows.Hardware;

internal sealed record PhysicalGpu(nint Handle, uint Device, uint Subsystem, uint Bus, string Name)
{
    internal string Key => $"{Device:X8}:{Subsystem:X8}:{Bus}";
}

/// <summary>Shares a single initialization of the system NVAPI between disjoint GPU backends.</summary>
internal sealed class NvApi : IDisposable
{
    private static readonly object Sync = new();
    private static int _users;
    private readonly ApiCall _unload = Resolve<ApiCall>(0xD22BDD7E);
    private readonly ReadPci _pci = Resolve<ReadPci>(0x2DDFB66E);
    private bool _open;

    private NvApi() { }

    internal static NvApi Open()
    {
        try
        {
            var api = new NvApi();
            lock (Sync)
            {
                if (_users == 0) Check(Resolve<ApiCall>(0x0150E828)(), "初始化");
                _users++;
                api._open = true;
            }
            return api;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new IOException("找不到兼容的 NVIDIA 显卡驱动。", e);
        }
    }

    internal bool Present(PhysicalGpu gpu) => _open &&
        _pci(gpu.Handle, out var d, out var s, out _, out _) == 0 && d == gpu.Device && s == gpu.Subsystem;

    internal IEnumerable<PhysicalGpu> Devices(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var handles = new nint[64];
        Check(Resolve<Enumerate>(0xE5AC921F)(handles, out var count), "枚举");
        if (count is < 0 or > 64) throw new IOException("NVAPI 返回了无效的设备数。");
        var gpuName = Resolve<ReadName>(0xCEEE8E9F);
        var bus = Resolve<ReadBus>(0x1BE0B8E5);
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var handle = handles[i];
            if (handle == 0 || _pci(handle, out var device, out var subsystem, out _, out _) != 0 ||
                (device & 0xFFFF) != 0x10DE) continue;
            var nameBytes = new byte[64];
            var name = gpuName(handle, nameBytes) == 0 ?
                Encoding.ASCII.GetString(nameBytes).TrimEnd('\0').Replace("NVIDIA GeForce ", "") : "GeForce";
            var slot = bus(handle, out var number) == 0 ? number : (uint)i;
            yield return new(handle, device, subsystem, slot, name);
        }
    }

    internal static void Check(int code, string operation)
    {
        if (code != 0) throw new IOException($"NVAPI {operation}失败（{code}）。");
    }

    public void Dispose()
    {
        lock (Sync)
        {
            if (!_open) return;
            _open = false;
            if (--_users == 0) _unload();
        }
    }

    private delegate int ApiCall();
    private delegate int Enumerate([Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 64)] nint[] handles, out int count);
    private delegate int ReadPci(nint gpu, out uint device, out uint subsystem, out uint revision, out uint extended);
    private delegate int ReadBus(nint gpu, out uint bus);
    private delegate int ReadName(nint gpu, [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 64)] byte[] name);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint Lookup(uint function);

    internal static T Resolve<T>(uint function) where T : Delegate
    {
        var address = Lookup(function);
        return address != 0 ? Marshal.GetDelegateForFunctionPointer<T>(address) :
            throw new IOException("当前 NVIDIA 驱动没有相应的灯控接口。");
    }
}
