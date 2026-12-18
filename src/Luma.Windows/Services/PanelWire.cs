using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Microsoft.Win32.SafeHandles;

namespace Luma.Windows.Services;

// A local presentation window is disposable. Only the tray process owns the settings,
// scheduler, RGB transports and LCD. There is no network listener or remote command line.
internal enum PanelOp
{
    Welcome, Ready, Show, Hide, Close, Exit, Notice, State, Devices, Screen, Color, Minute,
    Edit, Refresh, Save, WatchHome, WatchScreen, ReconnectScreen, ToggleClip, Seek, RestartClip, Theme,
    StartEngine, StopEngine, ReservedEngineInstall, InstallDriver, CancelEngine, EngineDone, HeaderTest, ConfigureHeaders,
    Record, ReadLog, RefreshReceiver, ReadOutputValues, CheckHandoff, ReadyHandoff, BusyHandoff
}

internal sealed record PanelPosition(int Page, double Left, double Top, double Width, double Height, bool Maximized);
internal sealed record EngineView(bool Busy, bool Installing, bool Running, string? Status, bool PreservingMsi = false);
internal sealed record PanelPacket(PanelOp Op,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Number = 0,
    string? Text = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsPreviewReuse { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HidShape? DisplayHid { get; init; }
    // Server state version carried by Welcome/State packets that include settings; the
    // view echoes the last version it accepted so the owner knows its real merge base.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Version { get; init; }
    public PanelPosition? Position { get; init; }
    public Preferences? Settings { get; init; }
    public string? Folder { get; init; }
    public string? SaveProblem { get; init; }
    public string? TrayWarning { get; init; }
    public LightingState? State { get; init; }
    public DateTime? NextChange { get; init; }
    public DeviceReport? Devices { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public HeaderPhase HeaderTest { get; init; }
    public HeaderLength[]? Lengths { get; init; }
    public LogEvent? Event { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChangingHeaders { get; init; }
    public EngineView? Engine { get; init; }
    public ScreenReport? Screen { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Paused { get; init; }
    public Rgb? Color { get; init; }
}

internal sealed class PanelWire : IDisposable
{
    private const int MaxHeader = 2 * 1024 * 1024;
    private const int ReusePreview = -1; // Screen only. Width zero still clears the image.
    private static readonly JsonSerializerOptions Format = new()
    {
        MaxDepth = 24, AllowDuplicateProperties = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true
    };
    private readonly PipeStream _stream;
    private readonly Channel<PanelPacket> _outgoing = Channel.CreateBounded<PanelPacket>(new BoundedChannelOptions(128)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.Wait
    });
    private readonly Task _writer;
    private readonly byte[] _prefix = new byte[8];
    private byte[] _json = new byte[8192];
    private byte[]? _pixels;
    private ScreenPreview? _preview;
    private volatile bool _reuseEnabled;
    private int _closed;
    private PanelPacket? _nextPreview;

    private PanelWire(PipeStream stream)
    {
        _stream = stream;
        _writer = Task.Run(WriteLoop);
    }

    public static string Name(Guid id) => "LumaView-" + id.ToString("N");

    // CurrentUserOnly at BOTH ends checks account and elevation on Windows.
    // Also bind the connection to the exact launched child and owner PIDs.
    public static NamedPipeServerStream Listen(Guid id) =>
        new(Name(id), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 65536, 65536);

    public static async Task<PanelWire> Accept(NamedPipeServerStream server, int pid, CancellationToken token)
    {
        await server.WaitForConnectionAsync(token).ConfigureAwait(false);
        if (!GetNamedPipeClientProcessId(server.SafePipeHandle, out int actual) || actual != pid)
            throw new IOException("窗口进程身份不符。");
        return new PanelWire(server);
    }

    public static async Task<PanelWire> Connect(Guid id, int pid, CancellationToken token)
    {
        var client = new NamedPipeClientStream(".", Name(id), PipeDirection.InOut,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous,
            System.Security.Principal.TokenImpersonationLevel.Identification);
        try
        {
            await client.ConnectAsync(6000, token).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out int actual) || actual != pid)
                throw new IOException("托盘进程身份不符。");
            using var owner = Process.GetProcessById(pid);
            using var self = Process.GetCurrentProcess();
            if (owner.SessionId != self.SessionId || Environment.ProcessPath == null ||
                !string.Equals(owner.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                throw new IOException("托盘进程路径不符。");
            return new PanelWire(client);
        }
        catch { client.Dispose(); throw; }
    }

    public void Send(PanelPacket message)
    {
        if (Volatile.Read(ref _closed) != 0) return;
        // An older host ignores this optional property. An older panel never advertises it.
        if (message.Op == PanelOp.Ready && _stream is NamedPipeClientStream)
        {
            _reuseEnabled = true;
            message = message with { SupportsPreviewReuse = true };
        }
        // One outstanding frame is enough, including when the window is temporarily busy.
        if (message.Op == PanelOp.Screen && Interlocked.Exchange(ref _nextPreview, message) != null) return;
        if (!_outgoing.Writer.TryWrite(message)) Dispose();
    }

    private async Task WriteLoop()
    {
        using var packet = new MemoryStream(1024);
        using var json = new Utf8JsonWriter(packet);
        byte[]? pixels = null;
        ScreenPreview? sent = null;
        try
        {
            await foreach (var item in _outgoing.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                var value = item.Op == PanelOp.Screen ? Interlocked.Exchange(ref _nextPreview, null) ?? item : item;
                var image = value.Op == PanelOp.Screen ? value.Screen?.Preview : null;
                // Compare after coalescing, against the image actually delivered on this pipe.
                // Each Publish creates a fresh identity even when it recycles the pixel buffer.
                bool reuse = image != null && ReferenceEquals(image, sent) && _reuseEnabled &&
                    _stream is NamedPipeServerStream;
                // Reserve the length/width prefix and send it with the JSON in one pipe write.
                packet.Position = 8;
                json.Reset();
                JsonSerializer.Serialize(json, value, Format);
                json.Flush();
                int length = checked((int)packet.Position);
                if (length - 8 > MaxHeader) throw new InvalidDataException();
                var buffer = packet.GetBuffer();
                BinaryPrimitives.WriteInt32LittleEndian(buffer, length - 8);
                BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4), reuse ? ReusePreview : image?.PixelWidth ?? 0);
                await _stream.WriteAsync(buffer.AsMemory(0, length)).ConfigureAwait(false);
                if (image != null && !reuse)
                {
                    pixels ??= new byte[TrccProtocol.PixelBytes];
                    image.CopyTo(pixels);
                    await _stream.WriteAsync(pixels).ConfigureAwait(false);
                }
                if (value.Op == PanelOp.Screen)
                {
                    sent = image;
                    if (sent == null) pixels = null;
                }
            }
        }
        catch (Exception) { Dispose(); }
    }

    public async Task<PanelPacket> Receive(CancellationToken token = default)
    {
        await _stream.ReadExactlyAsync(_prefix, token).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32LittleEndian(_prefix);
        int width = BinaryPrimitives.ReadInt32LittleEndian(_prefix.AsSpan(4));
        if (size < 2 || size > MaxHeader || width is not (0 or 240 or 320 or ReusePreview) ||
            width == ReusePreview && (!_reuseEnabled || _stream is not NamedPipeClientStream || _preview == null))
            throw new InvalidDataException("窗口数据长度异常。");
        if (_json.Length < size) _json = new byte[size];
        await _stream.ReadExactlyAsync(_json.AsMemory(0, size), token).ConfigureAwait(false);
        var message = JsonSerializer.Deserialize<PanelPacket>(_json.AsSpan(0, size), Format)
            ?? throw new InvalidDataException();
        if (width == 0)
        {
            if (message.Op == PanelOp.Ready && _stream is NamedPipeServerStream)
                _reuseEnabled = message.SupportsPreviewReuse;
            if (message.Op == PanelOp.Screen)
            {
                _preview = null;
                _pixels = null;
            }
            return message;
        }
        if (message.Screen == null || message.Op != PanelOp.Screen) throw new InvalidDataException();
        if (width != ReusePreview)
        {
            _pixels ??= new byte[TrccProtocol.PixelBytes];
            await _stream.ReadExactlyAsync(_pixels, token).ConfigureAwait(false);
            _preview = ScreenPreview.Publish(_preview, width, _pixels);
        }
        return message with { Screen = message.Screen with { Preview = _preview } };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _outgoing.Writer.TryComplete();
        _stream.Dispose();
    }

    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);
}
