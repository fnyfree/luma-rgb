using System.Threading.Channels;

namespace Luma.Core.Hardware;

// One source of truth for the collections that must be released by
// LampArray before an independent USB transport can take ownership.
[Flags]
internal enum UsbOwner { None = 0, Aura = 1, Fusion = 2, Steel = 4, Addressable = 8,
    Mystic = 16, Nzxt = 32, Polychrome = 64, Corsair = 128, SteelExtra = 256, Chroma = 512, Logitech = 1024,
    UniHub = 2048, Wooting = 4096, Keychron = 8192, Kraken = 16384 }

internal static class UsbOwnership
{
    internal static UsbOwner ClaimedBy(this OutputKind kind) => kind switch
    {
        OutputKind.Aura => UsbOwner.Aura,
        OutputKind.Fusion => UsbOwner.Fusion,
        OutputKind.SteelSeries => UsbOwner.Steel,
        OutputKind.AuraAddressable => UsbOwner.Addressable,
        OutputKind.Mystic => UsbOwner.Mystic,
        OutputKind.Nzxt => UsbOwner.Nzxt,
        OutputKind.Kraken => UsbOwner.Kraken,
        OutputKind.Polychrome => UsbOwner.Polychrome,
        OutputKind.Corsair => UsbOwner.Corsair,
        OutputKind.Chroma => UsbOwner.Chroma,
        OutputKind.Logitech => UsbOwner.Logitech,
        OutputKind.UniHub => UsbOwner.UniHub,
        OutputKind.Wooting => UsbOwner.Wooting,
        OutputKind.Keychron => UsbOwner.Keychron,
        _ => UsbOwner.None
    };
}

public sealed record OutputPlan(OutputKind[] Kinds, DeviceReport? Idle = null)
{
    // Includes devices deliberately left with vendor software. A change of
    // filter must release the old LampArray handles even if Kinds is identical.
    internal UsbOwner? LampFilter { get; init; }
    internal long ChromaRevision { get; init; }
    // A conflicting transport has no writer, but its reason must remain visible
    // alongside the devices that are still running.
    internal SourceStatus[] Blocked { get; init; } = [];
    internal UsbOwner LampOwners
    {
        get
        {
            if (LampFilter is { } filter) return filter;
            var owners = UsbOwner.None;
            foreach (var kind in Kinds) owners |= kind.ClaimedBy();
            return owners;
        }
    }
    public static OutputPlan Paused(string reason, OutputFault? fault = null) =>
        new([], new(ConnectionState.Paused, reason, []) { Fault = fault });
    public static OutputPlan None(string reason) => new([], new(ConnectionState.Unavailable, reason, [])
        { Fault = new(OutputStage.Routing, OutputProblem.NoDevices, RetrySeconds: 3) });
    public static readonly OutputPlan Preview = new([], new(ConnectionState.Preview, "仅预览，未向设备发送颜色。", []));
}

public interface IOutputPlanner
{
    OutputPlan Plan(Preferences settings, bool refresh);
    // A fresh SDK check alone must not replenish unrelated device retries.
    void ResetRetries() { }
    // Called only after all transports losing ownership have been drained.
    void Activate(OutputPlan plan) { }
}

/// <summary>
/// Decides ownership away from the UI. Each independent transport has its own bounded queue:
/// an unplugged device, a slow SDK or a failed transfer cannot block the other lights.
/// </summary>
public sealed class OutputRouter : IAsyncDisposable
{
    private readonly record struct Frame(Preferences Settings, Rgb Color, long Generation, long Intent, HeaderPhase Phase,
        AnimationSample? Animation);
    private readonly Channel<Frame> _frames = Channel.CreateBounded<Frame>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly IOutputFactory _factory;
    private readonly Action<DeviceReport> _publish;
    private readonly TimeProvider _time;
    private readonly Task _pump;
    private readonly Dictionary<OutputKind, OutputWorker> _active = [];
    private readonly Dictionary<OutputKind, DeviceReport> _reports = [];
    private SourceStatus[] _blocked = [];
    private readonly object _sync = new();
    private readonly object _input = new();
    private Frame? _latest;
    // Reuse a snapshot of ALL current destinations. Between plan checks, an
    // animation tick or an unchanged heartbeat fans out to the worker queues.
    // No discovery or hardware work runs on the producer's thread.
    private readonly record struct Destination(OutputWorker Worker, Preferences Target);
    private readonly record struct RouteCache(Preferences Input, Destination[] Outputs, DateTimeOffset Recheck);
    private RouteCache? _stable;
    private volatile OutputWorker? _sdkWorker;
    private volatile OutputWorker? _windowsWorker;
    private UsbOwner _lampOwners;
    private long _chromaRevision;
    public bool NeedsRepeat => _sdkWorker?.ModeDue == true || _windowsWorker?.ModeDue == true;
    private Pause? _pause;
    private bool _closed;
    private long _generation;
    private long _intent;

