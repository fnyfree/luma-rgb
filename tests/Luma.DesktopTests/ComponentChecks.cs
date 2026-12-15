using Luma.Windows.Hardware;
using Luma.Core.Hardware;
using System.Net;
using System.Net.Sockets;
using System.IO;
using System.Net.Http;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

internal static class ComponentChecks
{
    private sealed class Reply(byte[] bytes, bool downgrade = false) : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
        {
            Requests++;
            if (message.RequestUri?.AbsoluteUri != ComponentStore.Driver.Url)
                throw new Exception("Unexpected download destination.");
            if (downgrade) message.RequestUri = new Uri("http://invalid.example/component");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { RequestMessage = message, Content = new ByteArrayContent(bytes) });
        }
    }

    public static void Offline(Action<bool, string> verify)
    {
        var root = Directory.CreateTempSubdirectory("LumaComponents");
        try
        {
            var data = Path.Combine(root.FullName, "Data");
            var store = new ComponentStore(root.FullName, data);
            var driver = ComponentStore.Driver;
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
        }
        finally { root.Delete(true); }
    }

    public static void Verify(string assets, bool noDetect)
    {
        var root = Path.Combine(Path.GetTempPath(), "luma-" + Guid.NewGuid().ToString("N"));
        var bundle = Path.Combine(root, "Components");
        Directory.CreateDirectory(bundle);
        try
        {
            var store = new ComponentStore(root, Path.Combine(root, "Data"));
            foreach (var entry in new[] { ComponentStore.Engine, ComponentStore.Driver })
            {
                string file = Path.Combine(bundle, entry.Name);
                File.Copy(Path.Combine(assets, entry.Name), file);
                if (store.Inspect(entry) != PackageState.Bundled) throw new IOException("Digest or length mismatch");
                Console.WriteLine($"Verified {entry.Name}  {entry.Size}");
            }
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
