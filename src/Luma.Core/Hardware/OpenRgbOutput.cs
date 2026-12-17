using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Luma.Core.Hardware;

/// <summary>IPv4 loopback only. SDK 6 uses stable wire IDs and per-request results. Older peers use indices.</summary>
public sealed partial class OpenRgbOutput : IHeaderOutput, IAnimatedOutput
{
    private readonly TcpClient _socket = new() { NoDelay = true };
    private readonly List<Endpoint> _endpoints = [];
    private readonly List<SkippedLight> _skipped = [];
    // Reuse a single send buffer for the header and typical color payload. With
    // TCP_NODELAY, splitting every frame causes two socket submissions per device.
    private readonly byte[] _outgoing = new byte[4096];
    private readonly byte[] _incoming = new byte[16];
    private readonly byte[] _ack = new byte[8];
    private byte[]? _readAhead;
    private ReadOnlyMemory<byte> _pending;
    private readonly Dictionary<int, int> _counts = [];
    private byte[]? _notification;
    private readonly record struct Reply(int Id, int Code, int Status, long Received);
    private Channel<Reply>? _replies;
    private readonly Reply[] _group = new Reply[8];
    private bool _canBatch;
    private bool _serial;
    private int _expecting;
    private int _writing;
    private volatile bool _disconnected;
    private NetworkStream _stream = null!;
    private long _nextModeWrite;
    private long _pendingDirect;
    // Use the same monotonic source as the animation clock. A low-resolution
    // tick counter can round a pair of short intervals below the board gate.
    internal static long ClockMs => IAnimatedOutput.ClockMs;
    internal Func<long> ModeClock { get; set; } = static () => ClockMs;
    private Endpoint[]? _mixedOrder;
    public const int ModeIntervalMs = 100;
    internal bool ModePending { get; private set; }
    internal long PendingAt => ModePending ? _nextModeWrite : _pendingDirect;
    long IAnimatedOutput.PendingAt => PendingAt;
    private int _resendReceiver;
    internal bool NeedsWrite => ModePending || _pendingDirect != 0 || Volatile.Read(ref _resendReceiver) != 0;
    bool ILightOutput.NeedsWrite => NeedsWrite;
    bool ILightOutput.ReuseWriteDeadline => true;

    // A sleeping receiver can miss its first frame even though the server
    // acknowledged it. Invalidate its cache only on the normal writer thread.
    public bool RequestReceiverRefresh()
    {
        if (!IsAvailable || !Devices.Any(SteelSeriesUsb.CanResend)) return false;
        Interlocked.Exchange(ref _resendReceiver, 1);
        return true;
    }

    private sealed record Endpoint(int Index, LightDevice Info, SdkWrite[] Writes)
    {
        internal Rgb? Last;
        internal HeaderPhase Phase;
        internal bool Failed;
        internal uint Mask;
        internal string[]? LastExclusions;
        internal bool IndependentZones;
        internal SdkWrite[]? ZoneFrames;
        internal int MinSpacing;
        internal long AvailableAt;

