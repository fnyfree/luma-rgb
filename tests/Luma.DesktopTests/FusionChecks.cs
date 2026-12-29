using System.IO;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;

namespace Luma.DesktopTests;

internal static class FusionChecks
{
    private sealed class Hid : IFusionHid
    {
        internal readonly List<byte[]> Requests = [];
        public bool Invalid, Closed;
        public void CancelFeature() { }
        public void Set(byte[] report) => Requests.Add(report.ToArray());
        public void Get(byte[] report)
        {
            if (report[0] != 0xCC || report.AsSpan(1).ContainsAnyExcept((byte)0)) throw new IOException();
            if (Invalid) return;
            report[4] = 1;
            "IT57xx RGB"u8.CopyTo(report.AsSpan(12));
        }
        public void Dispose() => Closed = true;
    }

    internal static void Run(Action<bool, string> verify)
    {
        verify(GigabyteHeaders.Product("B650 AORUS ELITE AX") == 0x5702 &&
            GigabyteHeaders.Product("B850 AORUS ELITE WIFI7") == 0x5711 &&
            GigabyteHeaders.Product("B850 AORUS ELITE WIFI7 unverified") == 0 &&
            GigabyteHeaders.Product("") == 0, "native RGB Fusion and the SDK share an exact board table");
        verify(UsbModel.Parse(@"\\?\HID#VID_048D&PID_5711&MI_00#instance") is { Product: 0x5711 } &&
            UsbModel.Parse(@"\\?\HID#VID_048D&PID_5711bad#instance") == null &&
            UsbModel.Parse(@"\\?\HID#VID_048D&PID_8297#instance") == null &&
            UsbModel.Parse(@"\\?\HID#VID_0001&PID_5711#instance") == null &&
            LampOutput.Claimed(@"\\?\hid#vid_048d&pid_5702#instance", UsbOwner.Fusion),
            "RGB Fusion USB only accepts expected ITE models and excludes duplicate Windows outputs");
        var state = new OutputFactory.EnvironmentState(false, false, false, false, false);
        verify(!new Preferences().DirectFusion &&
            OutputFactory.Automatic(state, false, true, true, memory: true, fusion: true).Kinds.SequenceEqual(
                new[] { OutputKind.Fusion, OutputKind.Colorful, OutputKind.Windows, OutputKind.Ene }) &&
            !OutputFactory.Automatic(state with { OpenRgb = true }, false, false, false, fusion: true)
                .Kinds.Contains(OutputKind.Fusion) && OutputFactory.MemoryConflict(state with { Fusion = true }, false),
            "Fusion is opt-in, cooperates with independent devices and yields to external controllers");
        foreach (ushort model in new ushort[] { 0x5702, 0x5711 })
        {
            var probe = new Hid { Invalid = true };
            try { FusionOutput.Handshake(model, probe, default); throw new Exception("Accepted firmware echo"); }
            catch (InvalidDataException) { }
            verify(probe.Closed && probe.Requests.Count == 1 && probe.Requests[0][1] == 0x60,
                $"IT{model:X4} rejects a blank/echo response before any LED commands");
            var fake = new Hid();
            using var device = FusionOutput.Handshake(model, fake, default);
            void Send(Rgb target, string[]? excluded = null) =>
                device.ApplyAsync(target, excluded ?? [], default).AsTask().GetAwaiter().GetResult();
            Send(Rgb.Black);
            for (int i = 0; i < 1000; i++) Send(Rgb.Black);
            verify(fake.Requests.Select(r => (int)r[1]).SequenceEqual(new[] { 0x60, 0x20, 0x28, 0x32 }) &&
                fake.Requests[1][2] == 0xFF && fake.Requests[1][3] == (model == 0x5711 ? 7 : 0) &&
                fake.Requests[1].AsSpan(14).IndexOfAnyExcept((byte)0) == -1 &&
                fake.Requests[3].AsSpan(2).IndexOfAnyExcept((byte)0) == -1,
                $"IT{model:X4} stages black before enabling header following, deduplicates static writes");
            Send(new(9, 12, 15));
            verify(device.Devices[0].Command!.Read() == new CommandValue(CommandKind.Color, new Rgb(9, 12, 15)),
                "A successful Fusion transaction publishes its requested RGB");
            Send(Rgb.White, [device.Devices[0].Id]);
            verify(fake.Requests.Count == 8 && fake.Requests[4][11] == 1 && fake.Requests[4][12] == 255 &&
                fake.Requests[4].AsSpan(14, 3).SequenceEqual(new byte[] { 15, 12, 9 }) &&
                fake.Requests[6].AsSpan(14).IndexOfAnyExcept((byte)0) == -1 &&
                fake.Requests.All(r => r.Length == 64 && r[0] == 0xCC && r[1] is 0x60 or 0x20 or 0x28 or 0x32),
                $"IT{model:X4} BGR layout, exclusion blackout and no flash/reset/calibration opcodes");
        }
    }
}
