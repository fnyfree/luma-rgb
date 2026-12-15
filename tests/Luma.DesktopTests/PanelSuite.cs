using System.Diagnostics;
using System.IO;
using Luma.Core;
using Luma.Windows.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

/// <summary>Opt-in only. Exercises the production display worker on a consenting user's screen.</summary>
internal static class PanelSuite
{
    internal static async Task Run(string[] files)
    {
        if (files.Length != 3 || !ScreenClip.IsGif(files[1]) || !ScreenClip.IsVideo(files[2]))
            throw new ArgumentException("--screen-suite <picture> <animated gif> <video>");
        if (CoolerHid.OtherApp() || Process.GetProcessesByName("Luma").Length != 0 || CoolerHid.Find() == null)
            throw new IOException("This suite requires one compatible screen and no active controller.");

        using var temp = new Workspace();
        var picture = ScreenRenderer.Import(Path.GetFullPath(files[0]), temp.Folder);
        var gif = ScreenClip.Import(Path.GetFullPath(files[1]), temp.Folder, default);
        var video = ScreenClip.Import(Path.GetFullPath(files[2]), temp.Video, default);
        if (gif.Count < 2 || video.Count < 10 || video.Duration < 3000)
            throw new ArgumentException("Supply motion fixtures with a video of at least 3 seconds.");
        ScreenReport latest = ScreenReport.Initial;
        ScreenReport Read() => Volatile.Read(ref latest);
        await using var worker = new ScreenRuntime(r => Volatile.Write(ref latest, r));
        using var process = Process.GetCurrentProcess();

        async Task Hold(string name, ScreenRequest request, int seconds, Func<ScreenReport, bool> ready)
        {
            Console.WriteLine($"Starting {name}");
            worker.Update(request);
            var time = Stopwatch.StartNew();
            while (time.ElapsedMilliseconds < 5500 && !ready(Read())) await Task.Delay(50);
            if (!ready(Read())) throw new IOException($"{name} did not become ready. {Read().Message}");
            await Task.Delay(350);
            var cpu = process.TotalProcessorTime;
            int frames = worker.Frames, draws = worker.Renders;
            long elapsed = worker.TransferMilliseconds, allocated = GC.GetTotalAllocatedBytes();
            time.Restart();
            for (int i = 0; i < seconds; i++)
            {
                await Task.Delay(1000);
                if (Read().Connected != request.AllowOutput || !Read().Found)
                    throw new IOException($"{name} lost contact. {Read().Message}");
            }
            time.Stop();
            process.Refresh();
            double pct = (process.TotalProcessorTime - cpu).TotalMilliseconds * 100 / time.Elapsed.TotalMilliseconds;
            frames = worker.Frames - frames;
            draws = worker.Renders - draws;
            long ms = (worker.TransferMilliseconds - elapsed) / Math.Max(frames, 1);
            Console.WriteLine($"{name,-15} {time.Elapsed.TotalSeconds:0.0}s {frames} writes {draws} draws {ms}ms/write " +
                $"{pct:0.00}% one core, WS {process.WorkingSet64 / 1048576d:0.0} MiB, " +
                $"private {process.PrivateMemorySize64 / 1048576d:0.0} MiB, allocated {(GC.GetTotalAllocatedBytes() - allocated) / (1024d * time.Elapsed.TotalSeconds):N1} KiB/s");
            if (request.AllowOutput ? frames < 2 * seconds : frames != 0)
                throw new IOException($"{name} unexpected output count.");
            if (!request.Observe && Read().Preview != null) throw new Exception("Hidden preview retained an image.");
            if ((request.Paused || request.Options.Face == ScreenFace.Picture) && draws > 1)
                throw new Exception("Redrawing a still frame.");
        }

        var opt = new ScreenSettings { Enabled = true };
        var status = new ScreenRequest(opt, temp.Folder, true, true, false, false, 0, 0, 1);
        await Hold("monitor", status, 25, r => r.Connected);
        await Hold("clock", status with { Options = opt with { Face = ScreenFace.Clock, Angle = 90 }, Observe = true },
            9, r => r.Connected && r.Preview?.PixelWidth == 240 && r.Sensors == default);
        await Hold("photo", status with { Options = opt with { Face = ScreenFace.Picture, ImageHash = picture } },
            8, r => r.Connected && r.Preview == null);
        var motion = opt with { Face = ScreenFace.Motion, ClipHash = gif.Hash };
        await Hold("GIF", status with { Options = motion }, 18, r => r.Clip == gif && r.Connected);
        var film = status with { Folder = temp.Video, Options = motion with { ClipHash = video.Hash } };
        await Hold("video", film, 95, r => r.Clip == video && r.Connected);
        var paused = film with { Paused = true, Observe = true, Seek = 1200, SeekVersion = 1 };
        await Hold("seek-pause", paused, 6, r => r.Preview != null && r.Position == 1200);
        if (Read().Position != 1200) throw new Exception("Paused position changed.");
        await Hold("play-once", paused with
        {
            Options = film.Options with { Loop = false, SpeedPercent = 200 }, Seek = video.Duration - 1800,
            SeekVersion = 2, Paused = false
        }, 4, r => r.Ended && r.Position == video.Duration);
        await Hold("loop-overlay", film with
        {
            Options = film.Options with { Overlay = true, FitImage = true, SpeedPercent = 75 }, Observe = true
        }, 10, r => !r.Ended && r.Preview != null && r.Clip == video);
        await Hold("follow-off", status with { LightsOn = false }, 5,
            r => r.Connected && r.Preview == null && r.Message.Contains("熄灭"));
        await Hold("follow-on", status, 7, r => r.Connected && !r.Message.Contains("熄灭"));
        await Hold("release", status with { AllowOutput = false }, 4, r => !r.Connected);
        await Hold("resume", status with { Generation = 2 }, 25, r => r.Connected);
        Console.WriteLine($"PASS display suite, {worker.Frames} completed transfers, {worker.Renders} draws.");
    }

    private sealed class Workspace : IDisposable
    {
        internal string Folder { get; } = Directory.CreateTempSubdirectory("LumaPanel").FullName;
        internal string Video => Directory.CreateDirectory(Path.Combine(Folder, "video")).FullName;
        public void Dispose() => Directory.Delete(Folder, true);
    }
}