    public OutputRouter(IOutputFactory factory, Action<DeviceReport> publish, TimeProvider? time = null)
    {
        _factory = factory;
        _publish = publish;
        _time = time ?? TimeProvider.System;
        _pump = Task.Run(Pump);
    }

    public void Send(Preferences settings, Rgb color, bool refresh = false, HeaderPhase phase = HeaderPhase.None,
        AnimationSample? animation = null)
    {
        lock (_input)
        {
            if (_closed) return;
            if (refresh) _generation++;
            bool heartbeat = animation == null && _latest is { Animation: null, Phase: HeaderPhase.None } last &&
                last.Color == color && ReferenceEquals(last.Settings, settings);
            var frame = new Frame(settings, color, _generation, Interlocked.Increment(ref _intent), phase, animation);
            _latest = frame;
            if ((animation.HasValue || heartbeat) && !refresh && phase == HeaderPhase.None && _pause == null &&
                _stable is { } route && ReferenceEquals(settings, route.Input))
            {
                var now = _time.GetUtcNow();
                var remaining = route.Recheck - now;
                if (remaining > TimeSpan.Zero && remaining <= TimeSpan.FromSeconds(5))
                {
                    foreach (var destination in route.Outputs)
                        destination.Worker.SendStable(destination.Target, color, frame.Intent, animation, now);
                    return;
                }
            }
            // Invalidate before enqueuing any plan change. A pause, user edit,
            // retry, header phase or final blackout always takes the normal path.
            _stable = null;
            _frames.Writer.TryWrite(frame);
        }
    }

    private sealed class Pause(OutputRouter parent, string reason) : IDisposable
    {
        public readonly TaskCompletionSource Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly OutputPlan Plan = OutputPlan.Paused(reason);
        public void Dispose()
        {
            lock (parent._input)
            {
                if (parent._pause != this) return;
                parent._pause = null;
                if (parent._latest is Frame last) parent.Send(last.Settings, last.Color, true);
            }
        }
    }

