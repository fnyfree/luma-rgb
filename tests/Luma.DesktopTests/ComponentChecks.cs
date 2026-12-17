using Luma.Windows.Hardware;
using Luma.Core.Hardware;
using System.Net;
using System.Net.Sockets;
using System.IO;
using System.Net.Http;
using Luma.Windows.Services;
using Luma.Windows.Pages;

namespace Luma.DesktopTests;

internal static class ComponentChecks
{
    private sealed class Reply(byte[] bytes, bool downgrade = false, Stream? stream = null,
        ComponentPackage? expected = null) : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
        {
            Requests++;
            var package = expected ?? ComponentStore.Driver;
            if (message.RequestUri?.AbsoluteUri != package.Url)
                throw new Exception("Unexpected download destination.");
            if (downgrade) message.RequestUri = new Uri("http://invalid.example/component");
            var response = new HttpResponseMessage(HttpStatusCode.OK)
                { RequestMessage = message, Content = stream == null ? new ByteArrayContent(bytes) : new StreamContent(stream) };
            if (stream != null) response.Content.Headers.ContentLength = package.Size;
            return Task.FromResult(response);
        }
    }

    private sealed class Interrupted : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new HttpIOException(HttpRequestError.ResponseEnded, "connection reset"));
    }

    public static void Offline(Action<bool, string> verify)
    {
        var root = Directory.CreateTempSubdirectory("LumaComponents");
        try
        {
            var data = Path.Combine(root.FullName, "Data");
            var store = new ComponentStore(root.FullName, data);
            var driver = ComponentStore.Driver;
            var local = Path.Combine(root.FullName, "not-a-dll.bin");
            byte[] fixture = [0x19, 0x27, 0x30];
            var api = new ComponentFile("not-a-dll.bin", fixture.Length,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fixture)));
            verify(PawnBus.InspectLibrary(local, api) == PawnLibrary.Missing &&
                PawnBus.InspectLibrary(api.Path, api) == PawnLibrary.Unreadable,
                "missing and unsafe library paths stay distinct before opening any executable code");
            File.WriteAllBytes(local, [0x19, 0x27, 0x31]);
            verify(PawnBus.InspectLibrary(local, api) == PawnLibrary.Different,
                "the wrong library hash is rejected even when file size matches");
            File.WriteAllBytes(local, fixture);
            using (var locked = File.Open(local, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                verify(PawnBus.InspectLibrary(local, api) == PawnLibrary.Unreadable,
                    "a locked library yields a diagnostic without a load attempt");
            verify(PawnBus.InspectLibrary(local, api) == PawnLibrary.Verified,
                "a fresh local check succeeds after replacement and releases the verification handle");
            File.Delete(local);
            verify(store.Inspect(driver) == PackageState.Missing && !Directory.Exists(data),
                "component status is local and does not create files");
            var bundle = Directory.CreateDirectory(Path.Combine(root.FullName, "Components"));
            File.WriteAllText(Path.Combine(bundle.FullName, driver.Name), "wrong");
            verify(store.Inspect(driver) == PackageState.Damaged, "damaged offline package is not eligible for setup");
            void Refuse(ComponentPackage package, Reply reply, int expected)
            {
                try
                {
                    store.DownloadAsync(package, null, default, reply).GetAwaiter().GetResult();
                    throw new Exception("Download should have been refused.");
                }
                catch (InvalidDataException) { }
                if (reply.Requests != expected) throw new Exception("Unexpected outgoing request.");
            }
            Refuse(driver with { Url = "https://invalid.example/" }, new Reply([]), 0);
            Refuse(driver, new Reply([1]), 1);
            var fake = new byte[driver.Size];
            Refuse(driver, new Reply(fake, true), 1);
            Refuse(driver, new Reply(fake), 1);
            verify(!Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories).Any(),
                "foreign URLs, downgraded requests, forged sizes and wrong digests fail without residue");
            foreach (var response in new Stream[] { new Interrupted(), new MemoryStream([1, 2]) })
            {
                try
                {
                    store.DownloadAsync(driver, null, default, new Reply([], stream: response)).GetAwaiter().GetResult();
                    throw new Exception("Accepted interrupted transfer");
                }
                catch (HttpRequestException e)
                {
                    verify(DevicesPage.TransferError(e, false, false).Contains("下载中断") &&
                        LogEvent.Failure(LogArea.PawnIoDownload, e).State == LogState.Interrupted &&
                        !Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories).Any(),
                        "lost network stream or early EOF reports network failure without partial files");
                }
            }
            var broken = Directory.CreateDirectory(Path.Combine(root.FullName, "配置冲突"));
            File.WriteAllText(Path.Combine(broken.FullName, "Hardware"), "keep");
            using var notSent = new Reply([]);
            try
            {
                new ComponentStore(root.FullName, broken.FullName).DownloadAsync(driver, null, default, notSent)
                    .GetAwaiter().GetResult();
                throw new Exception("Ignored Hardware path conflict");
            }
            catch (IOException e)
            {
                verify(notSent.Requests == 0 && DevicesPage.TransferError(e, false, false).Contains("Hardware") &&
                    File.ReadAllText(Path.Combine(broken.FullName, "Hardware")) == "keep",
                    "a conflicting file under the data directory is a local error and is not overwritten");
            }
            verify(DevicesPage.TransferError(new HttpRequestException(null, null, HttpStatusCode.Forbidden), false, false).Contains("403") &&
                DevicesPage.TransferError(new UnauthorizedAccessException(), false, false).Contains("0x80070005") &&
                DevicesPage.TransferError(new IOException("", unchecked((int)0x80070070)), false, false).Contains("空间不足") &&
                DevicesPage.TransferError(new OperationCanceledException(), false, true).Contains("取消"),
                "HTTP, directory permissions, disk capacity and explicit cancellation have distinct remedies");
            try { store.Import(driver, Path.Combine(bundle.FullName, driver.Name), default); throw new Exception("Imported bad file"); }
            catch (InvalidDataException)
            {
                verify(!Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories).Any(),
                    "an unverified local installer never enters the package cache");
            }
            CheckLog(verify);

            OwnedEngine.PrepareProfile(data);
            using var profile = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(data, "OpenRGB", "OpenRGB.json")));
            var filters = profile.RootElement.GetProperty("Detectors").GetProperty("detectors");
            verify(!profile.RootElement.GetProperty("Server").GetProperty("all_controllers").GetBoolean() &&
                !filters.GetProperty("Govee").GetBoolean() && !filters.GetProperty("Philips Hue").GetBoolean() &&
                filters.EnumerateObject().All(property => !property.Value.GetBoolean()),
                "isolated engine does not opt into network lighting or re-export unrelated devices");
            try { OwnedEngine.PrepareProfile(data); throw new Exception("Overwrote a profile."); }
            catch (IOException) { verify(true, "existing third-party settings are never overwritten"); }
            var mixed = Path.Combine(root.FullName, "Mixed");
            OwnedEngine.PrepareProfile(mixed, reserveAura: true);
            using var isolated = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(mixed, "OpenRGB", "OpenRGB.json")));
            verify(!filters.TryGetProperty("ASUS Aura Motherboard", out _) &&
                !isolated.RootElement.GetProperty("Detectors").GetProperty("detectors").GetProperty("ASUS Aura Motherboard").GetBoolean(),
                "only a companion reserving direct USB omits the ASUS Aura Motherboard detector");
            verify(!filters.GetProperty("MSI Mystic Light Common").GetBoolean() &&
                !filters.GetProperty("MSI Mystic Light X870").GetBoolean() &&
                !filters.TryGetProperty("MSI Mystic Light MS_7D75", out _),
                "a fresh companion avoids both zeroing 0076 detectors before the first scan");
            foreach (bool preserve in new[] { true, false })
            {
                var custom = Path.Combine(root.FullName, preserve ? "Mystic" : "Takeover");
                OwnedEngine.PrepareProfile(custom, preserveMsi: preserve);
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(custom, "OpenRGB", "OpenRGB.json")));
                var choices = doc.RootElement.GetProperty("Detectors").GetProperty("detectors");
                verify(new[] { "Common", "X870", "MS_7D75", "MS_7E86" }.All(name =>
                        choices.TryGetProperty("MSI Mystic Light " + name, out var enabled) == preserve &&
                        (!preserve || !enabled.GetBoolean())) &&
                    !choices.EnumerateObject().Any(p => p.Name.Contains("SteelSeries") || p.Name.Contains("GPU")),
                    $"explicit MSI preserve={preserve} affects only the pinned motherboard detectors");
            }

            var command = OwnedEngine.Command(bundle.FullName, data, 6742, false);
            verify(!command.UseShellExecute && command.CreateNoWindow && command.Environment["APPDATA"] == data &&
                command.Environment["PATH"] == Environment.SystemDirectory &&
                command.ArgumentList.Contains("127.0.0.1") && command.ArgumentList.Contains("--noautoconnect") &&
                !command.ArgumentList.Contains("--nodetect") && !command.ArgumentList.Contains("--gui"),
                "companion uses isolated local settings and loopback with no elevation or GUI");
            try { OwnedEngine.Command(bundle.FullName, data, 0, false); throw new Exception("accepted port 0"); }
            catch (InvalidDataException) { }
            using var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            int port = ((IPEndPoint)socket.LocalEndpoint).Port;
            verify(OwnedEngine.OwnsListener(Environment.ProcessId, port) &&
                !OwnedEngine.OwnsListener(Environment.ProcessId + 1, port),
                "the loopback listener must belong to the expected process");
            try { HardwareEngine.CheckPort(port); throw new Exception("accepted a port in use"); }
            catch (IOException) { }
            socket.Stop();
            HardwareEngine.CheckPort(port);
            verify(true, "refuses occupied and invalid ports before starting a companion");
            var idle = new OutputFactory.EnvironmentState(false, false, true, false, true);
            verify(HardwareEngine.Blocked(idle) == null && HardwareEngine.Blocked(idle, true) != null &&
                HardwareEngine.Blocked(idle with { Signal = true }) != null &&
                HardwareEngine.Blocked(idle with { IGame = true }) != null &&
                HardwareEngine.Blocked(idle with { OpenRgb = true }) != null &&
                HardwareEngine.Blocked(idle with { IdleGroup = false }) != null,
                "active controllers and in-flight vendor requests keep ownership");
            var active = idle with { MysticLight = true };
            verify(HardwareEngine.ScanPolicy(active, null) == true &&
                HardwareEngine.ScanPolicy(active, true) == true && HardwareEngine.ScanPolicy(idle, true) == true &&
                HardwareEngine.ScanPolicy(idle, null) == null && HardwareEngine.ScanPolicy(idle, false) == false,
                "automatic scan protects active Mystic Light and keeps the stricter choice through both checks");
            foreach (var (other, problem) in new[]
            {
                (active, OutputProblem.Busy),
                (idle with { Fusion = true }, OutputProblem.Fusion),
                (idle with { SteelSeries = true }, OutputProblem.SteelSeries)
            })
            {
                try { HardwareEngine.ScanPolicy(other, false); throw new Exception("Allowed a competing scan."); }
                catch (DeviceBusyException ex) { verify(ex.Problem == problem, "scanner refuses a competing controller"); }
            }
            var main = new AuraInterface("", 0x19AF, 0xFF72, 0x00A1, 65, 65, 0);
            verify(new ushort[] { 0x18F3, 0x1939, 0x19AF, 0x1AA6, 0x1BED }
                    .All(pid => HardwareEngine.CanReserveAura(main with { Product = pid })) &&
                !HardwareEngine.CanReserveAura(main with { Product = 0x1867 }) &&
                !HardwareEngine.CanReserveAura(main with { Product = 0xFFFF }) &&
                !HardwareEngine.CanReserveAura(main with { OutputSize = 64 }) &&
                !HardwareEngine.CanReserveAura(main with { Error = 5 }),
                "only the five matching ASUS Aura Motherboard interfaces are eligible for mixed ownership");
        }
        finally { root.Delete(true); }
    }

    private static void CheckLog(Action<bool, string> verify)
    {
        const string secret = @"C:\Users\private\SerialABC\person@email.test https://example.test/path?key=abcdef";
        var log = new DiagnosticLog();
        log.Add(LogEvent.Failure(LogArea.OpenRgbDownload, new HttpRequestException(secret, null, HttpStatusCode.BadGateway)));
        log.Add(LogEvent.Failure(LogArea.Settings, new UnauthorizedAccessException(secret)));
        log.Add(LogEvent.Connection(new(ConnectionState.Ready, secret, [new(secret, secret, secret, 24)])));
        string text = log.Format();
        verify(text.Contains("502") && text.Contains("0x80070005") && text.Contains("灯区 1") &&
            !new[] { "private", "SerialABC", "email", "https", "abcdef", "Users", "C:\\" }.Any(text.Contains),
            "diagnostics never serialize usernames, paths, serials, URLs, controller names or exception messages");
        var partial = new DeviceReport(ConnectionState.Ready, secret,
            Enumerable.Repeat(new LightDevice(secret, secret, secret, 8, DeviceClass.Memory), 5).ToArray())
        {
            Skipped = [new(new(secret, secret, secret, 0, DeviceClass.Graphics), secret)]
        };
        log.Add(LogEvent.Connection(partial));
        verify(log.Format().Contains("部分连接  灯区 5  跳过 1"),
            "five connected zones and a skip must not be reported as a clean success");
        for (int i = 0; i < 200; i++)
        {
            log.Add(new(LogArea.Sdk, LogState.Ok, Devices: i));
            log.Add(new(LogArea.Sdk, LogState.Ok, Devices: i));
        }
        text = log.Format();
        verify(text.Split('\n').Length == DiagnosticLog.Capacity + 2 && !text.Contains("0x80070005") &&
            text.Contains("灯区 120") && text.Contains("灯区 199"), "diagnostics coalesce repeats and evict the oldest events");
    }

    public static void Verify(string assets, bool noDetect, bool online, bool driverOnly)
    {
        var root = Path.Combine(Path.GetTempPath(), "luma-" + Guid.NewGuid().ToString("N"));
        var bundle = Path.Combine(root, "Components");
        Directory.CreateDirectory(bundle);
        try
        {
            var store = new ComponentStore(root, Path.Combine(root, "Data"));
            var app = Directory.CreateDirectory(Path.Combine(root, "便携版 空目录")).FullName;
            var imported = new ComponentStore(app, Path.Combine(root, "本机 导入"));
            var downloaded = new ComponentStore(app, Path.Combine(root, "下载 缓存"));
            var readOnly = new ComponentStore(root, Path.Combine(root, "冲突"));
            File.WriteAllText(Path.Combine(root, "冲突"), "keep");
            if (driverOnly)
            {
                if (noDetect || Directory.EnumerateFileSystemEntries(assets).Count() != 2)
                    throw new Exception("Only the signed driver setup and its manifest belong in the offline bundle.");
                using var manifest = typeof(ComponentStore).Assembly.GetManifestResourceStream("Luma.Hardware.Native.json")!;
                using var expected = new MemoryStream();
                manifest.CopyTo(expected);
                if (!File.ReadAllBytes(Path.Combine(assets, "manifest.json")).SequenceEqual(expected.ToArray()))
                    throw new Exception("Native component manifest differs from the embedded copy.");
            }
            foreach (var entry in driverOnly ? new[] { ComponentStore.Driver } : new[] { ComponentStore.Engine, ComponentStore.Driver })
            {
                string file = Path.Combine(bundle, entry.Name);
                File.Copy(Path.Combine(assets, entry.Name), file);
                if (store.Inspect(entry) != PackageState.Bundled || readOnly.Inspect(entry) != PackageState.Bundled)
                    throw new IOException("Digest or length mismatch");
                if (imported.Inspect(entry) != PackageState.Missing) throw new Exception("Unexpected initial cache");
                string renamed = Path.Combine(root, "官方安装包 (1)" + Path.GetExtension(file));
                File.Copy(file, renamed);
                imported.Import(entry, renamed, default);
                if (imported.Inspect(entry) != PackageState.Downloaded) throw new Exception("Import not reusable");
                using var fixture = online ? null : new Reply([], stream: File.OpenRead(file), expected: entry);
                downloaded.DownloadAsync(entry, null, default, fixture).GetAwaiter().GetResult();
                if (downloaded.Inspect(entry) != PackageState.Downloaded) throw new Exception("Download not reusable");
                var saved = Path.Combine(root, "下载 缓存", "Hardware", "Packages", entry.Name);
                using (File.Open(saved, FileMode.Open, FileAccess.Read, FileShare.Read))
                    downloaded.DownloadAsync(entry, null, default, new Reply([], stream: File.OpenRead(file), expected: entry))
                        .GetAwaiter().GetResult();
                using (File.Open(saved, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    try
                    {
                        downloaded.DownloadAsync(entry, null, default, new Reply([], stream: File.OpenRead(file), expected: entry))
                            .GetAwaiter().GetResult();
                        throw new Exception("Overwrote a locked cache file");
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                if (downloaded.Inspect(entry) != PackageState.Downloaded ||
                    Directory.EnumerateFiles(root, "*.partial", SearchOption.AllDirectories).Any())
                    throw new Exception("Cache not preserved after failure");
                Console.WriteLine($"Verified {entry.Name} {entry.Size} bytes, bundle, import, {(online ? "HTTPS" : "simulated HTTP")}, cache and locked file handling");
            }
            if (driverOnly)
            {
                try
                {
                    store.OpenInstallerAsync(ComponentStore.Engine, default).GetAwaiter().GetResult();
                    throw new Exception("The service installation path must not exist.");
                }
                catch (InvalidDataException) { }
                Console.WriteLine("Verified native manifest and driver-only package. No service installer.");
                return;
            }
            imported.Prepare(default);
            downloaded.Prepare(default);
            var path = store.Prepare(default);
            Console.WriteLine($"Verified {ComponentStore.List.Files.Count} extracted files against the independent portable release");
            if (store.Prepare(default) != path) throw new IOException("Runtime was not reused");
            if (noDetect)
            {
                CheckServer(path).GetAwaiter().GetResult();
                new UpstreamRelay().Verify(path, Path.Combine(root, "Relay")).GetAwaiter().GetResult();
            }
            File.WriteAllText(Path.Combine(path, "extra.dll"), "fixture");
            try { store.Prepare(default); throw new Exception("Unexpected runtime file accepted"); }
            catch (InvalidDataException) { }
            File.Delete(Path.Combine(path, "extra.dll"));
            using (var handle = File.OpenWrite(Path.Combine(path, "OpenRGB.exe"))) handle.WriteByte(0);
            try { store.Prepare(default); throw new Exception("Corrupt executable accepted"); }
            catch (InvalidDataException) { }
            Console.WriteLine("Refused extra DLL and corrupted executable. No hardware access or installation.");
        }
        finally
        {
            if (Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) &&
                Path.GetFileName(root).StartsWith("luma-", StringComparison.Ordinal)) Directory.Delete(root, true);
        }
    }

    private static async Task CheckServer(string folder)
    {
        var environment = OutputFactory.Inspect();
        if (environment.Signal || environment.OpenRgb || environment.IGame)
            throw new Exception("Existing desktop controller found. Skip isolated SDK test.");
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var timeout = new CancellationTokenSource(12000);
        var token = timeout.Token;
        using (var child = OwnedEngine.Start(folder, port, token, noDetection: true))
        {
            for (;;)
            {
                if (child.Exited) throw new Exception($"Engine exited with code {child.ExitCode:X8}");
                try
                {
                    using var sdk = await OpenRgbOutput.ConnectAsync(port, token, allowEmpty: true);
                    if (sdk.Version != 6 || sdk.Devices.Count + sdk.Skipped.Count != 0 || sdk.OnlyMemory ||
                        sdk.ExcludesMotherboards || !OwnedEngine.OwnsListener(child.Id, port) ||
                        OutputFactory.Inspect().SoleEnginePid != child.Id)
                        throw new Exception("Wrong no-detect handshake");
                    Console.WriteLine("Official OpenRGB 1.1 --nodetect accepted SDK 6 handshake, ACKs and count. No device requests.");
                    break;
                }
                catch (IOException e) when (e.InnerException is SocketException)
                { await Task.Delay(150, token); }
            }
        }
        probe.Start();
        probe.Stop();
        Console.WriteLine("Owned engine shutdown released its loopback port.");
    }
}
