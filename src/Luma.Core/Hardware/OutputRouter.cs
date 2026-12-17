using System.Threading.Channels;

namespace Luma.Core.Hardware;

// One source of truth for the collections that must be released by
// LampArray before an independent USB transport can take ownership.
[Flags]
internal enum UsbOwner { None = 0, Aura = 1, Fusion = 2, Steel = 4, Addressable = 8 }

internal static class UsbOwnership
{
    internal static UsbOwner ClaimedBy(this OutputKind kind) => kind switch
    {
        OutputKind.Aura => UsbOwner.Aura,
        OutputKind.Fusion => UsbOwner.Fusion,
        OutputKind.SteelSeries => UsbOwner.Steel,
        OutputKind.AuraAddressable => UsbOwner.Addressable,
        _ => UsbOwner.None
    };
}

public sealed record OutputPlan(OutputKind[] Kinds, DeviceReport? Idle = null)
{
    public static OutputPlan Paused(string reason, OutputFault? fault = null) =>
        new([], new(ConnectionState.Paused, reason, []) { Fault = fault });
    public static OutputPlan None(string reason) => new([], new(ConnectionState.Unavailable, reason, [])
        { Fault = new(OutputStage.Routing, OutputProblem.NoDevices, RetrySeconds: 3) });
    public static readonly OutputPlan Preview = new([], new(ConnectionState.Preview, "仅预览，未向设备发送颜色。", []));
}

public interface IOutputPlanner
{
    OutputPlan Plan(Preferences settings, bool refresh);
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
    private readonly object _sync = new();
    private readonly object _input = new();
    private Frame? _latest;
    // Reuse a snapshot of ALL current destinations. Between plan checks, an
    // animation tick fans out directly to their independent bounded queues.
    // No discovery or hardware work runs on the producer's thread.
    private readonly record struct Destination(OutputWorker Worker, Preferences Target);
    private readonly record struct RouteCache(Preferences Input, Destination[] Outputs, DateTimeOffset Recheck);
    private RouteCache? _stable;
    private volatile OutputWorker? _sdkWorker;
    private volatile OutputWorker? _windowsWorker;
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
            var frame = new Frame(settings, color, _generation, Interlocked.Increment(ref _intent), phase, animation);
            _latest = frame;
            if (animation.HasValue && !refresh && phase == HeaderPhase.None && _pause == null &&
                _stable is { } route && ReferenceEquals(settings, route.Input))
            {
                var remaining = route.Recheck - _time.GetUtcNow();
                if (remaining > TimeSpan.Zero && remaining <= TimeSpan.FromSeconds(5))
                {
                    foreach (var destination in route.Outputs)
                        destination.Worker.Send(destination.Target, color, intent: frame.Intent, animation: animation);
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
            { Activity = entry.Value.Activity }).ToArray();
        var output = ready.Length > 0
            ? new DeviceReport(ConnectionState.Ready, string.Join("  ·  ", ready.Select(x => x.Message)),
                ready.SelectMany(x => x.Devices).ToArray())
            : _reports.Values.FirstOrDefault(r => r.State == ConnectionState.Searching) ??
              _reports.Values.FirstOrDefault(r => r.State == ConnectionState.Paused) ??
              _reports.Values.FirstOrDefault() ?? DeviceReport.Searching;
        _publish(output with { Sources = sources, Skipped = _reports.Values.SelectMany(r => r.Skipped).ToArray(),
            Fault = null, SdkVersion = 0, Activity = null });
    }

    private async Task<bool> Route(OutputPlan plan)
    {
        var removed = _active.Keys.Except(plan.Kinds).ToArray();
        var added = plan.Kinds.Except(_active.Keys).ToArray();
        // A surviving LampArray writer may still hold a device now reserved for
        // native USB. Return its leases before any new writer is connected.
        static bool ChangesFilter(OutputKind k) => k.ClaimedBy() != UsbOwner.None;
        bool renewWindows = _active.ContainsKey(OutputKind.Windows) && plan.Kinds.Contains(OutputKind.Windows) &&
            (removed.Any(ChangesFilter) || added.Any(ChangesFilter));
        if (renewWindows)
        {
            removed = [.. removed, OutputKind.Windows];
            added = [.. added, OutputKind.Windows];
        }
        lock (_sync)
        {
            foreach (var key in removed) _reports.Remove(key);
            foreach (var key in added)
                if (!(renewWindows && key == OutputKind.Windows)) _reports.Add(key, DeviceReport.Searching);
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
        if (renewWindows)
        {
            lock (_sync) _reports.Add(OutputKind.Windows, DeviceReport.Searching);
        }
        if (_factory is IOutputPlanner planner) planner.Activate(plan);
        foreach (var key in added)
            _active.Add(key, new OutputWorker(_factory, report => Report(key, report), _time,
                intent => intent == Interlocked.Read(ref _intent)));
        _sdkWorker = _active.GetValueOrDefault(OutputKind.OpenRgb);
        _windowsWorker = _active.GetValueOrDefault(OutputKind.Windows);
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
        var previous = OutputKind.Preview;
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
                var refresh = previous != settings.Output || generation != frame.Generation;
                if (refresh || now >= check || check - now > TimeSpan.FromSeconds(5))
                {
                    OutputPlan plan;
                    try
                    {
                        plan = settings.Output == OutputKind.Preview ? OutputPlan.Preview :
                            _factory is IOutputPlanner planner ? planner.Plan(settings, refresh) : new([settings.Output]);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or DeviceBusyException)
                    {
                        plan = OutputPlan.Paused(e.Message, OutputFault.From(e, OutputStage.Routing, 1));
                    }
                    check = now.AddSeconds(plan.Idle?.State == ConnectionState.Paused ? 1 : 3);
                    if (await Route(plan).ConfigureAwait(false)) cached = null;
                    // A changing animation must not restart a slow device scan on every
                    // frame. Remember the scan and forward its refresh to the newest frame.
                    previous = settings.Output;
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