    // A paused report may reach the UI before the last IO is cancelled. Wait for actual
    // disposal of all outputs before a second process is allowed to discover the devices.
    public async Task<IDisposable> PauseAsync(string reason, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        Pause pause;
        lock (_input)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_pause != null) throw new InvalidOperationException("设备切换正在进行。");
            _pause = pause = new(this, reason);
            if (_latest is Frame last) Send(last.Settings, last.Color, true);
            else pause.Drained.TrySetResult();
        }
        try
        {
            await pause.Drained.Task.WaitAsync(cancellation).ConfigureAwait(false);
            OutputWorker.CheckReleased(_factory);
            return pause;
        }
        catch { pause.Dispose(); throw; }
    }

    private void Report(OutputKind source, DeviceReport report)
    {
        lock (_sync)
        {
            if (!_reports.ContainsKey(source)) return;
            _reports[source] = report;
            PublishCombined();
        }
    }

    private void PublishCombined()
    {
        var ready = _reports.Values.Where(x => x.State == ConnectionState.Ready).ToArray();
        var sources = _reports.Select(entry => new SourceStatus(entry.Key, entry.Value.State, entry.Value.Message,
            entry.Value.Devices.Count, entry.Value.Skipped.Count, entry.Value.SdkVersion, entry.Value.Fault)
            { Activity = entry.Value.Activity }).Concat(_blocked).ToArray();
        var output = ready.Length > 0
            ? new DeviceReport(ConnectionState.Ready, string.Join("  ·  ", ready.Select(x => x.Message)),
                ready.SelectMany(x => x.Devices).ToArray())
            : _reports.Values.FirstOrDefault(r => r.State == ConnectionState.Searching) ??
              _reports.Values.FirstOrDefault(r => r.State == ConnectionState.Paused) ??
              (_blocked.Length != 0 ? new DeviceReport(ConnectionState.Paused, _blocked[0].Message, []) :
                  _reports.Values.FirstOrDefault() ?? DeviceReport.Searching);
        _publish(output with { Sources = sources, Skipped = _reports.Values.SelectMany(r => r.Skipped).ToArray(),
            Fault = null, SdkVersion = 0, Activity = null });
    }

    private bool SameWriters(OutputKind[] kinds)
    {
        if (kinds.Length == 0 || kinds.Length != _active.Count) return false;
        // Insertion order can change after a partial handover.
        foreach (var kind in kinds)
            if (!_active.ContainsKey(kind)) return false;
        return true;
    }

    private Task<bool> Route(OutputPlan plan, bool steelChanged = false)
    {
        // The planner has just rechecked conflicts. Commit even a stable plan:
        // its device filters can change without changing the list of transports.
        bool renewWindows = _windowsWorker != null && _lampOwners != plan.LampOwners &&
            plan.Kinds.Contains(OutputKind.Windows);
        const UsbOwner mice = UsbOwner.Steel | UsbOwner.SteelExtra;
        bool renewSteel = (steelChanged || ((_lampOwners ^ plan.LampOwners) & mice) != 0) &&
            _active.ContainsKey(OutputKind.SteelSeries) && plan.Kinds.Contains(OutputKind.SteelSeries);
        bool renewChroma = _chromaRevision != plan.ChromaRevision && _active.ContainsKey(OutputKind.Chroma) &&
            plan.Kinds.Contains(OutputKind.Chroma);
        if (renewWindows || renewSteel || renewChroma || !SameWriters(plan.Kinds))
            return ChangeWriters(plan, renewWindows, renewSteel, renewChroma);
        if (!_blocked.AsSpan().SequenceEqual(plan.Blocked))
        {
            lock (_sync)
            {
                _blocked = plan.Blocked;
                PublishCombined();
            }
        }
        if (_factory is IOutputPlanner planner) planner.Activate(plan);
        _lampOwners = plan.LampOwners;
        return Task.FromResult(false);
    }

    private async Task<bool> ChangeWriters(OutputPlan plan, bool renewWindows, bool renewSteel, bool renewChroma)
    {
        // A surviving transport may still own stale USB collections. Release
        // every old lease before a replacement worker can acquire the device.
        bool Renew(OutputKind kind) => kind switch
        {
            OutputKind.Windows => renewWindows,
            OutputKind.SteelSeries => renewSteel,
            OutputKind.Chroma => renewChroma,
            _ => false
        };
        var removed = _active.Keys.Where(k => Renew(k) || !plan.Kinds.Contains(k)).ToArray();
        var added = plan.Kinds.Where(k => Renew(k) || !_active.ContainsKey(k)).Distinct().ToArray();
        lock (_sync)
        {
            _blocked = plan.Blocked;
            foreach (var key in removed) _reports.Remove(key);
            foreach (var key in added)
                if (!removed.Contains(key)) _reports.Add(key, DeviceReport.Searching);
            if (_reports.Count == 0) _publish(plan.Idle ?? DeviceReport.Searching);
            else if (removed.Length != 0 || added.Length != 0) PublishCombined();
        }
        // Cancel in-flight handshakes before another backend can acquire the same device.
        // Every teardown starts concurrently: one blocked or failing transport must not
        // delay or cancel the others. Each leaves _active in its own finally, and any
        // teardown error stays isolated to that worker.
        if (removed.Length != 0)
        {
            // Snapshot the retiring workers before any teardown starts: a synchronously
            // completing disconnect would otherwise remove entries from _active while
            // later lookups still read the dictionary without the lock.
            var retiring = removed.Select(key => (key, worker: _active[key])).ToArray();
            await Task.WhenAll(retiring.Select(async leaving =>
            {
                try { await leaving.worker.DisconnectAsync().AsTask().ConfigureAwait(false); }
                // A backend may fail its teardown in any way — timeouts, native Win32
                // errors, protocol faults. One failing transport must never abort the
                // route change or the other lights; only truly fatal errors propagate.
                catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { }
                finally { lock (_sync) _active.Remove(leaving.key); }
            })).ConfigureAwait(false);
        }
        if (renewWindows || renewSteel || renewChroma)
        {
            lock (_sync)
            {
                foreach (var kind in added)
                    if (Renew(kind)) _reports.Add(kind, DeviceReport.Searching);
            }
        }
        if (_factory is IOutputPlanner planner) planner.Activate(plan);
        foreach (var key in added)
            _active.Add(key, new OutputWorker(_factory, report => Report(key, report), _time,
                intent => intent == Interlocked.Read(ref _intent)));
        _sdkWorker = _active.GetValueOrDefault(OutputKind.OpenRgb);
        _windowsWorker = _active.GetValueOrDefault(OutputKind.Windows);
        _lampOwners = plan.LampOwners;
        _chromaRevision = plan.ChromaRevision;
        return added.Length != 0 || removed.Length != 0;
    }

    // A worker's pump can surface teardown errors the worker itself cannot predict: a native
    // driver disposing in a cancelled state may throw well beyond IOException — timeouts and
    // Win32 errors included. Shutting one transport down must never fail the route change or
    // the router's own disposal; only truly fatal errors propagate.
    private static async Task Detach(OutputWorker worker)
    {
        try { await worker.DisposeAsync().AsTask().ConfigureAwait(false); }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { }
    }

    private async Task Pump()
    {
        var check = DateTimeOffset.MinValue;
        Preferences? planned = null;
        long generation = -1;
        bool pendingRefresh = false;
        Preferences? cached = null;
        Destination[] targets = [];
        try
        {
            await foreach (var frame in _frames.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                Pause? pause;
                lock (_input) pause = _pause;
                if (pause != null)
                {
                    if (!pause.Drained.Task.IsCompleted || _active.Count != 0)
                    {
                        await Route(pause.Plan).ConfigureAwait(false);
                        cached = null;
                        targets = [];
                        pause.Drained.TrySetResult();
                    }
                    continue;
                }
                var now = _time.GetUtcNow();
                var settings = frame.Settings;
                var refresh = planned?.Output != settings.Output || generation != frame.Generation;
                // A settings edit may need a new plan immediately, even if the
                // periodic check isn't due. Only refresh invalidates ALL workers.
                bool edited = !ReferenceEquals(planned, settings) && planned != null;
                bool sdkChanged = edited && settings.Output == OutputKind.Auto &&
                    (planned!.SdkPort != settings.SdkPort || planned.OpenRgbMemoryOnly != settings.OpenRgbMemoryOnly ||
                        planned.ReserveMsiForSdk != settings.ReserveMsiForSdk);
                bool replan = edited && (settings.Output == OutputKind.Auto &&
                    (planned!.UsbScan != settings.UsbScan || planned.DirectMemory != settings.DirectMemory ||
                        planned.WledAddress != settings.WledAddress) ||
                    settings.Output == OutputKind.Windows && planned!.PreserveMsiBoard != settings.PreserveMsiBoard);
                if (refresh || replan || sdkChanged || now >= check || check - now > TimeSpan.FromSeconds(5))
                {
                    OutputPlan plan;
                    try
                    {
                        if (settings.Output == OutputKind.Preview) plan = OutputPlan.Preview;
                        else if (_factory is IOutputPlanner planner)
                        {
                            if (refresh) planner.ResetRetries();
                            plan = planner.Plan(settings, refresh || sdkChanged);
                        }
                        else plan = new([settings.Output]);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or DeviceBusyException)
                    {
                        plan = OutputPlan.Paused(e.Message, OutputFault.From(e, OutputStage.Routing, 1));
                    }
                    check = now.AddSeconds(plan.Idle?.State == ConnectionState.Paused ? 1 : 3);
                    if (await Route(plan, edited && !settings.SameSteelSelection(planned!)).ConfigureAwait(false))
                        cached = null;
                    // A changing animation must not restart a slow device scan on every
                    // frame. Remember the scan and forward its refresh to the newest frame.
                    planned = settings;
                    generation = frame.Generation;
                    pendingRefresh |= refresh;
                    if (_frames.Reader.TryPeek(out _)) continue;
                }
                if (!ReferenceEquals(cached, settings))
                {
                    cached = settings;
                    targets = new Destination[_active.Count];
                    int index = 0;
                    foreach (var (kind, worker) in _active)
                        targets[index++] = new(worker, settings.Output == kind ? settings : settings with { Output = kind });
                }
                foreach (var (worker, target) in targets)
                {
                    worker.Send(target, frame.Color, pendingRefresh, frame.Intent,
                        target.Output is OutputKind.Aura or OutputKind.AuraAddressable or OutputKind.OpenRgb
                            ? frame.Phase : HeaderPhase.None, frame.Animation);
                }
                if (targets.Length > 0 && frame.Phase == HeaderPhase.None)
                {
                    lock (_input)
                    {
                        // Publish the snapshot only after every queue has received
                        // this intent. A newer pending frame always wins.
                        if (!_closed && _pause == null && _latest?.Intent == frame.Intent)
                            _stable = new(settings, targets, check);
                    }
                }
                pendingRefresh = false;
            }
        }
        finally
        {
            await Task.WhenAll(_active.Values.Select(Detach)).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_input)
        {
            _closed = true;
            _stable = null;
            _pause?.Drained.TrySetCanceled();
            _frames.Writer.TryComplete();
        }
        await _pump.ConfigureAwait(false);
    }
}
