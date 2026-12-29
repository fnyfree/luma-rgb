using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

// Both HTTP and UDP terminate in memory. The transport refuses a partial
// override so a fixture cannot accidentally direct packets to a real host.
internal static class WledChecks
{
    private const string Address = "192.168.100.59";
    private const string Info = """
        {"brand":"WLED","ver":"0.15.1","name":"private-strip","mac":"private-mac",
        "udpport":21324,"live":false,"liveseg":-1,"leds":{"count":491,"lc":1}}
        """;

    private sealed class Endpoint : HttpMessageHandler
    {
        internal int Calls;
        internal HttpStatusCode Status = HttpStatusCode.OK;
        internal string Body = Info;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (request.Method != HttpMethod.Get || request.RequestUri?.AbsoluteUri != $"http://{Address}/json/info" ||
                request.Content != null || request.Headers.Authorization != null)
                throw new Exception("Unexpected request to simulated WLED");
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) });
        }
    }

    private sealed class Packets : WledOutput.ISender
    {
        internal readonly List<byte[]> Frames = [];
        internal bool Closed, Fail, Short;
        public ValueTask<int> Send(ReadOnlyMemory<byte> packet, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Closed) throw new ObjectDisposedException(nameof(Packets));
            if (Fail) throw new SocketException(10054);
            Frames.Add(packet.ToArray());
            return ValueTask.FromResult(packet.Length - (Short ? 1 : 0));
        }
        public void Dispose() => Closed = true;
    }

    private sealed class Clock : TimeProvider
    {
        internal long Seconds;
        public override long GetTimestamp() => Seconds * TimestampFrequency;
    }

    private static void Fails<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T e) when (!e.Message.Contains(Address) && !e.Message.Contains("private-")) { return; }
        throw new Exception($"Missing or unsanitized WLED failure {typeof(T).Name}");
    }

    internal static void Run(Action<bool, string> check)
    {
        var defaults = new Preferences();
        var scenes = SceneFile.Parse(Encoding.UTF8.GetBytes("""
            {"1":{"n":"Mint","wledAddress":"192.168.100.59","bri":144,"seg":[{"col":[[1,2,3]]}]}}
            """));
        check(scenes.Scenes.Length == 1 && !Encoding.UTF8.GetString(SceneFile.Export(scenes.Scenes)).Contains(Address),
            "WLED profile import cannot carry an endpoint into an exported scene");
        var optedIn = (defaults with { WledAddress = Address }).Validate();
        var environment = new OutputFactory.EnvironmentState(false, false, false, false, false);
        check(defaults.WledAddress == null && !Preferences.Selectable(OutputKind.Wled) &&
            !OutputFactory.Automatic(environment, false, false, false).Kinds.Any() &&
            OutputFactory.Automatic(environment, false, false, false, wled: true).Kinds.SequenceEqual([OutputKind.Wled]) &&
            !OutputFactory.Automatic(environment with { Signal = true }, false, false, false, wled: true).Kinds.Any() &&
            OutputFactory.Automatic(environment with { OpenRgb = true }, true, true, true, wled: true)
                .Kinds.SequenceEqual([OutputKind.OpenRgb]), "WLED is opt-in, Auto-only and respects existing lighting owners");
        check(PanelHost.Merge(optedIn, defaults, defaults with { Power = false }) == (optedIn with { Power = false }) &&
            PanelHost.Merge(optedIn, optedIn, defaults) == defaults &&
            !OutputWorker.SameConnection(defaults with { Output = OutputKind.Wled }, optedIn with { Output = OutputKind.Wled }) &&
            OutputWorker.SameConnection(defaults with { Output = OutputKind.Ene }, optedIn with { Output = OutputKind.Ene }),
            "a WLED edit renews only its sender and survives unrelated panel edits");
        var endpoint = new Endpoint();
        using var http = new HttpClient(endpoint);
        var wire = new Packets();
        var time = new Clock();
        int sockets = 0;
        WledOutput Connect(string address = Address) => WledOutput.ConnectAsync(address, default, http, ip =>
        {
            if (!ip.Equals(IPAddress.Parse(Address))) throw new Exception("Incorrect destination");
            sockets++;
            return wire;
        }, time).GetAwaiter().GetResult();
        foreach (var invalid in new[] { "", "127.0.0.1", "192.168.1.255", "10.0.0.0", "172.15.1.1", "172.32.2.1",
            "10.1", "010.0.1.1", "10.1.1.2:80", "192.168.1.1/", "fe80::1", "::ffff:192.168.1.1",
            "224.0.0.251", "wled.local", "169.254.1.5", "8.8.8.8", "http://10.1.1.2", "10.1.2.3\r\n" })
        {
            Fails<InvalidDataException>(() => (defaults with { WledAddress = invalid }).Validate());
            Fails<OutputIOException>(() => Connect(invalid));
        }
        Fails<ArgumentException>(() => WledOutput.ConnectAsync(Address, default, http).GetAwaiter().GetResult());
        check(endpoint.Calls == 0 && sockets == 0 && new[] { "10.0.0.1", "172.16.1.254", "172.31.4.9", Address }
            .All(WledProtocol.PrivateAddress), "WLED rejects hosts, URLs, public, ambiguous and broadcast addresses before I/O");

        foreach (var bad in new[] { "{}", "[1]", "?", Info.Replace("491", "0"), Info.Replace("491", "1957"),
            Info.Replace("21324", "6742"), Info.Replace("WLED", "other"), Info.Replace("-1", "0"),
            Info.Replace("\"lc\":1", "\"lc\":2"), Info.Replace("false", "null"), Info.Replace("491", "\"491\""),
            Info.Replace("\"count\":491", "\"count\":491,\"count\":1"), new string('x', WledProtocol.MaxInfo + 1) })
        {
            endpoint.Body = bad;
            Fails<OutputIOException>(() => Connect());
        }
        endpoint.Body = Info.Replace("false", "true");
        Fails<DeviceBusyException>(() => Connect());
        endpoint.Body = Info;
        endpoint.Status = HttpStatusCode.Redirect;
        Fails<OutputIOException>(() => Connect());
        endpoint.Status = HttpStatusCode.OK;
        check(sockets == 0 && wire.Frames.Count == 0, "unknown, busy, segmented, oversized and redirected responses cannot open UDP");

        foreach (int count in new[] { 1, 489, 490, 491, 978, 979, WledProtocol.Maximum })
        {
            var packets = WledProtocol.Allocate(count);
            WledProtocol.Fill(packets, new(1, 2, 3));
            int offset = 0;
            foreach (var p in packets)
            {
                int header = count <= 490 ? 2 : 4;
                if (p.Length > 1472 || p[0] != header || p[1] != 6 || (p.Length - header) % 3 != 0 ||
                    header == 4 && p[2] * 256 + p[3] != offset) throw new Exception("WLED framing");
                for (int j = header; j < p.Length; j += 3)
                {
                    if (p[j] != 1 || p[j + 1] != 2 || p[j + 2] != 3) throw new Exception("RGB order");
                    offset++;
                }
            }
            check(offset == count && packets.Length <= 4, $"WLED {count} pixels fit bounded DRGB/DNRGB packets with exact indices");
        }
        using var output = Connect();
        var device = output.Devices.Single();
        check(sockets == 1 && device.LedCount == 491 && wire.Frames.Count == 0 &&
            OutputHistory.ExclusionKind(device.Id) == OutputKind.Wled && !device.ToString().Contains(Address) &&
            !device.ToString().Contains("private-"), "discovery is read-only and private endpoint data never enters the device report");
        Rgb mint = new(1, 111, 72);
        void Send(Rgb color, string[]? excluded = null) => output.ApplyAsync(color, excluded ?? [], default).AsTask().GetAwaiter().GetResult();
        Send(mint);
        time.Seconds = 1;
        Send(mint);
        check(wire.Frames.Count == 2 && !output.NeedsWrite, "WLED drops duplicate frames between renewals");
        time.Seconds = 2;
        if (!output.NeedsWrite) throw new Exception("Renewal not due");
        Send(mint);
        Send(mint, [device.Id]);
        check(wire.Frames.Count == 6 && wire.Frames.Skip(4).All(p => p.AsSpan(4).IndexOfAnyExcept((byte)0) < 0),
            "heartbeat renews a static scene and exclusion sends black over the whole strip");
        wire.Short = true;
        Fails<OutputIOException>(() => Send(mint));
        wire.Short = false;
        wire.Fail = true;
        Fails<OutputIOException>(() => Send(mint));
        wire.Fail = false;
        Send(Rgb.Black);
        int sent = wire.Frames.Count;
        output.Dispose();
        check(sent == 9 && wire.Closed && wire.Frames.Count == sent &&
            wire.Frames[^1].AsSpan(4).IndexOfAnyExcept((byte)0) < 0,
            "a partial WLED frame is retried and release sends no extra command");
    }
}
