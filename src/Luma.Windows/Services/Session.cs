using System.Windows.Threading;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Microsoft.Win32;

namespace Luma.Windows.Services;

/// <summary>All user intent is serialized on the UI thread. Hardware IO has its own single consumer.</summary>
internal sealed partial class Session : IAsyncDisposable
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly SettingsStore? _store;
    private readonly OutputRouter? _output;
    private readonly DispatcherTimer _heartbeat = new(DispatcherPriority.Background);
    private readonly DispatcherTimer _animation = new(DispatcherPriority.Background);
    private readonly DispatcherTimer _saveDelay = new(DispatcherPriority.Background);
    private readonly Stopwatch _phase = Stopwatch.StartNew();
    private readonly Stopwatch _painting = Stopwatch.StartNew();
    private readonly Stopwatch _lastIntent = new();
    private readonly Func<TimeSpan> _idle;
    private bool _locked;
    private bool _dirty;
    private bool _renderPreview;
    private bool _started;
    private bool _disposed;
    private DateTime _lastMinute;
    private Preferences? _lastSettings;
    private Rgb _lastColor;
    private HeaderPhase _lastPhase;
    private long _lastSend;

    public Preferences Settings { get; private set; }
    public LightingState State { get; private set; }
    public DeviceReport Report { get; private set; }
    public Rgb PreviewColor { get; private set; }
    private readonly HardwareEngine? _engine;
    private readonly PanelClient? _client;
    public bool IsPreviewSession => _store == null && _client == null;
    public bool IsPackaged { get; }
    public IHardwareEngine? Engine => IsPackaged ? null : _client as IHardwareEngine ?? _engine;
    public string? DataFolder => _store?.Folder ?? _client?.Folder;
    public bool KeepPanel => _import != null || Downloading;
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

    internal Session(Preferences preferences, SettingsStore? store = null, IOutputFactory? factory = null,
        Func<TimeSpan>? idle = null, bool packaged = false)
    {
        IsPackaged = packaged || DesktopPackage.Installed;
        _store = store;
        _idle = idle ?? Native.GetIdle;
        Settings = Automation.Expire(preferences.Validate(), DateTimeOffset.Now);
        _dirty = Settings != preferences || store is { HasData: false };
        State = Automation.Evaluate(Settings, DateTime.Now, TimeSpan.Zero, false);
        NextChange = Automation.NextChange(Settings, DateTime.Now);
        PreviewColor = State.ColorAt(0);
        Report = store == null ? new(ConnectionState.Preview, "预览会话，设备输出与设置保存已暂停。", [])
            : DeviceReport.Searching;
        if (store != null)
        {
            Record(new(LogArea.Session, LogState.Start));
            var transport = factory ?? new OutputFactory();
            _output = new OutputRouter(transport, report =>
            {
                if (!_dispatcher.HasShutdownStarted)
                    _dispatcher.BeginInvoke(() => OnReport(report));
            });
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
                _screen = new ScreenRuntime(PostScreenReport);
            }
        }
        _heartbeat.Interval = TimeSpan.FromSeconds(1);
        _heartbeat.Tick += (_, _) => Tick();
        _animation.Interval = TimeSpan.FromMilliseconds(50);
        _animation.Tick += (_, _) => Publish();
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
        if (Settings.StartHardwareEngine && Settings.Output is OutputKind.Auto or OutputKind.OpenRgb && Engine != null)
            _ = Engine.StartAsync();
    }

    public void SetPreviewVisible(bool visible)
    {
        if (_renderPreview == visible) return;
        _renderPreview = visible;
        if (_client != null) { _client.Send(new(PanelOp.WatchHome, visible ? 1 : 0)); return; }
        UpdateTimers();
        if (visible) Publish(forcePreview: true);
    }

    private void UpdateTimers()
    {
        var active = _started && State.Animated &&
            (Report.State == ConnectionState.Ready || (_renderPreview && !Settings.ReduceMotion));
        if (active)
        {
            var interval = Effects.Interval(State.Scene, State.Level);
            if (_animation.Interval != interval) _animation.Interval = interval;
        }
        _animation.IsEnabled = active;
    }

    private void OnReport(DeviceReport report)
    {
        if (_disposed) return;
        if (Report.State == report.State && Report.Message == report.Message &&
            Report.Devices.SequenceEqual(report.Devices) && Report.Skipped.SequenceEqual(report.Skipped) &&
            Report.Sources.SequenceEqual(report.Sources)) return;
        Report = report;
        Record(LogEvent.Connection(report));
        UpdateTimers();
        if (HeaderTest != HeaderPhase.None && !CanTestHeaders) TestHeaders(false);
        else DevicesChanged?.Invoke();
    }

    public void Set(Preferences next)
    {
        if (next == Settings) return;
        var previous = Settings;
        Settings = next.Validate();
        if (Settings.SdkPort != previous.SdkPort || Settings.Output != previous.Output ||
            Settings.OpenRgbMemoryOnly != previous.OpenRgbMemoryOnly)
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
        Update(true, next.OpenRgbMemoryOnly != previous.OpenRgbMemoryOnly ||
            next.SdkPort != previous.SdkPort && next.Output == OutputKind.Auto);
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
        _lastIntent.Restart();
        Tick(true);
    }
    public void Inform(string message) => Notice?.Invoke(message);

    public void Tick(bool refresh = false)
    {
        if (_disposed) return;
        _engine?.CheckExit();
        var now = DateTimeOffset.Now;
        var expired = Automation.Expire(Settings, now);
        if (expired != Settings) Set(expired);
        var minute = now.LocalDateTime.Date.AddMinutes(now.Hour * 60 + now.Minute);
        if (minute != _lastMinute || refresh)
        {
            _lastMinute = minute;
            NextChange = Automation.NextChange(Settings, now.LocalDateTime);
            Minute?.Invoke();
        }
        Update(false, refresh);
    }

    private void Update(bool changed, bool refresh = false)
    {
        var idle = _started && Settings.IdleEnabled ? _idle() : TimeSpan.Zero;
        // UI Automation and some accessibility devices do not advance LASTINPUTINFO.
        if (_lastIntent.IsRunning && _lastIntent.Elapsed < idle) idle = _lastIntent.Elapsed;
        var state = Automation.Evaluate(Settings, DateTime.Now, idle, _locked);
        if (state.Scene.Effect != State.Scene.Effect) _phase.Restart();
        var notify = changed || State != state;
        State = state;
        var phaseChange = UpdateHeaderTest(refresh || notify);
        SendScreen();
        UpdateTimers();
        if (refresh || notify || phaseChange || !_animation.IsEnabled) Publish(refresh, notify);
        if (notify) Changed?.Invoke();
    }

    private void Publish(bool refresh = false, bool forcePreview = false)
    {
        var color = State.ColorAt(_phase.Elapsed.TotalSeconds);
        if (_started && _output != null)
        {
            // Quantization often repeats a color near the end of a breath. Avoid waking both
            // output queues, but keep the heartbeat for conflict detection and reconnection.
            var now = Environment.TickCount64;
            if (refresh || !ReferenceEquals(Settings, _lastSettings) || color != _lastColor ||
                HeaderTest != _lastPhase || now - _lastSend >= 950)
            {
                _output.Send(Settings, color, refresh, HeaderTest);
                _lastSettings = Settings;
                _lastColor = color;
                _lastPhase = HeaderTest;
                _lastSend = now;
            }
        }
        if (!forcePreview && (!_renderPreview || _painting.ElapsedMilliseconds < 75)) return;
        if (Settings.ReduceMotion) color = State.ColorAt(0);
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
            or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.ConsoleConnect)) return;
        _dispatcher.BeginInvoke(() =>
        {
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
        _heartbeat.Stop();
        _animation.Stop();
        Flush();
        if (_started)
        {
            SystemEvents.SessionSwitch -= SessionSwitch;
            SystemEvents.PowerModeChanged -= PowerChanged;
            SystemEvents.UserPreferenceChanged -= PreferenceChanged;
            SystemEvents.TimeChanged -= TimeChanged;
        }
        _import?.Cancel();
        if (_output == null) return;
        var screen = _screen?.CloseAsync(Settings.OffOnExit).AsTask();
        _headerChange?.Cancel();
        await _headerWork;
        if (_engine != null) await _engine.BeginShutdownAsync();
        // A late handshake may still be in flight before its Ready notification reaches the UI.
        // Make black the last desired frame even then. Preview and conflict checks still apply.
        if (_started && Settings.OffOnExit) _output.Send(Settings, Rgb.Black);
        else if (_started && HeaderTest != HeaderPhase.None)
            _output.Send(Settings, State.ColorAt(_phase.Elapsed.TotalSeconds));
        try { await _output.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            if (_engine != null) await _engine.ReleaseAsync().ConfigureAwait(false);
            if (screen != null) await screen.ConfigureAwait(false);
        }
    }
}
