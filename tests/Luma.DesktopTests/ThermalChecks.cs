using System.IO;
using Luma.Core;
using Luma.Windows.Hardware;

namespace Luma.DesktopTests;

internal static class ThermalChecks
{
    private sealed class Clock : TimeProvider
    {
        internal int Now;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Now;
    }

    private sealed class Reader : CpuThermometer.IReader
    {
        public MemoryChipset Vendor => MemoryChipset.Amd;
        public int? Value = 52;
        public int Closes;
        public int? Read() => Closes == 0 ? Value : throw new Exception("Read after close");
        public void Dispose() => Closes++;
    }

    internal static void Run(Action<bool, string> check)
    {
        const MemoryChipset amd = MemoryChipset.Amd, intel = MemoryChipset.Intel;
        check(!new ScreenSettings().DirectCpu && PawnBus.ThermalModule(amd).Length == 10652 &&
            PawnBus.ThermalModule(intel).Length == 5324 && ComponentStore.Native.Modules.Length == 4,
            "LCD CPU reading is opt-in and both sensor images match the pinned hashes");
        check(PawnBus.Thermal.Supported(amd, 0x00800F10, 0) &&
            PawnBus.Thermal.Supported(amd, 0x00A00F00, 0) && PawnBus.Thermal.Supported(amd, 0x00B00F00, 0) &&
            !PawnBus.Thermal.Supported(amd, 0x00600F00, 0) && !PawnBus.Thermal.Supported(amd, 0x00900F10, 0) &&
            !PawnBus.Thermal.Supported(MemoryChipset.Unknown, 0x00000610, 64) &&
            PawnBus.Thermal.Supported(intel, 0x000A0670, 64) && !PawnBus.Thermal.Supported(intel, 0x000A0670, 1) &&
            !PawnBus.Thermal.Supported(intel, 0x000A0F70, 64), "CPU family and Intel package feature are mandatory");
        check(PawnBus.Thermal.Ryzen(400U << 21) == 50 &&
            PawnBus.Thermal.Ryzen((792U << 21) | 0x80000) == 50 &&
            PawnBus.Thermal.Ryzen((796U << 21) | 0x30000) == 51 &&
            PawnBus.Thermal.Ryzen((792U << 21) | 0xb0000) == 50 &&
            PawnBus.Thermal.Ryzen((792U << 21) | 0x10000) == 99 &&
            PawnBus.Thermal.Ryzen(0) == null && PawnBus.Thermal.Ryzen(uint.MaxValue) == null &&
            PawnBus.Thermal.Ryzen(1U << 19) == null, "AMD Tctl applies each range correction at most once");
        check(PawnBus.Thermal.Intel(100U << 16, 0x80280000) == 60 &&
            PawnBus.Thermal.Intel(105U << 16, 0x80000000) == 105 &&
            PawnBus.Thermal.Intel(100U << 16, 0x00280000) == null &&
            PawnBus.Thermal.Intel(0, 0x80000000) == null &&
            PawnBus.Thermal.Intel(100U << 16, uint.MaxValue) == null,
            "Intel temperature requires a plausible target, a valid reading and a sensible delta");

        var time = new Clock();
        int opens = 0;
        var first = new Reader();
        var second = new Reader();
        using var reader = new CpuThermometer(() => ++opens switch
        {
            1 => throw new UnauthorizedAccessException(),
            2 => first,
            3 => throw new IOException(),
            4 => second,
            _ => null
        }, time);
        var fallback = new MonitorSample(47, 2, 41, 14, null, true);
        check(reader.Sample(false, fallback) == fallback && opens == 0 &&
            reader.Sample(true, fallback) == fallback && reader.Sample(true, fallback) == fallback && opens == 1,
            "no driver call when off, no retry storm after access denial");
        time.Now = 60;
        check(reader.Sample(true, fallback) == (fallback with { CpuTemp = 52, CpuDirect = amd }) &&
            reader.Sample(true, default).CpuTemp == 52 && opens == 2, "a reusable connection only replaces CPU temperature");
        first.Value = null;
        check(reader.Sample(true, fallback) == fallback && reader.Sample(true, default) == default && first.Closes == 0 &&
            reader.Sample(true, fallback) == fallback && first.Closes == 1 && reader.Sample(true, default) == default &&
            opens == 2, "lost readings do not stick, three misses close the reader and arm cooldown");
        time.Now = 120;
        check(reader.Sample(true, fallback) == fallback && opens == 3 && reader.Sample(false, fallback) == fallback &&
            reader.Sample(true, fallback).CpuDirect == amd && reader.Sample(false, fallback) == fallback &&
            second.Closes == 1 && opens == 4, "disabling releases the executor and explicit re-enable allows one fresh attempt");
        reader.Dispose();
        check(second.Closes == 1 && reader.Sample(true, fallback) == fallback && opens == 5,
            "repeated releases are safe and missing drivers fall back without startup");
    }
}