        internal SdkWrite[] BuildZones()
        {
            var zones = new SdkWrite[Info.Sections.Length];
            for (int i = 0; i < zones.Length; i++)
            {
                int count = Info.Sections[i].Count;
                var body = new byte[10 + 4 * count];
                BinaryPrimitives.WriteInt32LittleEndian(body, body.Length);
                BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), i);
                BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(8), checked((ushort)count));
                zones[i] = new(1051, body, 10);
            }
            return zones;
        }

        internal uint Disabled(string[] excluded)
        {
            if (Info.Sections.Length == 0 || excluded.Length == 0) return 0;
            if (ReferenceEquals(LastExclusions, excluded)) return Mask;
            uint disabled = 0;
            for (int i = 0; i < Info.Sections.Length; i++)
                if (excluded.Contains(Info.Sections[i].Id)) disabled |= 1u << i;
            return disabled;
        }
    }

    private OpenRgbOutput() { }
    public int Version { get; private set; }
    public IReadOnlyList<LightDevice> Devices { get; private set; } = [];
    public IReadOnlyList<SkippedLight> Skipped { get; private set; } = [];
    public string Description => $"OpenRGB v{Version}  ·  {Devices.Count} 台设备";
    public bool OnlyMemory { get; private set; }
    // True only for a complete, current SDK 6 inventory. Include skipped and hidden
    // controllers in the check: they may still own a physical transport.
    public bool ExcludesMotherboards { get; private set; }
    public bool IsAvailable
    {
        get
        {
            try
            {
                if (_disconnected || _socket.Client is not { Connected: true } socket) return false;
                // SDK 6 broadcasts frame notifications even with client flags set to zero.
                // Only the receive loop may consume those notifications and acknowledgements.
                return Version >= 6 || !socket.Poll(0, SelectMode.SelectRead);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { return false; }
        }
    }

    public static async Task<OpenRgbOutput> ConnectAsync(int port, CancellationToken cancellation, bool allowEmpty = false,
        string? localBoard = null, bool preserveMsiBoard = false)
    {
        var client = new OpenRgbOutput();
        try
        {
            await client._socket.ConnectAsync(IPAddress.Loopback, port, cancellation).ConfigureAwait(false);
            client._stream = client._socket.GetStream();
            await client.DiscoverAsync(cancellation, localBoard, preserveMsiBoard).ConfigureAwait(false);
            if (!allowEmpty && client.Devices.Count + client.Skipped.Count == 0)
                throw new OutputIOException(OutputProblem.NoDevices, "引擎已连接，尚未发现设备。请检查硬件权限或驱动。");
            if (client.Version >= 6) client.StartReader();
            return client;
        }
        catch (SocketException ex)
        {
            client.Dispose();
            throw new IOException($"OpenRGB 暂未连接，请检查扩展引擎或本机端口 {port}。", ex);
        }
        catch { client.Dispose(); throw; }
    }

    private async Task DiscoverAsync(CancellationToken ct, string? localBoard, bool preserveMsiBoard)
    {
        await SendAsync(0, 40, BitConverter.GetBytes(6), ct).ConfigureAwait(false);
        Version = Math.Min(6, Number(await ReceiveAsync(0, 40, ct).ConfigureAwait(false)));
        if (Version < 1) throw new InvalidDataException("需要 OpenRGB SDK 协议版本 1 或更高。");
        if (Version >= 6)
        {
            // Keep legacy reads exact: IsAvailable uses socket.Poll to detect unsolicited
            // changes on those versions. SDK 6 has a single dedicated notification reader.
            _readAhead = new byte[4096];
            await ReceiveAsync(0, 51, ct).ConfigureAwait(false); // server name
            await AckAsync(0, 40, ct).ConfigureAwait(false);
            // No subscriptions, remote config, profile management or local-client privileges.
            await SendAsync(0, 52, new byte[4], ct).ConfigureAwait(false);
            _ = Number(await ReceiveAsync(0, 53, ct).ConfigureAwait(false));
            await AckAsync(0, 52, ct).ConfigureAwait(false);
        }
        await SendAsync(0, 50, "Luma RGB\0"u8.ToArray(), ct).ConfigureAwait(false);
        await AckAsync(0, 50, ct).ConfigureAwait(false);
        await SendAsync(0, 0, [], ct).ConfigureAwait(false);
        var ids = await ReceiveAsync(0, 0, ct).ConfigureAwait(false);
        await AckAsync(0, 0, ct).ConfigureAwait(false);
        int count = ids.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(ids) : -1;
        if (count is < 0 or > 128 || ids.Length != (Version >= 6 ? 4 + 4 * count : 4))
            throw new InvalidDataException("OpenRGB 设备列表无效。");
        OnlyMemory = count > 0;
        ExcludesMotherboards = Version == 6 && count > 0;
        var seen = new HashSet<int>();
        var keyCounts = new Dictionary<string, int>();
        var request = Version >= 6 ? Array.Empty<byte>() : BitConverter.GetBytes(Version);
        int remaining = 16 * 1024 * 1024;
        int sectionBudget = 512;
        for (int i = 0; i < count; i++)
        {
            int id = Version >= 6 ? BinaryPrimitives.ReadInt32LittleEndian(ids.AsSpan(4 + 4 * i)) : i;
            if (!seen.Add(id)) throw new InvalidDataException("OpenRGB 返回重复设备编号。");
            await SendAsync(id, 1, request, ct).ConfigureAwait(false);
            var body = await ReceiveAsync(id, 1, ct).ConfigureAwait(false);
            await AckAsync(id, 1, ct).ConfigureAwait(false);
            if ((remaining -= body.Length) < 0) throw new InvalidDataException("设备列表过大。");
            OpenRgbController controller;
            try { controller = OpenRgbController.Parse(body, Version, localBoard); }
            catch (Exception e) when (e is EndOfStreamException or InvalidDataException)
            {
                // Packet boundaries and ACK have already been verified. This descriptor alone is unusable.
                OnlyMemory = false;
                ExcludesMotherboards = false;
                _skipped.Add(SkippedLight.Known(new($"invalid-{i}", $"OpenRGB 设备 {i + 1}", "", 0), SkipCause.InvalidDescriptor));
                continue;
            }
            var device = controller.Device;
            _counts[id] = device.LedCount;
            OnlyMemory &= device.Category == DeviceClass.Memory;
            ExcludesMotherboards &= device.Category is not (DeviceClass.Motherboard or DeviceClass.Other);
            int copies = keyCounts.GetValueOrDefault(device.Id) + 1;
            keyCounts[device.Id] = copies;
            if (device.Sections.Length > sectionBudget) device = device with { Sections = [], Headers = [] };
            sectionBudget -= device.Sections.Length;
            if (copies > 1) device = device with
            {
                Id = $"{device.Id}-{copies}",
                Sections = device.Sections.Select(s => s with { Id = $"{s.Id}-{copies}" }).ToArray(),
                Headers = []
            };
            if (preserveMsiBoard && device.Category == DeviceClass.Motherboard &&
                string.Equals(device.Detail, "MSI", StringComparison.OrdinalIgnoreCase))
            {
                // An exclusion in the normal device UI means black. Reservation
                // must never select a mode, send black or expose a resize target.
                _skipped.Add(SkippedLight.Known(device with { Headers = [], Sections = [] }, SkipCause.ReservedMsi));
            }
            else if (controller.Reason is { } cause)
            {
                if (cause == SkipCause.InactiveHeaders && device.Headers.Length == 0) cause = SkipCause.ZeroLength;
                _skipped.Add(SkippedLight.Known(device, cause));
                if (device.Headers.Length > 0) _inactiveBoards.Add(new(id, device, []));
            }
            else _endpoints.Add(new(id, device, controller.Writes)
            {
                IndependentZones = controller.IndependentZones && device.Sections.Length != 0,
                MinSpacing = controller.IndependentZones ? AuraSpacing(device.Sections) : 0
            });
        }
        // A mixed SDK connection has more than one cadence. Track only
        // successful, individual commands there. Single-rate connections
        // already have a worker counter and need no extra measurements.
        bool mixed = _endpoints.Count > 1 && (_endpoints.Any(e => e.MinSpacing > 0)
            || _endpoints.Any(e => e.Info.UniformColor) && _endpoints.Any(e => !e.Info.UniformColor));
        for (int i = 0; i < _endpoints.Count; i++)
        {
            var endpoint = _endpoints[i];
            var info = endpoint.Info with { Command = new() };
            // An identity collision cannot be resolved safely on a later, fresh SDK connection.
            if (info.Headers.Length != 0 && keyCounts[info.Id] > 1) info = info with { Headers = [] };
            if (mixed) info = info with { Delivery = new() };
            _endpoints[i] = endpoint with { Info = info };
        }
        _inactiveBoards.RemoveAll(board => keyCounts[board.Info.Id] > 1);
        for (int i = 0; i < _skipped.Count; i++)
        {
            var skipped = _skipped[i];
            if (skipped.Device.Headers.Length > 0 && keyCounts[skipped.Device.Id] > 1)
                _skipped[i] = SkippedLight.Known(skipped.Device with { Headers = [] }, SkipCause.ZeroLength);
        }
        Snapshot();
    }

    private void Snapshot()
    {
        _canBatch = CanBatch();
        // Include the observed transfer overhead in the scheduling window,
        // leaving a little tolerance above the minimum acceptance interval.
        Devices = _endpoints.Where(e => !e.Failed).Select(e => _canBatch && e.MinSpacing > 0
            ? e.Info with { BreathWindowMs = AuraProtocol.Window(e.MinSpacing) }
            : e.Info).ToArray();
        Skipped = _skipped.ToArray();
        // Only change command order for automatic ticks. Keep UI topology,
        // setup, explicit colors and shutdown in their original SDK order.
        _mixedOrder = Devices.Any(device => !device.UniformColor) && Devices.Any(device => device.UniformColor)
            ? _endpoints.OrderBy(endpoint => endpoint.Info.UniformColor).ToArray() : null;
    }

    public ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken cancellation) =>
        ApplyFrameAsync(color, excluded, HeaderPhase.None, null, cancellation);

    public ValueTask ApplyAsync(Rgb color, string[] excluded, HeaderPhase phase, CancellationToken cancellation) =>
        ApplyFrameAsync(color, excluded, phase, null, cancellation);

    // Only automatic intermediate ticks may be coalesced. Explicit colors,
    // changes to excluded zones and shutdown still drain through the normal path.
    internal ValueTask ApplyAnimationAsync(Rgb color, string[] excluded, HeaderPhase phase,
        CancellationToken cancellation, AnimationSample sample) =>
        ApplyFrameAsync(color, excluded, phase, null, cancellation, sample);

    ValueTask IAnimatedOutput.ApplyAnimationAsync(Rgb color, string[] excluded, HeaderPhase phase,
        CancellationToken cancellation, AnimationSample sample) =>
        ApplyAnimationAsync(color, excluded, phase, cancellation, sample);

    /// <summary>Address one known controller without sending a mode, color or blackout to its peers.</summary>
    public ValueTask ApplyDeviceAsync(string deviceId, Rgb color, CancellationToken cancellation)
    {
        if (!Devices.Any(d => d.Id == deviceId)) throw new IOException("请选择当前已连接的设备。");
        return ApplyFrameAsync(color, [], HeaderPhase.None, deviceId, cancellation);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ApplyFrameAsync(Rgb color, string[] excluded, HeaderPhase phase, string? deviceId,
        CancellationToken cancellation, AnimationSample? sample = null)
    {
        bool animation = sample.HasValue;
        if (!IsAvailable) throw new IOException("OpenRGB 设备列表已变动，正在重新连接。");
        // One writer per whole frame, taken before any shared buffer is assembled: a
        // concurrent public call — global or targeted — fails here instead of
        // interleaving its fragments between another sender's per-command ACK slots
        // or disposing the connection out from under the legitimate sender.
        if (Interlocked.CompareExchange(ref _writing, 1, 0) != 0)
            throw new InvalidOperationException("OpenRGB 输出必须依次发送。");
        try
        {
            if (deviceId == null)
            {
                ModePending = false;
                _pendingDirect = 0;
            }
            if (deviceId == null && Volatile.Read(ref _resendReceiver) != 0 &&
                Interlocked.Exchange(ref _resendReceiver, 0) != 0)
                foreach (var endpoint in _endpoints)
                    if (!endpoint.Failed && SteelSeriesUsb.CanResend(endpoint.Info) && !excluded.Contains(endpoint.Info.Id))
                        endpoint.Last = null;
            if (_canBatch && excluded.Length == 0 && phase == HeaderPhase.None && deviceId == null)
            {
                var plan = PrepareDirect(color, sample);
                if (plan.HasValue)
                {
                    if (plan.Value.Count != 0)
                        await SendDirectAsync(color, excluded, cancellation, plan.Value).ConfigureAwait(false);
                    return;
                }
            }
            bool changed = false, wroteMode = false;
            var order = animation ? _mixedOrder : null;
            for (int i = 0; i < _endpoints.Count; i++)
            {
                var endpoint = order?[i] ?? _endpoints[i];
                if (endpoint.Failed || deviceId != null && endpoint.Info.Id != deviceId) continue;
                var disabled = excluded.Contains(endpoint.Info.Id);
                var current = disabled ? Rgb.Black : color;
                var test = disabled || endpoint.Info.Headers.Length == 0 ? HeaderPhase.None : phase;
                var mask = endpoint.Disabled(excluded);
                if (mask != 0 && mask == uint.MaxValue >> (32 - endpoint.Info.Sections.Length))
                    current = Rgb.Black;
                if (endpoint.Last == current && endpoint.Mask == mask && endpoint.Phase == test)
                {
                    endpoint.LastExclusions = excluded;
                    continue;
                }
                if (endpoint.Info.UniformColor)
                {
                    // Pixels have already gone out on a mixed animation. If the
                    // 100 ms mode limit expires within one Windows timer tick,
                    // use this gap rather than waiting for another whole frame.
                    // Otherwise coalesce intermediate changes. Never delay black.
                    long wait = _nextModeWrite - ModeClock();
                    if (!wroteMode && current != Rgb.Black && wait > 0)
                    {
                        if (order != null && wait > 16 && endpoint.Last.HasValue && endpoint.Mask == mask &&
                            ReferenceEquals(endpoint.LastExclusions, excluded))
                        {
                            ModePending = true;
                            continue;
                        }
                        await Task.Delay((int)Math.Min(ModeIntervalMs, wait), cancellation).ConfigureAwait(false);
                    }
                    wroteMode = true;
                }
                try
                {
                    long started = endpoint.Info.Delivery == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
                    // Send a full frame on transitions, diagnostics and blackouts.
                    // Only omit zones already confirmed black in the last frame.
                    bool partial = endpoint.IndependentZones && mask != 0 && animation &&
                        test == HeaderPhase.None && endpoint.Phase == test && endpoint.Mask == mask &&
                        endpoint.Last.HasValue && endpoint.Last != Rgb.Black && current != Rgb.Black;
                    if (partial)
                    {
                        var zones = endpoint.ZoneFrames ??= endpoint.BuildZones();
                        try
                        {
                            for (int z = 0; z < zones.Length; z++)
                            {
                                if ((mask & (1u << z)) != 0) continue;
                                zones[z].Paint(current);
                                await SendWriteAsync(endpoint.Index, zones[z], cancellation).ConfigureAwait(false);
                            }
                        }
                        catch (RejectedCommand)
                        {
                            // A valid refusal leaves the reply stream aligned. Repair
                            // this frame and keep using full writes on this connection.
                            partial = endpoint.IndependentZones = false;
                        }
                    }
                    if (!partial)
                    {
                        foreach (var write in endpoint.Writes)
                        {
                            if (write.Once && endpoint.Last.HasValue) continue;
                            write.Paint(current, endpoint.Info.Sections, mask);
                            if (test != HeaderPhase.None && write.Code == 1050)
                                PaintHeaders(write, endpoint.Info.Headers, test, excluded);
                            await SendWriteAsync(endpoint.Index, write, cancellation).ConfigureAwait(false);
                        }
                    }
                    endpoint.Info.Command!.Completed(current, test != HeaderPhase.None ? CommandKind.HeaderTest :
                        mask != 0 && current != Rgb.Black ? CommandKind.PartialColor : CommandKind.Color);
                    endpoint.Info.Delivery?.Written(started, animation);
                    if (endpoint.MinSpacing != 0)
                        endpoint.AvailableAt = ModeClock() + endpoint.MinSpacing;
                    endpoint.Last = current;
                    endpoint.Phase = test;
                    endpoint.LastExclusions = excluded;
                    endpoint.Mask = mask;
                }
                catch (RejectedCommand e)
                {
                    endpoint.Failed = true;
                    changed = true;
                    _skipped.Add(SkippedLight.Known(endpoint.Info, SkipCause.Rejected, e.Status));
                    if (deviceId != null) { Snapshot(); throw; }
                }
                catch
                {
                    // An interrupted serial command can leave a partial ACK in the
                    // stream. Never let it satisfy a later command on this connection.
                    Dispose();
                    throw;
                }
            }
            if (wroteMode) _nextModeWrite = ModeClock() + ModeIntervalMs;
            if (changed) Snapshot();
            if (Devices.Count == 0) throw new OutputIOException(OutputProblem.Rejected, "没有设备接受本次调色，请检查设备报告。");
        }
        finally
        {
            Volatile.Write(ref _writing, 0);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SendWriteAsync(int index, SdkWrite write, CancellationToken cancellation)
    {
        if (_disconnected) throw new IOException("OpenRGB 设备列表已变动，正在重新连接。");
        if (_replies != null) BeginRequest(1);
        await SendAsync(index, write.Code, write.Body, cancellation).ConfigureAwait(false);
        await AckAsync(index, write.Code, cancellation).ConfigureAwait(false);
    }

    private static void PaintHeaders(SdkWrite frame, SdkHeader[] headers, HeaderPhase phase, string[] excluded)
    {
        foreach (var header in headers)
        {
            if (header.Count == 0 || excluded.Contains(header.Section)) continue;
            var rgb = AuraProtocol.HeaderColor((byte)(header.Number - 1), phase, default);
            var pixels = frame.Body.AsSpan(frame.ColorStart + header.First * 4, header.Count * 4);
            SdkWrite.Fill(pixels, rgb);
        }
    }

    // SDK 6 dispatches writes by controller. Combine only established, independent
    // direct updates. Mode selection, resizing, diagnostic phases and targeted writes
    // retain the serial request/acknowledgement path.
    private bool CanBatch()
    {
        if (_serial || Version != 6 || _endpoints.Count < 2 || _endpoints.Count > _group.Length) return false;
        int size = 0;
        foreach (var e in _endpoints)
        {
            if (e.Failed || e.Writes is not [{ Once: true }, { Code: 1050, ColorStart: 6 }]) return false;
            size += 16 + e.Writes[1].Body.Length;
            if (size > _outgoing.Length) return false;
        }
        return true;
    }

    internal void UseSerialWrites()
    {
        _serial = true;
        Snapshot();
    }

    internal sealed class BatchTimeout(OperationCanceledException error)
        : OperationCanceledException(error.Message, error, error.CancellationToken);

    // On the measured Aura firmware, a full update holds the USB device
    // for about 4 ms per 20 LEDs (one packet minimum per lit zone). Keep
    // other controllers moving while the last frame is still on the wire.
    private static int AuraSpacing(LightSection[] sections)
    {
        int reports = 0;
        foreach (var section in sections) reports += (section.Count + 19) / 20;
        return AuraProtocol.MinSpacing(reports);
    }

    private readonly record struct Batch(int Size, int Slots, int Count, long Start, long Tick, bool Animation, Rgb BoardColor);

    private Batch? PrepareDirect(Rgb color, AnimationSample? sample)
    {
        foreach (var e in _endpoints)
            if (!e.Last.HasValue || e.Phase != HeaderPhase.None ||
                e.LastExclusions is not { Length: 0 }) return null;
        int offset = 0, slots = 0, count = 0;
        long now = ModeClock();
        // A blackout always supersedes both targets, even halfway through a window.
        Rgb boardColor = color != Rgb.Black && sample is { Effect: Effect.Breathe, BoardColor: Rgb retained }
            ? retained : color;
        for (int slot = 0; slot < _endpoints.Count; slot++)
        {
            var e = _endpoints[slot];
            var target = e.MinSpacing > 0 ? boardColor : color;
            if (e.Last == target) continue;
            if (sample is { Effect: Effect.Breathe } && target != Rgb.Black &&
                e.MinSpacing > 0 && now < e.AvailableAt)
            {
                if (_pendingDirect == 0 || e.AvailableAt < _pendingDirect) _pendingDirect = e.AvailableAt;
                continue;
            }
            slots |= 1 << slot;
            count++;
            var pixels = e.Writes[1];
            var packet = _outgoing.AsSpan(offset, 16 + pixels.Body.Length);
            WriteHeader(packet, e.Index, pixels.Code, pixels.Body.Length);
            pixels.Body.AsSpan(0, 6).CopyTo(packet[16..]);
            SdkWrite.Fill(packet[22..], target);
            offset += packet.Length;
        }
        return new Batch(offset, slots, count, System.Diagnostics.Stopwatch.GetTimestamp(), now, sample.HasValue, boardColor);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SendDirectAsync(Rgb color, string[] excluded, CancellationToken cancellation, Batch plan)
    {
        try
        {
            BeginRequest(plan.Count);
            await _stream.WriteAsync(_outgoing.AsMemory(0, plan.Size), cancellation).ConfigureAwait(false);
            _group[0] = await NextReplyAsync(cancellation).ConfigureAwait(false);
            // Different controllers may answer in any order. Require exactly one
            // acknowledgement per wire ID before publishing the new state.
            int seen = 0;
            bool changed = false;
            for (int i = 0; i < plan.Count; i++)
            {
                var reply = _group[i];
                int slot = 0;
                while (slot < _endpoints.Count && _endpoints[slot].Index != reply.Id) slot++;
                if ((plan.Slots & (1 << slot)) == 0 || reply.Code != 1050 || (seen & (1 << slot)) != 0)
                    throw new InvalidDataException("OpenRGB 应答与命令不符。");
                if (reply.Status == 4) throw new IOException("设备编号已更改，正在重新连接。");
                seen |= 1 << slot;
                var e = _endpoints[slot];
                if (reply.Status != 0)
                {
                    e.Failed = changed = true;
                    _skipped.Add(SkippedLight.Known(e.Info, SkipCause.Rejected, reply.Status));
                }
                else
                {
                    e.Last = e.MinSpacing > 0 ? plan.BoardColor : color;
                    e.Info.Command!.Completed(e.Last.Value);
                    e.LastExclusions = excluded;
                    e.AvailableAt = plan.Tick + e.MinSpacing;
                    // A late board response must not be counted as RAM or GPU latency.
                    e.Info.Delivery?.Written(plan.Start, plan.Animation, reply.Received);
                }
            }
            if (changed) Snapshot();
            if (Devices.Count == 0) throw new OutputIOException(OutputProblem.Rejected, "没有设备接受本次调色，请检查设备报告。");
        }
        catch (OperationCanceledException e) when (cancellation.IsCancellationRequested)
        {
            Dispose();
            throw new BatchTimeout(e);
        }
        catch
        {
            // Do not let a late reply satisfy a later frame after timeout or desync.
            Dispose();
            throw;
        }
    }

    private void BeginRequest(int count)
    {
        if (_disconnected) throw new IOException("OpenRGB 已断开连接。");
        if (Interlocked.CompareExchange(ref _expecting, count, 0) != 0)
            throw new InvalidOperationException("OpenRGB 输出必须依次发送。");
    }

    private sealed class RejectedCommand(int status) : IOException(SkippedLight.Explain(SkipCause.Rejected, status))
    {
        internal int Status { get; } = status;
    }

    private async ValueTask AckAsync(int index, int code, CancellationToken ct)
    {
        if (Version < 6) return;
        Reply reply;
        if (_replies == null)
        {
            if (await HeaderAsync(index, 10, ct).ConfigureAwait(false) != 8)
                throw new InvalidDataException("OpenRGB 应答长度无效。");
            reply = await ReadReplyAsync(index, ct).ConfigureAwait(false);
        }
        else reply = await NextReplyAsync(ct).ConfigureAwait(false);
        if (reply.Id != index || reply.Code != code)
            throw new InvalidDataException("OpenRGB 应答与命令不符。");
        if (reply.Status == 4) throw new IOException("设备编号已更改，正在重新连接。");
        if (reply.Status != 0) throw new RejectedCommand(reply.Status);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<Reply> NextReplyAsync(CancellationToken ct)
    {
        try { return await _replies!.Reader.ReadAsync(ct).ConfigureAwait(false); }
        catch (ChannelClosedException e)
        {
            throw new IOException(e.InnerException?.Message ?? "OpenRGB 已断开连接。", e.InnerException);
        }
    }

    private async ValueTask<Reply> ReadReplyAsync(int id, CancellationToken ct)
    {
        await ReadExactAsync(_ack, ct).ConfigureAwait(false);
        return new(id, BinaryPrimitives.ReadInt32LittleEndian(_ack), BinaryPrimitives.ReadInt32LittleEndian(_ack.AsSpan(4)),
            System.Diagnostics.Stopwatch.GetTimestamp());
    }

    private void StartReader()
    {
        _replies = Channel.CreateBounded<Reply>(new BoundedChannelOptions(1)
            { SingleWriter = true, SingleReader = true });
        _ = ReadUpdatesAsync(_replies.Writer);
    }

    private async Task ReadUpdatesAsync(ChannelWriter<Reply> writer)
    {
        try
        {
            while (true)
            {
                var (id, code, size) = await NextHeaderAsync(default).ConfigureAwait(false);
                if (code != 10 || size != 8)
                    throw new InvalidDataException("OpenRGB 设备列表或应答已改变，正在重新连接。");
                int remaining = Interlocked.Decrement(ref _expecting);
                if ((uint)remaining >= _group.Length) throw new InvalidDataException("OpenRGB 返回意外应答。");
                var reply = await ReadReplyAsync(id, default).ConfigureAwait(false);
                // The final channel write makes earlier replies visible to the single
                // sender. One wakeup per frame even if the peer sends a packet per LED strip.
                if (remaining != 0) _group[remaining] = reply;
                else if (!writer.TryWrite(reply)) throw new InvalidDataException("OpenRGB 返回重复应答。");
            }
        }
        catch (Exception e)
        {
            _disconnected = true;
            writer.TryComplete(e);
            _socket.Dispose();
        }
    }

    private static void WriteHeader(Span<byte> header, int index, int code, int size)
    {
        "ORGB"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], index);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], code);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], size);
    }

    private ValueTask SendAsync(int index, int code, byte[] body, CancellationToken ct)
    {
        WriteHeader(_outgoing, index, code, body.Length);
        if (body.Length > _outgoing.Length - 16) return SendLargeAsync(body, ct);
        body.AsSpan().CopyTo(_outgoing.AsSpan(16));
        return _stream.WriteAsync(_outgoing.AsMemory(0, 16 + body.Length), ct);
    }

    private async ValueTask SendLargeAsync(byte[] body, CancellationToken ct)
    {
        await _stream.WriteAsync(_outgoing.AsMemory(0, 16), ct).ConfigureAwait(false);
        await _stream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    // Discovery hands this same byte stream to ReadUpdatesAsync, including any partial
    // notification following the last descriptor ACK. Never wait for a full buffer.
    // The single reader always awaits each operation exactly once. Recycle its state
    // machines instead of allocating them again for every asynchronous socket read.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ReadExactAsync(Memory<byte> target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_pending.IsEmpty)
        {
            int take = Math.Min(_pending.Length, target.Length);
            _pending[..take].CopyTo(target);
            _pending = _pending[take..];
            target = target[take..];
        }
        if (target.IsEmpty) return;
        if (_readAhead is not { } buffer || target.Length >= buffer.Length)
        {
            await _stream.ReadExactlyAsync(target, ct).ConfigureAwait(false);
            return;
        }
        int count = 0;
        do
        {
            int bytes = await _stream.ReadAsync(buffer.AsMemory(count), ct).ConfigureAwait(false);
            if (bytes == 0) throw new EndOfStreamException();
            count += bytes;
        } while (count < target.Length);
        buffer.AsMemory(0, target.Length).CopyTo(target);
        _pending = buffer.AsMemory(target.Length, count - target.Length);
    }

    private async ValueTask<int> HeaderAsync(int index, int code, CancellationToken ct)
    {
        var (actualId, actualCode, size) = await NextHeaderAsync(ct).ConfigureAwait(false);
        if (actualId != index || actualCode != code)
            throw new InvalidDataException("OpenRGB 设备或应答已变动，请重新连接。");
        return size;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<(int Id, int Code, int Size)> NextHeaderAsync(CancellationToken ct)
    {
        while (true)
        {
            await ReadExactAsync(_incoming, ct).ConfigureAwait(false);
            int id = BinaryPrimitives.ReadInt32LittleEndian(_incoming.AsSpan(4));
            int code = BinaryPrimitives.ReadInt32LittleEndian(_incoming.AsSpan(8));
            int size = BinaryPrimitives.ReadInt32LittleEndian(_incoming.AsSpan(12));
            if (!_incoming.AsSpan(0, 4).SequenceEqual("ORGB"u8) || size is < 0 or > 4_194_304)
                throw new InvalidDataException("OpenRGB 数据包无效。");
            // The SDK listener can open before the initial USB scan finishes. Drop
            // that partial inventory, but leave the engine running for a fresh scan.
            if (id == 0 && (code is 100 or 101 or 103 && size == 0 ||
                code == 102 && size is >= 11 and <= 65545))
                throw new DeviceBusyException("OpenRGB 正在更新设备列表，稍后将自动重新连接。", OutputProblem.SdkScanning);
            if (Version < 6 || code != 1150) return (id, code, size);

            // 1150 SignalUpdate may arrive before an ACK, after one, or while the
            // scene is static. A zone resize, hidden controller or other layout
            // change MUST still force re-discovery before the next write.
            if (size < 10) throw new InvalidDataException("OpenRGB 状态通知过短。");
            _notification ??= new byte[4096];
            await ReadExactAsync(_notification.AsMemory(0, 10), ct).ConfigureAwait(false);
            int reason = BinaryPrimitives.ReadInt32LittleEndian(_notification.AsSpan(4));
            int colors = BinaryPrimitives.ReadUInt16LittleEndian(_notification.AsSpan(8));
            bool resizing = reason == 3 && _resizeTarget?.Index == id && size >= 16;
            if (BinaryPrimitives.ReadInt32LittleEndian(_notification) != size || (!resizing && reason is not (0 or 1)) ||
                (reason == 0 && (size != 10 + colors * 4 || _counts.TryGetValue(id, out var old) && old != colors)) ||
                (reason == 1 && size < 16))
                throw new InvalidDataException($"OpenRGB 灯区已改变（{reason}），正在重新连接。");
            int left = size - 10;
            // The layout above is validated, but we do not use the echoed RGBX pixels.
            // Advance over any already buffered payload without copying it a second time.
            int buffered = Math.Min(left, _pending.Length);
            _pending = _pending[buffered..];
            left -= buffered;
            while (left > 0)
            {
                int chunk = Math.Min(left, _notification.Length);
                await ReadExactAsync(_notification.AsMemory(0, chunk), ct).ConfigureAwait(false);
                left -= chunk;
            }
        }
    }

    private async ValueTask<byte[]> ReceiveAsync(int index, int code, CancellationToken ct)
    {
        int size = await HeaderAsync(index, code, ct).ConfigureAwait(false);
        var data = new byte[size];
        await ReadExactAsync(data, ct).ConfigureAwait(false);
        return data;
    }

    private static int Number(ReadOnlySpan<byte> bytes) =>
        bytes.Length == 4 ? BinaryPrimitives.ReadInt32LittleEndian(bytes) : throw new InvalidDataException("整数长度错误。");

    public static LightDevice ParseController(byte[] bytes) => ParseController(bytes, out _);

    public static LightDevice ParseController(byte[] bytes, out string? reason, int version = 1)
    {
        var parsed = OpenRgbController.Parse(bytes, version);
        reason = parsed.Reason is { } cause ? SkippedLight.Explain(cause) : null;
        return parsed.Device;
    }

    public void Dispose()
    {
        _disconnected = true;
        _socket.Dispose();
    }
}
