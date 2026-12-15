using Luma.Core.Hardware;
using Luma.Windows.Hardware;

namespace Luma.Windows.Services;

/// <summary>The tray is the sole hardware owner. There is at most one local view.</summary>
internal sealed class PanelHost(Session model, Action notifyTray, Action exit, Action fallback)
{
    private PanelWire? _wire;
    private Process? _child;
    private Task? _lifetime;
    private CancellationTokenSource? _starting;
    private PanelPosition? _last;
    private Preferences? _sent;
    private PanelPacket? _lastScreen;
    private bool _watchScreen;
    private bool _stopping, _show, _hidden;
    private string? _message;
    private int _revision;

    internal void Show(string? notice)
    {
        if (_stopping) return;
        if (notice != null) _message = notice;
        _show = true;
        if (_lifetime == null)
            _lifetime = Run();
        else if (_wire != null)
        {
            _hidden = false;
            _wire.Send(new(PanelOp.Show, Text: _message));
            _message = null;
        }
    }

    private async Task Run()
    {
        // Yield once before any possible launch failure so Show always records this task.
        await Task.Yield();
        bool ready = false, retired = false;
        try
        {
            if (_stopping) return;
            var id = Guid.NewGuid();
            using var pipe = PanelWire.Listen(id);
            var command = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory
            };
            command.ArgumentList.Add("--panel");
            command.ArgumentList.Add(id.ToString("N"));
            command.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            _child = Process.Start(command) ?? throw new IOException("无法启动面板。");
            using var setup = _starting = new CancellationTokenSource(14000);
            using var wire = await PanelWire.Accept(pipe, _child.Id, setup.Token);
            _wire = wire;
            _revision = 0;
            _hidden = false;
            _sent = model.Settings;
            wire.Send(WithState(new(PanelOp.Welcome, Text: _message)
            {
                Devices = model.Report, Engine = EngineSnapshot(), Screen = model.Screen, Paused = model.ClipPaused,
                Position = _last, Settings = model.Settings, HeaderTest = model.HeaderTest,
                ChangingHeaders = model.ChangingHeaders
            }));
            _message = null;
            Listen();
            while (!_stopping)
            {
                var packet = await wire.Receive(ready ? default : setup.Token);
                if (_stopping) break;
                if (packet.Op == PanelOp.Ready)
                {
                    ready = true;
                    setup.CancelAfter(Timeout.Infinite);
                    _starting = null;
                    _show = false;
                    continue;
                }
                if (packet.Op == PanelOp.Close)
                {
                    retired = true;
                    _wire = null;
                    break;
                }
                Handle(packet);
            }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            // Losing a view must not stop a schedule, reset a color or strand the hardware.
            Debug.WriteLine($"Panel unavailable: {e.GetType().Name} {e.HResult:X8}");
        }
        finally
        {
            _starting = null;
            _wire = null;
            Unlisten();
            _watchScreen = false;
            _lastScreen = null;
            model.WatchScreen(false);
            model.SetPreviewVisible(false);
            model.Flush();
            if (_child is { } child)
            {
                try
                {
                    // Peer shutdown closes the pipe and normally exits on its own dispatcher.
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4));
                }
                catch (TimeoutException)
                {
                    // A stuck child has neither settings ownership nor any device handles.
                    // Never target a process by name or an existing window.
                    try { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }
                finally { child.Dispose(); _child = null; }
            }
            _lifetime = null;
            if (!_stopping)
            {
                if (!ready || !retired && !_hidden) fallback();
                else if (_show) Show(_message);
            }
        }
    }

    private EngineView? EngineSnapshot() => model.Engine is { } engine
        ? new(engine.Busy, engine.Installing, engine.Running, engine.Status) : null;

    private PanelPacket WithState(PanelPacket packet) => packet with
    {
        State = model.State, Color = model.PreviewColor, Folder = model.DataFolder,
        NextChange = model.NextChange, SaveProblem = model.SaveProblem, TrayWarning = model.TrayWarning
    };

    private void StateChanged()
    {
        var next = model.Settings;
        _wire?.Send(WithState(new(PanelOp.State, _revision) { Settings = _sent == next ? null : next }));
        _sent = next;
    }

    private void Minute() => _wire?.Send(new(PanelOp.Minute) { NextChange = model.NextChange });
    private void ThemeChanged() => _wire?.Send(new(PanelOp.Theme));
    private void Color(Rgb color) => _wire?.Send(new(PanelOp.Color) { Color = color });
    private void Notice(string text) => _wire?.Send(new(PanelOp.Notice, Text: text));
    internal void TrayUnavailable(string text)
    {
        if (_wire == null || _hidden) Show(text);
        else Notice(text);
    }
    private void Devices() => _wire?.Send(new(PanelOp.Devices)
        { Devices = model.Report, Engine = EngineSnapshot(), HeaderTest = model.HeaderTest,
          ChangingHeaders = model.ChangingHeaders });
    // Outside the screen page, keep status, errors and playback changes but skip sensor-only
    // ticks. Strip any in-flight frame and immediately resync on a quick return to the page.
    internal static PanelPacket? ScreenUpdate(PanelPacket? previous, ScreenReport next, bool paused, bool watching)
    {
        if (!watching && next.Preview != null) next = next with { Preview = null };
        if (previous?.Screen is { } last && paused == previous.Paused &&
            (last == next || !watching && last == (next with { Sensors = last.Sensors }))) return null;
        return new(PanelOp.Screen) { Screen = next, Paused = paused };
    }

    private void Screen()
    {
        if (_wire == null || ScreenUpdate(_lastScreen, model.Screen, model.ClipPaused, _watchScreen) is not { } update)
            return;
        _lastScreen = update;
        _wire.Send(update);
    }

    private void WatchScreen(bool watching)
    {
        if (_watchScreen == watching) return;
        _watchScreen = watching;
        model.WatchScreen(watching);
        Screen();
    }

    private void Listen()
    {
        model.Changed += StateChanged;
        model.Minute += Minute;
        model.AppearanceChanged += ThemeChanged;
        model.Frame += Color;
        model.Notice += Notice;
        model.DevicesChanged += Devices;
        model.ScreenChanged += Screen;
    }

    private void Unlisten()
    {
        model.Changed -= StateChanged;
        model.Minute -= Minute;
        model.AppearanceChanged -= ThemeChanged;
        model.Frame -= Color;
        model.Notice -= Notice;
        model.DevicesChanged -= Devices;
        model.ScreenChanged -= Screen;
    }

    private void Handle(PanelPacket packet)
    {
        switch (packet.Op)
        {
            case PanelOp.Edit when packet.Settings != null && packet.Number > _revision:
                var settings = packet.Settings.Validate();
                model.UserActivity();
                _revision = packet.Number;
                _sent = settings;
                model.Set(settings);
                break;
            case PanelOp.Hide:
                _last = packet.Position;
                _show = false;
                _hidden = true;
                model.SetPreviewVisible(false);
                WatchScreen(false);
                model.Flush();
                notifyTray();
                break;
            case PanelOp.Exit: exit(); break;
            case PanelOp.Refresh: model.Refresh(); break;
            case PanelOp.HeaderTest: model.TestHeaders(packet.Number == 1); break;
            case PanelOp.ConfigureHeaders when packet.Text != null && packet.Lengths is { Length: >= 1 and <= 4 }:
                model.ConfigureHeaders(packet.Text, packet.Lengths);
                break;
            case PanelOp.Save: model.Flush(); break;
            case PanelOp.Record when packet.Event is { } entry:
                model.Record(entry);
                break;
            case PanelOp.ReadLog:
                _wire?.Send(new(PanelOp.ReadLog, packet.Number, model.LocalLog()));
                break;
            case PanelOp.WatchHome: model.SetPreviewVisible(packet.Number == 1); break;
            case PanelOp.WatchScreen: WatchScreen(packet.Number == 1); break;
            case PanelOp.ReconnectScreen: model.ReconnectScreen(); break;
            case PanelOp.Seek: model.SeekClip(packet.Number); break;
            case PanelOp.ToggleClip: model.ToggleClip(); break;
            case PanelOp.RestartClip: model.RestartClip(); break;
            case PanelOp.CancelEngine: model.Engine?.Cancel(); break;
            case PanelOp.StartEngine or PanelOp.StopEngine or PanelOp.InstallEngine or PanelOp.InstallDriver:
                if (_wire != null) _ = EngineAction(_wire, packet.Op);
                break;
        }
    }

    private async Task EngineAction(PanelWire channel, PanelOp action)
    {
        if (model.Engine is not { } engine) return;
        try
        {
            await (action switch
            {
                PanelOp.StartEngine => engine.StartAsync(),
                PanelOp.StopEngine => engine.StopAsync(),
                PanelOp.InstallEngine => engine.InstallAsync(ComponentStore.Engine),
                PanelOp.InstallDriver => engine.InstallAsync(ComponentStore.Driver),
                _ => Task.CompletedTask
            });
        }
        finally { channel.Send(new(PanelOp.EngineDone) { Engine = EngineSnapshot() }); }
    }

    internal async Task StopAsync()
    {
        _stopping = true;
        _starting?.Cancel();
        _wire?.Dispose();
        if (_lifetime != null) await _lifetime;
    }
}
