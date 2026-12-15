using System.IO;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

// No USB, sensor or wall-clock dependencies. Playback ticks are relative to the first transfer.
internal static class ScreenEfficiencyChecks
{
    internal static void Run(Action<bool, string> verify)
    {
        CheckRefresh(verify);
        CheckReadings(verify);
        CheckBackground(verify);
    }

    private static void CheckRefresh(Action<bool, string> verify)
    {
        var refresh = new ScreenRefresh();
        var timeline = new[] { 0, 375, 500, 875 };
        var transfers = new List<int>();
        int previous = -1;
        for (int now = 0; now <= 1000; now += 125)
        {
            int frame = Playback.Find(timeline, now);
            int hold = refresh.HoldMilliseconds(now, 51, true, frame != previous);
            if (hold == 0)
            {
                transfers.Add(now);
                refresh.Sent(now);
                previous = frame;
            }
            else if (hold != 125) throw new Exception("Unexpected PM51 playback polling interval");
        }
        verify(transfers.SequenceEqual(new[] { 0, 250, 375, 500, 750, 875 }),
            "PM51 preserves every changed frame and refreshes a held image every 250 ms");
        verify(refresh.HoldMilliseconds(1027, 51, true, false) == 98 &&
            refresh.HoldMilliseconds(1124, 51, true, false) == 1 &&
            refresh.HoldMilliseconds(1125, 51, true, false) == 0 &&
            refresh.HoldMilliseconds(1300, 51, true, false) == 0,
            "early wakeups and slow transfers never push back the keep-alive deadline");
        refresh.Sent(2000);
        verify(refresh.HoldMilliseconds(2001, 51, true, false) == 125 &&
            refresh.HoldMilliseconds(2001, 51, true, true) == 0 &&
            refresh.HoldMilliseconds(2001, 51, false, false) == 0 &&
            refresh.HoldMilliseconds(2001, 53, true, false) == 0 &&
            refresh.HoldMilliseconds(2001, 58, true, false) == 0,
            "new packets, pausing and unverified panel models never wait for a repeated PM51 frame");
    }

    private static void CheckReadings(Action<bool, string> verify)
    {
        var monitor = new ScreenSettings { Face = ScreenFace.Monitor };
        var sample = MonitorSample.Example;
        bool Redraw(ScreenSettings face, MonitorSample next) => ScreenRenderer.ReadingsChanged(face, sample, next);
        verify(!Redraw(monitor, sample with { Graphics = "Changed source", Afterburner = true, HwInfo = true }) &&
            Redraw(monitor, sample with { CpuUsage = null }) && Redraw(monitor, sample with { GpuUsage = 0 }) &&
            Redraw(monitor, sample with { GpuTemp = null }) && !Redraw(monitor with { Face = ScreenFace.Clock }, default),
            "monitor only invalidates visible sensor values, including missing readings");
        foreach (var face in new[] { ScreenFace.Picture, ScreenFace.Motion })
        {
            var overlay = new ScreenSettings { Face = face, Overlay = true };
            verify(!Redraw(overlay, sample with { CpuUsage = 0, GpuUsage = null }) &&
                Redraw(overlay, sample with { CpuTemp = 75 }) && Redraw(overlay, sample with { GpuTemp = null }) &&
                !Redraw(overlay with { Overlay = false }, default),
                $"{face} overlay tracks temperatures independently of load");
        }
    }

    private static void CheckBackground(Action<bool, string> verify)
    {
        var folder = Directory.CreateTempSubdirectory("LumaScreenCache");
        try
        {
            using var cache = new ScreenRenderer.Background();
            var now = new DateTime(2026, 12, 31, 23, 59, 0);
            var sample = MonitorSample.Example;
            var monitor = new ScreenSettings { Face = ScreenFace.Monitor };
            var expected = new byte[TrccProtocol.PixelBytes];
            var actual = new byte[TrccProtocol.PixelBytes];
            bool Matches(ScreenSettings settings, MonitorSample reading, DateTime time)
            {
                using var fresh = ScreenRenderer.Draw(settings, reading, time, folder.FullName);
                using var cached = ScreenRenderer.Draw(settings, reading, time, folder.FullName, background: cache);
                ScreenRenderer.Pixels(fresh, expected);
                ScreenRenderer.Pixels(cached, actual);
                return actual.AsSpan().SequenceEqual(expected);
            }

            verify(Matches(monitor, sample, now) && Matches(monitor, default, now.AddSeconds(30)) &&
                cache.Builds == 1 && Matches(monitor, sample, now.AddMinutes(1)) && cache.Builds == 2 &&
                Matches(monitor with { Angle = 90 }, sample, now.AddMinutes(1)) && cache.Builds == 3,
                "monitor background is reused without ghost values and refreshed on midnight and rotation");

            var path = Path.Combine(folder.FullName, "photo.png");
            using (var bitmap = ScreenRenderer.Draw(monitor, sample, now, null))
                bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            var picture = new ScreenSettings
            {
                Face = ScreenFace.Picture, Angle = 270, Overlay = true,
                ImageHash = ScreenRenderer.Import(path, folder.FullName)
            };
            verify(Matches(picture, sample, now) && Matches(picture, default, now.AddMinutes(2)) &&
                cache.Builds == 4 && Matches(picture with { FitImage = true }, sample, now) && cache.Builds == 5,
                "photo overlays reuse scaled pixels across minutes and rebuild on fit changes");

            File.AppendAllText(Path.Combine(folder.FullName, "screen.png"), "changed");
            try
            {
                using var invalid = ScreenRenderer.Draw(picture with { FitImage = true }, sample, now,
                    folder.FullName, background: cache);
                throw new Exception("Modified image accepted after a cache hit");
            }
            catch (InvalidDataException) { verify(true, "modified PNG rejected with an active background cache"); }
        }
        finally { folder.Delete(true); }
    }
}
