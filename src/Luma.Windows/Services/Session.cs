using System.Windows.Threading;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Microsoft.Win32;

namespace Luma.Windows.Services;

internal readonly record struct DesktopControl(bool Elevated, bool TookOver, bool Tray);

/// <summary>All user intent is serialized on the UI thread. Hardware IO has its own single consumer.</summary>
internal sealed partial class Session : IAsyncDisposable
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly SettingsStore? _store;
    private readonly OutputRouter? _output;
    private readonly OutputFactory? _hardware;
    private readonly DispatcherTimer _heartbeat = new(DispatcherPriority.Background);
    private readonly DispatcherTimer _animation = new(DispatcherPriority.Background);
    private readonly DispatcherTimer _saveDelay = new(DispatcherPriority.Background);
    private long _phaseStart = Stopwatch.GetTimestamp();
    private readonly OutputClock? _clock;
    private readonly Stopwatch _painting = Stopwatch.StartNew();
    private readonly Stopwatch _lastIntent = new();
    private readonly Func<TimeSpan> _idle;
    private bool _locked;
    private bool _dirty;
    private bool _renderPreview;
    private bool _started;
    private bool _disposed;
    private long _lastMinute = -1;
    // The override deadline of the current state snapshot, captured at evaluation time.
    private DateTime? _stateOverrideEnds;

    public Preferences Settings { get; private set; }
    public LightingState State { get; private set; }
    public DeviceReport Report { get; private set; }
    public Rgb PreviewColor { get; private set; }
    private readonly HardwareEngine? _engine;
    private readonly PanelClient? _client;
    public bool IsPreviewSession => _store == null && _client == null;
    public bool IsPackaged { get; }
    internal DesktopControl? Desktop { get; init; }
    internal bool DesktopPaused { get; private set; }
    public IHardwareEngine? Engine => IsPackaged ? null : _client as IHardwareEngine ?? _engine;
    public string? DataFolder => _store?.Folder ?? _client?.Folder;
    internal bool LegacyEngineRequested => _store?.LegacyEngineRequested == true;
    internal OutputHistory History { get; } = new();
    private LoginAccess? _login;
    internal bool UpdatingLogin => _login?.Updating == true;
    internal LoginAccess Login => !_disposed ? _login ??= new() : throw new ObjectDisposedException(nameof(Session));
    public bool KeepPanel => _import != null || Downloading || UpdatingLogin;
    internal bool CanRetire => !_disposed && !KeepPanel && !ChangingHeaders && HeaderTest == HeaderPhase.None &&
        Engine?.Busy != true && !System.Windows.Interop.ComponentDispatcher.IsThreadModal;
    internal bool SaveForHandoff()
    {
        if (!CanRetire) return false;
        Flush();
        return SaveProblem == null;
    }
    public bool Downloading { get; set; }
    public string? SaveProblem { get; private set; }
    internal string? TrayWarning { get; private set; }
    internal void ReportTray(string? warning)
    {
        if (TrayWarning == warning) return;
        Record(new(LogArea.Tray, warning == null ? LogState.Ok : LogState.Unavailable));
        TrayWarning = warning;
        Changed?.Invoke();
    }
    public DateTime? NextChange { get; private set; }
    public event Action? Changed;
    public event Action<Rgb>? Frame;
    public event Action<string>? Notice;
    public event Action? Minute;
    public event Action? AppearanceChanged;
    public event Action? DevicesChanged;
    internal event Action? CheckDesktop;

    internal Session(Preferences preferences, SettingsStore? store = null, IOutputFactory? factory = null,
        Func<TimeSpan>? idle = null, bool packaged = false)
    {
        IsPackaged = packaged || DesktopPackage.Installed;
        _store = store;
        _idle = idle ?? Native.GetIdle;
        Settings = Automation.Expire(preferences.Validate(), DateTimeOffset.Now);
        if (IsPackaged && Settings.Output == OutputKind.Ene)
            Settings = Settings with { Output = OutputKind.Preview };
        _dirty = Settings != preferences || store is { HasData: false };
        var localNow = DateTime.Now;
        State = Automation.Evaluate(Settings, localNow, TimeSpan.Zero, false);
        _stateOverrideEnds = HeldOverride(State, localNow);
        NextChange = Automation.NextChange(Settings, localNow);
        PreviewColor = State.ColorAt(0);
        Report = store == null ? new(ConnectionState.Preview, "预览会话，设备输出与设置保存已暂停。", [])
            : DeviceReport.Searching;
        if (store != null)
        {
            Record(new(LogArea.Session, LogState.Start));
            Record(new(LogArea.Mode, LogState.Applied, Source: Settings.Output));
            var transport = factory ?? new OutputFactory(allowDirectMemory: !IsPackaged, allowLan: !IsPackaged);
            _hardware = transport as OutputFactory;
            _output = new OutputRouter(transport, report =>
            {
                if (!_dispatcher.HasShutdownStarted)
                    _dispatcher.BeginInvoke(() => OnReport(report));
            });
            _clock = new OutputClock(_output);
            if (factory == null && transport is OutputFactory hardware)
            {
                if (!IsPackaged)
                {
                    _engine = new(this, _output, hardware);
                    _engine.Changed += () =>
                    {
                        if (_engine.Busy && HeaderTest != HeaderPhase.None) TestHeaders(false);
                        else DevicesChanged?.Invoke();
                    };
                }
                _screen = new ScreenRuntime(PostScreenReport, new ScreenBus(allowDirectCpu: !IsPackaged));
            }
            else if (factory is IScreenBus bus)
            {
                // A supplied transport can model both queues, including power
                // changes and shutdown. It never starts the hardware engine.
                _screen = new ScreenRuntime(PostScreenReport, bus);
            }
        }
        _heartbeat.Interval = TimeSpan.FromSeconds(1);
        _heartbeat.Tick += (_, _) =>
        {
            CheckDesktop?.Invoke();
            Tick();
        };
        _animation.Interval = TimeSpan.FromMilliseconds(50);
        _animation.Tick += (_, _) => PaintPreview(false);
        _saveDelay.Interval = TimeSpan.FromMilliseconds(500);
        _saveDelay.Tick += (_, _) => Flush();
    }

    internal void Start(bool foreground = false)
    {
        if (_started) return;
        if (foreground) _lastIntent.Restart();
        _started = true;
        SystemEvents.SessionSwitch += SessionSwitch;
        SystemEvents.PowerModeChanged += PowerChanged;
        SystemEvents.UserPreferenceChanged += PreferenceChanged;
        SystemEvents.TimeChanged += TimeChanged;
        _heartbeat.Start();
        Tick(true);
    }

    // A modal dialog or an unsaved change can veto retirement. While waiting,
    // drain both transports without overwriting the user's selected output.
    internal void PauseDesktop(bool pause)
    {
        if (_disposed || !_started || DesktopPaused == pause || _output == null) return;
        DesktopPaused = pause;
        if (!pause)
        {
            _screenGeneration++;
            Tick(true);
            return;
        }
        UpdateTimers();
        _output.Send(Settings with { Output = OutputKind.Preview }, Rgb.Black, true);
        SendScreen();
        // Publish the non-writing route first. Cancelling an operation may
        // release a router pause and immediately replay its latest intent.
        _headerChange?.Cancel();
        _engine?.Cancel();
        UpdateHeaderTest(cancel: true);
    }

    public void SetPreviewVisible(bool visible)
    {
        if (_renderPreview == visible) return;
        _renderPreview = visible;
        if (_client != null) { _client.Send(new(PanelOp.WatchHome, visible ? 1 : 0)); return; }
        UpdateTimers();
        if (visible) PaintPreview(true);
    }

    // A snapshot's deadline as a Stopwatch timestamp from a wall-clock remaining time.
    private static long DeadlineStamp(TimeSpan remaining) => remaining <= TimeSpan.Zero ?
        Stopwatch.GetTimestamp() :
        Stopwatch.GetTimestamp() + (long)Math.Ceiling(remaining.TotalSeconds * Stopwatch.Frequency);

    // Keep preview independent. A mode-only group cannot accept the full
    // pixel cadence, and a disabled group needs only the normal heartbeat.
    internal static TimeSpan HardwareInterval(LightingState state, IReadOnlyList<LightDevice> lights, string[] excluded)
    {
        if (!state.Animated || lights.Count == 0) return TimeSpan.Zero;
        var interval = Effects.Interval(state.Scene, state.Level);
        int fastest = int.MaxValue;
        for (int i = 0; i < lights.Count; i++)
        {
            var light = lights[i];
            if (ZoneSelection.Muted(light.Id, excluded)) continue;
            if (light.Sections.Length > 0 && excluded.Length >= light.Sections.Length)
            {
                bool enabled = false;
                foreach (var section in light.Sections)
                    if (!excluded.Contains(section.Id)) { enabled = true; break; }
                if (!enabled) continue;
            }
            // Keep the fastest enabled writer fed. Each slower writer has
            // its own latest-only channel and cannot block another device.
            // A USB keyboard can accept a whole-device color at the native
            // cadence. Only the SDK mode command needs its fixed cooldown.
            int cost = light.UniformColor && light.DirectUsb == null
                ? OpenRgbOutput.ModeIntervalMs : light.Cadence?.PeriodMs ?? 0;
            if (light.WindowsLamp?.IntervalMs is int minimum) cost = Math.Max(cost, minimum);
            if (cost <= interval.TotalMilliseconds) return interval;
            fastest = Math.Min(fastest, cost);
        }
        return fastest == int.MaxValue ? TimeSpan.Zero : TimeSpan.FromMilliseconds(fastest);
    }

    internal static int BreathWindow(LightingState state, IReadOnlyList<LightDevice> lights, string[] excluded)
    {
        if (!state.Animated || state.Scene.Effect != Effect.Breathe) return 0;
        int window = 0;
        var minimum = Effects.Interval(state.Scene, state.Level);
        for (int i = 0; i < lights.Count; i++)
        {
            var light = lights[i];
            if (excluded.Length == 0) window = Math.Max(window, light.BreathWindowMs);
            if (light.Cadence is { Board: true, PeriodMs: var measured } &&
                measured > minimum.TotalMilliseconds && !excluded.Contains(light.Id))
                window = Math.Max(window, measured);
        }
        return window;
    }

    private bool UpdateTimers()
    {
        bool show = _renderPreview && !Settings.ReduceMotion;
        bool active = !_disposed && !DesktopPaused && _started && State.Animated;
        var interval = active && Report.State == ConnectionState.Ready
            ? HardwareInterval(State, Report.Devices, Settings.Excluded) : TimeSpan.Zero;
        // Bound how long this snapshot may speak for the user: while the dispatcher is
        // blocked nobody re-evaluates schedule edges, the override, the sleep timer
        // or the header test. The next effective rule change also applies when the
        // current scene is manual and the upcoming rule turns off the lights.
        DateTime? boundary = NextChange;
        // The override deadline is the one captured when this state snapshot was
        // evaluated. Reusing it keeps the bound alive after the override has lapsed
        // but before the next tick re-evaluates: a Ready report or a preview toggle
        // alone must not unbound a still-overridden snapshot. It applies even when the
        // state reports Idle, whose non-zero brightness keeps animating the scene.
        if (_stateOverrideEnds is { } ends && (boundary == null || ends < boundary))
            boundary = ends;
        long? deadline = boundary is { } change ? DeadlineStamp(change - DateTime.Now) : null;
        if (Settings.Power && Settings.SleepAt is { } sleep)
        {
            var stamp = DeadlineStamp(sleep - DateTimeOffset.Now);
            deadline = deadline is { } first ? Math.Min(first, stamp) : stamp;
        }
        if (HeaderTest != HeaderPhase.None)
        {
            var left = TimeSpan.FromSeconds(HeaderTest == HeaderPhase.Colors ? 30 : 40) -
                Stopwatch.GetElapsedTime(_headerStart);
            var stamp = DeadlineStamp(left);
            deadline = deadline is { } first ? Math.Min(first, stamp) : stamp;
        }
        // The dispatcher only paints the visible preview. Never move the hardware
        // clock onto the message loop or restart it as the panel opens and closes.
        int window = interval == TimeSpan.Zero || HeaderTest != HeaderPhase.None ? 0 :
            BreathWindow(State, Report.Devices, Settings.Excluded);
        _clock?.Schedule(Settings, State, _phaseStart, HeaderTest, interval, deadline, window);
        _animation.IsEnabled = active && show;
        return interval != TimeSpan.Zero;
    }

    private void OnReport(DeviceReport report)
    {
        if (_disposed) return;
        if (Report.State == report.State && Report.Message == report.Message && Report.Fault == report.Fault &&
            Report.Devices.SequenceEqual(report.Devices) && Report.Skipped.SequenceEqual(report.Skipped) &&
            Report.Sources.SequenceEqual(report.Sources)) return;
        _log.Connection(Report, report);
        Report = report;
        History.Observe(report);
        UpdateTimers();
        if (HeaderTest != HeaderPhase.None && !CanTestHeaders) TestHeaders(false);
        else DevicesChanged?.Invoke();
    }

    public void Set(Preferences next)
    {
        if (next == Settings) return;
        var previous = Settings;
        Settings = next.Validate();
        if (_store != null && Settings.Output != previous.Output)
            Record(new(LogArea.Mode, LogState.Applied, Source: Settings.Output));
        if (Settings.SdkPort != previous.SdkPort || Settings.Output != previous.Output ||
            Settings.OpenRgbMemoryOnly != previous.OpenRgbMemoryOnly || Settings.ReserveMsiForSdk != previous.ReserveMsiForSdk ||
            Settings.DirectUsb != previous.DirectUsb)
            _headerChange?.Cancel();
        _client?.Edit(next);
        if (previous.Screen.ClipHash != next.Screen.ClipHash || previous.Screen.Face != next.Screen.Face)
        {
            ImportIssue = null;
            ClipPaused = false;
            _seek = 0;
            _seekVersion++;
        }
        if (previous.Theme != next.Theme)
        {
            Theme.Apply(next.Theme);
            AppearanceChanged?.Invoke();
        }
        _dirty = true;
        if (_store != null)
        {
            _saveDelay.Stop();
            _saveDelay.Start();
        }
        if (next.Rules != previous.Rules || previous.ScheduleEnabled != next.ScheduleEnabled)
            NextChange = Automation.NextChange(next, DateTime.Now);
        // The router sees every edit and re-evaluates changed ownership. Reserve
        // a forced disconnect of all devices for an explicit refresh or resume.
        Update(true);
    }

    public void Edit(Scene scene, bool turnOn = false)
    {
        _lastIntent.Restart();
        var next = Automation.ManualScene(Settings, scene, DateTime.Now, turnOn);
        if (next == Settings) Update(true);
        else Set(next);
    }

    public void TogglePower()
    {
        _lastIntent.Restart();
        Set(Automation.Power(Settings, !IsSwitchedOn, DateTime.Now));
    }
    public bool IsSwitchedOn => Settings.Power && State.Reason != Reason.ScheduledOff && State.Scene.Brightness != 0;
    public void RestoreSchedule() => Set(Settings with { OverrideUntil = null, Power = true });
    public void UserActivity()
    {
        if (_disposed || _locked) return;
        _lastIntent.Restart();
        if (State.Reason == Reason.Idle) Update(false);
    }
    public void Refresh()
    {
        if (_client != null) { _client.Send(new(PanelOp.Refresh)); return; }
        Record(new(LogArea.Reconnect, LogState.Start));
        _lastIntent.Restart();
        Tick(true);
    }

    internal void RefreshReceiver()
    {
        if (_disposed || DesktopPaused || _locked || IsPreviewSession ||
            Settings.Output is not (OutputKind.Auto or OutputKind.OpenRgb or OutputKind.SteelSeries) ||
            !State.IsLit || ChangingHeaders || HeaderTest != HeaderPhase.None || Engine?.Busy == true ||
            !Report.Devices.Any(d => SteelSeriesUsb.CanResend(d) && !Settings.Excluded.Contains(d.Id))) return;
        if (_client != null) { _client.Send(new(PanelOp.RefreshReceiver)); return; }
        if (_hardware?.RequestReceiverRefresh() != true || _output == null)
        {
            Record(new(LogArea.Receiver, LogState.Unavailable));
            Inform("赛睿接收器已断开，请重新连接。");
            return;
        }
        Record(new(LogArea.Receiver, LogState.Start));
        _output.Send(Settings, State.ColorAt(Stopwatch.GetElapsedTime(_phaseStart).TotalSeconds));
        Inform("已请求重发赛睿无线灯效。");
    }
    public void Inform(string message) => Notice?.Invoke(message);

    public void Tick(bool refresh = false)
    {
        if (_disposed) return;
        _engine?.CheckExit();
        var now = DateTimeOffset.Now;
        var expired = Automation.Expire(Settings, now);
        if (expired != Settings) Set(expired);
        var minute = now.Ticks / TimeSpan.TicksPerMinute;
        if (minute != _lastMinute || refresh || NextChange <= now.DateTime)
        {
            _lastMinute = minute;
            NextChange = Automation.NextChange(Settings, now.LocalDateTime);
            Minute?.Invoke();
        }
        Update(false, refresh);
    }

    // An override holds while a rule is actually held back, matching Evaluate's own
    // decision at the same instant.
    private DateTime? HeldOverride(LightingState state, DateTime localNow) =>
        state.Rule != null && Settings.OverrideUntil is { } ends && ends > localNow ? ends : null;

    private void Update(bool changed, bool refresh = false)
    {
        var idle = _started && Settings.IdleEnabled && Settings.Power && !(_locked && Settings.LockOff)
            ? _idle() : TimeSpan.Zero;
        // UI Automation and some accessibility devices do not advance LASTINPUTINFO.
        if (_lastIntent.IsRunning && _lastIntent.Elapsed < idle) idle = _lastIntent.Elapsed;
        var localNow = DateTime.Now;
        var state = Automation.Evaluate(Settings, localNow, idle, _locked);
        // Snapshot the override deadline together with the state it belongs to.
        _stateOverrideEnds = HeldOverride(state, localNow);
        if (state.Scene.Effect != State.Scene.Effect) _phaseStart = Stopwatch.GetTimestamp();
        if (_store != null && state.Reason != State.Reason)
            Record(new(LogArea.Control, LogState.Applied, Decision: state.Reason));
        var notify = changed || State != state;
        State = state;
        var phaseChange = UpdateHeaderTest(refresh || notify);
        SendScreen();
        var animating = UpdateTimers();
        if (refresh || notify || phaseChange || !animating) Publish(refresh, notify);
        if (notify) Changed?.Invoke();
    }

    private void Publish(bool refresh = false, bool forcePreview = false)
    {
        var color = State.ColorAt(Stopwatch.GetElapsedTime(_phaseStart).TotalSeconds);
        if (_started && !DesktopPaused) _clock?.Publish(Settings, color, refresh, HeaderTest);
        if (forcePreview || _renderPreview && !_animation.IsEnabled) PaintPreview(forcePreview);
    }

    private void PaintPreview(bool forcePreview)
    {
        if (!forcePreview && (!_renderPreview || _painting.ElapsedMilliseconds < 40)) return;
        var color = State.ColorAt(Settings.ReduceMotion ? 0 : Stopwatch.GetElapsedTime(_phaseStart).TotalSeconds);
        if (PreviewColor != color || forcePreview)
        {
            _painting.Restart();
            PreviewColor = color;
            Frame?.Invoke(color);
        }
    }

    public void Flush()
    {
        if (_client != null) { _client.Send(new(PanelOp.Save)); return; }
        _saveDelay.Stop();
        if (!_dirty || _store == null) return;
        var oldFolder = DataFolder;
        var oldProblem = SaveProblem;
        try
        {
            _store.Save(Settings);
            _dirty = false;
            SaveProblem = null;
            if (oldProblem != null) Record(new(LogArea.Settings, LogState.Ok));
            if (oldProblem != null) Inform("设置已重新保存。");
            else if (DataFolder != oldFolder && _started) Inform("已切换配置目录，详情见设置。");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Record(LogEvent.Failure(LogArea.Settings, e));
            SaveProblem = e is InvalidDataException ? e.Message :
                $"设置尚未保存（0x{e.HResult:X8}）。请在「设置」中查看目录并重试。";
            if (oldProblem != SaveProblem) Inform(SaveProblem);
        }
        if (!_disposed && (oldFolder != DataFolder || oldProblem != SaveProblem)) Changed?.Invoke();
    }

    private void SessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is not (SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock
            or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.ConsoleConnect
            or SessionSwitchReason.RemoteConnect or SessionSwitchReason.RemoteDisconnect)) return;
        _dispatcher.BeginInvoke(() =>
        {
            CheckDesktop?.Invoke();
            if (e.Reason is SessionSwitchReason.RemoteConnect or SessionSwitchReason.RemoteDisconnect) return;
            _locked = e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect;
            if (!_locked) _lastIntent.Restart();
            Tick(!_locked);
        });
    }

    private void PowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) _dispatcher.BeginInvoke(() => { _screenGeneration++; Tick(true); });
        else if (e.Mode == PowerModes.Suspend) _dispatcher.BeginInvoke(Flush);
    }

    private void TimeChanged(object? sender, EventArgs e) => _dispatcher.BeginInvoke(() => Tick(true));
    private void PreferenceChanged(object sender, UserPreferenceChangedEventArgs e) =>
        _dispatcher.BeginInvoke(() =>
        {
            if (Settings.Theme != Appearance.System || Theme.Dark == Theme.SystemDark) return;
            Theme.Apply(Appearance.System);
            AppearanceChanged?.Invoke();
        });

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        // Invalidate pending screen work synchronously, before waiting for a
        // settings transaction, an import or a slow device to finish.
        var screen = _screen?.CloseAsync(!DesktopPaused && Settings.OffOnExit).AsTask();
        var login = _login?.CloseAsync();
        _heartbeat.Stop();
        _animation.Stop();
        _clock?.Dispose();
        // Supersede a pending first write before a settings flush, login
        // transaction or device handoff can block. A paused router replays
        // its newest intent when the active operation releases it.
        if (_started && !DesktopPaused && _output != null)
        {
            if (Settings.OffOnExit) _output.Send(Settings, Rgb.Black);
            else if (HeaderTest != HeaderPhase.None)
                _output.Send(Settings, State.ColorAt(Stopwatch.GetElapsedTime(_phaseStart).TotalSeconds));
        }
        Flush();
        if (_started)
        {
            SystemEvents.SessionSwitch -= SessionSwitch;
            SystemEvents.PowerModeChanged -= PowerChanged;
            SystemEvents.UserPreferenceChanged -= PreferenceChanged;
            SystemEvents.TimeChanged -= TimeChanged;
        }
        _import?.Cancel();
        var outputs = CloseOutputsAsync(screen);
        if (login != null)
        {
            try { await login; }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
            {
                // The settings page observes the same exception. A late RPC
                // must not abort output cleanup or extend the login deadline.
                Record(LogEvent.Failure(LogArea.Settings, e));
            }
        }
        await outputs.ConfigureAwait(false);
    }

    private async Task CloseOutputsAsync(Task? screen)
    {
        if (_output == null) return;
        _headerChange?.Cancel();
        await _headerWork;
        if (_engine != null) await _engine.BeginShutdownAsync();
        try { await _output.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            if (_engine != null) await _engine.ReleaseAsync().ConfigureAwait(false);
            if (screen != null) await screen.ConfigureAwait(false);
            if (_started && _hardware != null) History.Save(DataFolder);
        }
    }
}
