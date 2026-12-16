using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;

namespace Luma.DesktopTests;

internal static class ScreenChecks
{
    public static void Offline(Action<bool, string> verify)
    {
        verify(CoolerHid.MatchesPath(@"\\?\hid#vid_0416&pid_5302&mi_00#sample") &&
            !CoolerHid.MatchesPath(@"\\?\hid#vid_0416&pid_5302&mi_01#sample") &&
            !CoolerHid.MatchesPath(@"\\?\hid#vid_0416&pid_5301&mi_00#sample"),
            "TRCC matches just the approved interface and product");
        const int rows = 5, stride = 1324, gpuSize = 780;
        const long time = 1700000000;
        using var map = MemoryMappedFile.CreateNew(null, 32 + rows * stride + 2 * gpuSize);
        using var view = map.CreateViewAccessor();
        view.Write(0, 0x4d41484d);
        view.Write(4, 0x20000);
        view.Write(8, 32);
        view.Write(12, rows);
        view.Write(16, stride);
        view.Write(20, (int)time);
        view.Write(24, 2);
        view.Write(28, gpuSize);
        void Adapter(int n, string name)
        {
            var label = Encoding.ASCII.GetBytes(name + "\0");
            view.WriteArray(32 + rows * stride + n * gpuSize + 520, label, 0, label.Length);
        }
        void Write(int n, int gpu, int type, float value)
        {
            int pos = 32 + n * stride;
            view.Write(pos + 1300, value);
            view.Write(pos + 1316, gpu);
            view.Write(pos + 1320, type);
        }
        Adapter(0, "AMD Radeon Graphics");
        Adapter(1, "NVIDIA GeForce GPU");
        Write(0, 0, 0, 70);
        Write(1, 1, 0, 43.5f);
        Write(2, -1, 0x80, 52.1f);
        Write(3, -1, 0x90, 15);
        Write(4, 1, 0x30, 89);
        verify(ScreenSensors.Parse(view, time) == new MonitorSample(52, 15, 44, 89, "NVIDIA GeForce GPU", true),
            "MAHM v2 uses aggregate CPU and discrete GPU counters");
        verify(ScreenSensors.Parse(view, time + 13) == default && ScreenSensors.Parse(view, time - 31) == default,
            "stale and future readings are ignored");
        Write(1, 1, 0, float.MaxValue);
        Write(2, -1, 0x80, -200);
        Write(3, -1, 0x90, float.NaN);
        Write(4, 1, 0x30, 101);
        verify(ScreenSensors.Parse(view, time) is { CpuTemp: null, CpuUsage: null, GpuTemp: null, GpuUsage: null },
            "unavailable sensor values are never shown as zero");
        view.Write(12, 4000);
        verify(ScreenSensors.Parse(view, time) == default, "truncated shared sensor data is ignored");
        SharedSensorChecks.Run(verify);
        var folder = Directory.CreateTempSubdirectory("LumaMedia");
        try
        {
            var path = Path.Combine(folder.FullName, "test.png");
            using (var sample = ScreenRenderer.Draw(new(), MonitorSample.Example, DateTime.Today, null))
                sample.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            var hash = ScreenRenderer.Import(path, folder.FullName);
            var photo = new ScreenSettings { Face = ScreenFace.Picture, ImageHash = hash };
            using var image = ScreenRenderer.Draw(photo with { Angle = 270, Overlay = true },
                MonitorSample.Example, DateTime.Today, folder.FullName);
            verify(image.Width == 240 && image.Height == 320, "photo import and portrait overlay");
            // The refusal is a pure string decision on drive-anchored paths: no normalisation,
            // existence probe or long-path query may run for any UNC form, including ~ names.
            string[] remote = [@"\\server\share\pic.png", "//server/share/pic.png", "//server/share/a~1.png",
                "//localhost/c$/pic.png", @"\\?\unc\server\share\pic.png", @"\\?\C:\pic.png",
                "/server/share/pic.png", @"C:pic.png", "pic.png", "", @"\\.\C:\pic.png"];
            foreach (var candidate in remote)
            {
                if (ScreenRenderer.IsLocalFile(candidate)) throw new Exception($"Non-local path accepted: {candidate}");
                try { ScreenRenderer.Import(candidate, folder.FullName); throw new Exception($"Remote image accepted: {candidate}"); }
                catch (InvalidDataException e) when (e.Message == "请选择本地文件。") { }
                // Keep a video extension so only the local-path check may refuse it.
                var video = candidate.EndsWith(".png", StringComparison.Ordinal)
                    ? candidate[..^4] + "clip.mp4" : candidate + "clip.mp4";
                try { ScreenClip.Import(video, folder.FullName, default); throw new Exception($"Remote clip accepted: {candidate}"); }
                catch (InvalidDataException e) when (e.Message == "请选择本地文件。") { }
            }
            // Derive the drive letter from the real temp volume instead of naming a fixed
            // one: a machine without that letter would turn the check into a mapped-drive query.
            char drive = Path.GetPathRoot(Path.GetTempPath())![0];
            verify(ScreenRenderer.IsLocalFile(Path.Combine(folder.FullName, "a~1.png")) &&
                ScreenRenderer.IsLocalFile($"{drive}:/pics/sub/a~1.png") &&
                ScreenRenderer.IsLocalFile($"{drive}:\\single.png"),
                "local drive paths with ~ and either separator are accepted");
            verify(true, "UNC paths in any form are refused by the string check before any network IO");
            File.AppendAllText(Path.Combine(folder.FullName, "screen.png"), "altered");
            try
            {
                using var invalid = ScreenRenderer.Draw(photo, default, DateTime.Now, folder.FullName);
                throw new Exception("Modified image accepted");
            }
            catch (InvalidDataException) { verify(true, "modified still image rejected"); }
            var clip = Path.Combine(folder.FullName, "screen.lmc");
            File.WriteAllBytes(clip, new byte[61]);
            try
            {
                using var invalid = new ScreenClip(folder.FullName,
                    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(clip))));
                throw new Exception("Modified clip accepted");
            }
            catch (InvalidDataException) { verify(true, "clip header verified independently of digest"); }
            try
            {
                ScreenClip.Import(Path.ChangeExtension(path, ".gif"), folder.FullName, new CancellationToken(true));
                throw new Exception("Cancellation ignored");
            }
            catch (OperationCanceledException)
            {
                verify(new FileInfo(clip).Length == 61 && !folder.EnumerateFiles("*.tmp").Any(),
                    "cancelled import preserves previous clip and cleans up");
            }
            AnimatedMediaChecks.Run(folder.FullName, verify);
        }
        finally { folder.Delete(true); }
    }

    internal static void Media(string[] paths)
    {
        if (paths.Length == 0) throw new Exception("Supply test media paths.");
        foreach (var file in paths)
        {
            var folder = Path.GetFullPath(Path.Combine("artifacts", "clip-test", Path.GetFileNameWithoutExtension(file)));
            Directory.CreateDirectory(folder);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var entry = ScreenClip.Import(Path.GetFullPath(file), folder, default);
            Console.WriteLine($"GIF={entry.IsGif} {entry.Duration}ms {entry.Count} frames {entry.Size}B prepared in {timer.ElapsedMilliseconds}ms");
            var prefs = new ScreenSettings { Face = ScreenFace.Motion, ClipHash = entry.Hash };
            using var clip = new ScreenClip(folder, entry.Hash);
            if (clip.Index(0) != 0 || clip.Index(entry.Duration) != entry.Count - 1)
                throw new Exception("Wrong first or last frame.");
            foreach (int angle in new[] { 0,90,180,270 })
            {
                using var bitmap = ScreenRenderer.Draw(prefs with { Angle = angle, Overlay = angle == 90, FitImage = angle == 180 },
                    MonitorSample.Example, DateTime.Now, folder, clip, clip.Index(entry.Duration * angle / 360));
                bitmap.Save(Path.Combine(folder, $"snapshot-{angle}.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
            Console.WriteLine("Checked all rotations, fit, crop and overlay");
        }
    }

    public static void Probe(bool handshake, bool display, int seconds)
    {
        using var sensors = new ScreenSensors();
        var isPresent = CoolerHid.Find() != null;
        Console.WriteLine($"Compatible HID path present: {isPresent}, other app: {CoolerHid.OtherApp()}");
        var stats = sensors.Read();
        Console.WriteLine($"Sensors CPU={stats.CpuTemp}°C {stats.CpuUsage}% GPU={stats.GpuTemp}°C {stats.GpuUsage}%  {stats.Graphics}, MAHM={stats.Afterburner}");
        var nv = sensors.ReadNvidia();
        Console.WriteLine($"NVML fallback: GPU={nv.GpuTemp}°C {nv.GpuUsage}% {nv.Graphics}");
        Directory.CreateDirectory("artifacts");
        foreach (var face in new[] { ScreenFace.Monitor, ScreenFace.Clock })
        foreach (int angle in new[] { 0, 90 })
        {
            using var bitmap = ScreenRenderer.Draw(new() { Angle = angle, Face = face }, stats, DateTime.Now, null);
            bitmap.Save($"artifacts/screen-{face}-{angle}.png", System.Drawing.Imaging.ImageFormat.Png);
        }
        if (!handshake) return;
        if (CoolerHid.OtherApp() || System.Diagnostics.Process.GetProcessesByName("Luma").Length != 0)
            throw new IOException("Close the current controller first.");
        if (seconds is < 0 or > 600) throw new ArgumentOutOfRangeException(nameof(seconds));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10 + seconds));
        using var device = CoolerHid.Open(timeout.Token);
        Console.WriteLine($"Panel PM={device.Model} SUB={device.Variant} 320x240");
        if (!display) return;
        var pixels = new byte[TrccProtocol.PixelBytes];
        var frame = new byte[TrccProtocol.FrameBytes];
        using var art = ScreenRenderer.Draw(new(), stats, DateTime.Now, null);
        ScreenRenderer.Pixels(art, pixels);
        TrccProtocol.Encode(pixels, frame, 0, 90);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        device.Display(frame, timeout.Token);
        Console.WriteLine($"Monitor: {frame.Length / 512} HID reports completed in {timer.ElapsedMilliseconds} ms");
        if (seconds == 0) return;
        using var proc = System.Diagnostics.Process.GetCurrentProcess();
        var cpu = proc.TotalProcessorTime;
        long next = 0, total = 0, slowest = 0;
        int frames = 0;
        timer.Restart();
        while (timer.Elapsed.TotalSeconds < seconds)
        {
            var tick = timer.ElapsedMilliseconds;
            if (tick >= next)
            {
                if (CoolerHid.OtherApp()) break;
                next = tick + 1950;
                using var updated = ScreenRenderer.Draw(new(), sensors.Read(), DateTime.Now, null);
                ScreenRenderer.Pixels(updated, pixels);
                TrccProtocol.Encode(pixels, frame, 0, 90);
            }
            var start = timer.ElapsedMilliseconds;
            device.Display(frame, timeout.Token);
            long elapsed = timer.ElapsedMilliseconds - start;
            slowest = Math.Max(slowest, elapsed);
            total += elapsed;
            frames++;
            if (frames % 80 == 0) Console.WriteLine($"{timer.Elapsed.TotalSeconds:0.0}s {frames} frames; avg {total / frames} ms; CPU {(proc.TotalProcessorTime - cpu).TotalMilliseconds / timer.Elapsed.TotalMilliseconds * 100:0.00}% of one core.");
            var delay = 250 - (int)(timer.ElapsedMilliseconds - tick);
            if (delay > 0) Thread.Sleep(delay);
        }
        Console.WriteLine($"Sustained: {timer.Elapsed.TotalSeconds:0.0}s {frames} frames; max write {slowest} ms; CPU {(proc.TotalProcessorTime - cpu).TotalMilliseconds / timer.Elapsed.TotalMilliseconds * 100:0.00}% of one core.");
    }
}
