using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Luma.Windows.Hardware;

// Each port has a private handle and a single caller. Cancellation never
// closes that handle or returns a report to its owner before HidD_* returns.
internal interface IFeaturePort : IDisposable
{
    void CancelFeature();
}

internal static class HidFeature
{
    internal static void Transfer<T>(this T port, byte[] report, CancellationToken token, Action<T, byte[]> call)
        where T : class, IFeaturePort
    {
        token.ThrowIfCancellationRequested();
        using var registration = token.UnsafeRegister(static state => ((IFeaturePort)state!).CancelFeature(), port);
        token.ThrowIfCancellationRequested();
        try { call(port, report); }
        catch (Win32Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        token.ThrowIfCancellationRequested();
    }

    // Best effort only. A driver can ignore cancellation or have just
    // finished. The worker keeps ownership in either case.
    internal static void Cancel(SafeFileHandle handle) => _ = CancelIoEx(handle, 0);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle handle, nint overlapped);
}
