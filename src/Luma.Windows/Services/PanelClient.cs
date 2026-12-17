using Luma.Windows.Hardware;

namespace Luma.Windows.Services;

/// <summary>A short-lived view. No output router, system hooks, hardware worker or scheduler.</summary>
internal sealed class PanelClient(PanelWire wire, PanelPacket welcome) : IHardwareEngine
{
    private TaskCompletionSource? _action;
    private TaskCompletionSource<string>? _log;
    private int _logId;

    private PanelOp _logOp;
    internal HidShape? DisplayHid { get; private set; }

    internal async Task<string> ReadLogAsync(bool outputValues = false)
    {
        var op = outputValues ? PanelOp.ReadOutputValues : PanelOp.ReadLog;
        if (_log != null)
        {
            // A normal export may never consume an opt-in response.
            if (_logOp != op) throw new TimeoutException();
            return await _log.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        _logOp = op;
        DisplayHid = null;
        _log = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Send(new(op, ++_logId));
            return await _log.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { _log = null; }
    }
    private EngineView? _engine = welcome.Engine;
    internal string Folder { get; private set; } = welcome.Folder ?? throw new InvalidDataException();
    internal int Revision { get; private set; }
    // The server state version this view has actually accepted and builds its edits on.
    internal int Version { get; private set; }
    internal void Send(PanelPacket item) => wire.Send(item);
    internal void Edit(Preferences settings) =>
        Send(new(PanelOp.Edit, ++Revision) { Settings = settings, Version = Version });
    internal void Confirmed(int version) => Version = version;

    internal void Update(PanelPacket packet)
    {
        if (packet.Op == _logOp && packet.Number == _logId && packet.Text != null && _log != null)
        {
            if (packet.Op == PanelOp.ReadOutputValues) DisplayHid = packet.DisplayHid;
            _log.TrySetResult(packet.Text);
        }
        if (packet.Folder != null) Folder = packet.Folder;
        if (packet.Engine != null) _engine = packet.Engine;
        if (packet.Op == PanelOp.EngineDone)
        {
            _action?.TrySetResult();
            _action = null;
        }
    }

    public bool Busy => _action != null || _engine?.Busy == true;
    public bool Running => _engine?.Running == true;
    public bool PreservingMsi => _engine is { Running: true, PreservingMsi: true };
    public bool Installing => _engine?.Installing == true;
    public string? Status => _engine?.Status;
    public ComponentStore Store => new(AppContext.BaseDirectory, Folder);

    private Task Action(PanelOp op)
    {
        if (Busy) return _action?.Task ?? Task.CompletedTask;
        _action = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Send(new(op));
        return _action.Task;
    }

    public void Cancel() => Send(new(PanelOp.CancelEngine));
    public Task StartAsync() => Action(PanelOp.StartEngine);
    public Task StopAsync() => Action(PanelOp.StopEngine);
    public Task InstallAsync(ComponentPackage package) => Action(package == ComponentStore.Driver ? PanelOp.InstallDriver : throw new InvalidDataException());
}

internal sealed partial class Session
{
    internal Session(PanelClient remote, PanelPacket hello) : this(hello.Settings ?? throw new InvalidDataException())
    {
        _client = remote;
        Receive(hello);
    }

    // An edit is visible immediately in the window. A late acknowledgement must not overwrite
    // a newer slider position. The owner remains authoritative for schedules, tray actions and IO.
    internal void Receive(PanelPacket packet)
    {
        if (_client == null || _disposed) return;
        var previousFolder = DataFolder;
        _client.Update(packet);
        switch (packet.Op)
        {
            case PanelOp.CheckHandoff:
                // All preceding edits are already on the ordered channel.
                _client.Send(new(CanRetire ? PanelOp.ReadyHandoff : PanelOp.BusyHandoff, packet.Number));
                return;
            case PanelOp.Welcome:
            case PanelOp.State:
                if (packet.Number < _client.Revision) return;
                if (packet.Settings != null && packet.Version != 0) _client.Confirmed(packet.Version);
                if (packet.Settings != null)
                {
                    var previous = Settings.Theme;
                    Settings = packet.Settings.Validate();
                    if (previous != Settings.Theme)
                    {
                        Theme.Apply(Settings.Theme);
                        AppearanceChanged?.Invoke();
                    }
                }
                bool changed = packet.Settings != null || previousFolder != DataFolder ||
                    State != packet.State || SaveProblem != packet.SaveProblem ||
                    NextChange != packet.NextChange || TrayWarning != packet.TrayWarning;
                TrayWarning = packet.TrayWarning;
                State = packet.State ?? throw new InvalidDataException();
                SaveProblem = packet.SaveProblem;
                NextChange = packet.NextChange;
                if (packet.Color != null) PreviewColor = packet.Color.Value;
                if (changed) Changed?.Invoke();
                break;
            case PanelOp.Minute:
                NextChange = packet.NextChange;
                Minute?.Invoke();
                break;
            case PanelOp.Theme when Settings.Theme == Appearance.System:
                if (Theme.Dark != Theme.SystemDark)
                {
                    Theme.Apply(Appearance.System);
                    AppearanceChanged?.Invoke();
                }
                break;
            case PanelOp.Color when packet.Color != null:
                PreviewColor = packet.Color.Value;
                Frame?.Invoke(PreviewColor);
                break;
            case PanelOp.Notice when packet.Text != null:
                Inform(packet.Text);
                break;
        }
        if (packet.Devices != null)
        {
            Report = packet.Devices;
            HeaderTest = packet.HeaderTest;
            ChangingHeaders = packet.ChangingHeaders;
        }
        if (packet.Engine != null || packet.Devices != null) DevicesChanged?.Invoke();
        if (packet.Screen != null)
        {
            Screen = packet.Screen;
            ClipPaused = packet.Paused;
            ScreenChanged?.Invoke();
        }
    }
}
