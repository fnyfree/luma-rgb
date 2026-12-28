using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using Luma.Core.Hardware;

namespace Luma.Windows.Hardware;

// Only an explicitly configured private IPv4 address reaches this transport.
// One bounded, read-only request before sending. No probing adjacent hosts,
// redirects, proxies, credentials, configuration writes or permanent effects.
internal sealed class WledOutput : ILightOutput
{
    internal interface ISender : IDisposable
    {
        ValueTask<int> Send(ReadOnlyMemory<byte> packet, CancellationToken token);
    }

    private sealed class Sender : ISender
    {
        private readonly Socket _socket;
        internal Sender(IPAddress address)
        {
            _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                _socket.EnableBroadcast = false;
                _socket.Ttl = 1;
                _socket.Connect(address, WledProtocol.Port);
            }
            catch { _socket.Dispose(); throw; }
        }
        public ValueTask<int> Send(ReadOnlyMemory<byte> packet, CancellationToken token) =>
            _socket.SendAsync(packet, SocketFlags.None, token);
        public void Dispose() => _socket.Dispose();
    }

    private static class Local
    {
        internal static readonly HttpClient Client = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false, Credentials = null,
            MaxResponseHeadersLength = 8, PooledConnectionLifetime = TimeSpan.Zero,
            ConnectCallback = async (context, token) =>
            {
                var endpoint = context.DnsEndPoint;
                if (endpoint.Port != 80 || !WledProtocol.PrivateAddress(endpoint.Host)) throw new HttpRequestException();
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    socket.Ttl = 1;
                    await socket.ConnectAsync(IPAddress.Parse(endpoint.Host), 80, token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        })
        {
            Timeout = TimeSpan.FromMilliseconds(1800), MaxResponseContentBufferSize = WledProtocol.MaxInfo
        };
    }

    private readonly ISender _sender;
    private readonly TimeProvider _time;
    private readonly byte[][] _packets;
    private Rgb? _last;
    private long _sentAt;
    private bool _disposed;
    public bool IsAvailable => !_disposed;
    public bool NeedsWrite => !_last.HasValue ||
        _time.GetElapsedTime(_sentAt) >= TimeSpan.FromSeconds(WledProtocol.RenewalSeconds);
    public string Description => "WLED  ·  UDP 单播";
    public IReadOnlyList<LightDevice> Devices { get; }

    private WledOutput(string address, int leds, ISender sender, TimeProvider time)
    {
        _time = time;
        _sender = sender;
        _packets = WledProtocol.Allocate(leds);
        Devices = [new LightDevice(LightDevice.Key("wled", address), "WLED 灯带", "局域网  ·  UDP 单播", leds,
            DeviceClass.Strip) { Command = new() }];
    }

    internal static async Task<WledOutput> ConnectAsync(string address, CancellationToken token,
        HttpClient? simulated = null, Func<IPAddress, ISender>? sender = null, TimeProvider? time = null)
    {
        // A test must replace both transports, never just the discovery request.
        if ((simulated == null) != (sender == null)) throw new ArgumentException();
        if (!WledProtocol.PrivateAddress(address))
            throw new OutputIOException(OutputProblem.Rejected, "请输入 WLED 的局域网 IPv4 地址。");
        token.ThrowIfCancellationRequested();
        try
        {
            // Parse only the fields needed to frame output. Never retain
            // or log the returned hostname, MAC, IP, SSID or device name.
            byte[] info = await (simulated ?? Local.Client)
                .GetByteArrayAsync($"http://{address}/json/info", token).ConfigureAwait(false);
            int count = WledProtocol.ReadInfo(info);
            token.ThrowIfCancellationRequested();
            var ip = IPAddress.Parse(address);
            var socket = sender == null ? new Sender(ip) : sender(ip);
            try { return new(address, count, socket, time ?? TimeProvider.System); }
            catch { socket.Dispose(); throw; }
        }
        catch (Exception error) when (error is SocketException or HttpRequestException ||
            error is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw new OutputIOException(OutputProblem.Disconnected, "未能读取 WLED 设备信息。请检查地址和局域网连接。");
        }
    }

    public async ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellation.ThrowIfCancellationRequested();
        var device = Devices[0];
        if (ZoneSelection.Muted(device.Id, excluded)) color = Rgb.Black;
        if (_last == color && !NeedsWrite) return;
        if (_last != color) WledProtocol.Fill(_packets, color);
        _last = null;
        try
        {
            foreach (var packet in _packets)
            {
                cancellation.ThrowIfCancellationRequested();
                if (await _sender.Send(packet, cancellation).ConfigureAwait(false) != packet.Length)
                    throw new OutputIOException(OutputProblem.Io, "WLED 灯光数据未完整发出。");
            }
        }
        catch (SocketException)
        {
            throw new OutputIOException(OutputProblem.Disconnected, "WLED 连接已断开，请检查局域网。");
        }
        _last = color;
        _sentAt = _time.GetTimestamp();
        device.Command!.Completed(color);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Do not send a release command that could immediately turn lights
        // back on. Let the receiver's short realtime lease expire naturally.
        _sender.Dispose();
    }
}
