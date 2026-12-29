using System.Security.AccessControl;
using System.Security.Principal;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;

namespace Luma.Windows.Services;

/// <summary>The tray is the sole hardware owner. There is at most one local view.</summary>
internal sealed class PanelHost(Session model, Action notifyTray, Action exit, Action fallback,
    Func<CancellationToken, bool>? verify = null, Func<Guid, CancellationToken, Task<PanelWire>>? launch = null,
    int verdictMilliseconds = PanelHost.VerdictMilliseconds)
{
    // A view is judged before it starts, and the walk reads every entry of its location.
    // A file system that does not answer must not keep the view, or an exit, waiting
    // longer than this. The view itself has its own budget once the verdict is in.
    internal const int VerdictMilliseconds = 3000;
    private const int LaunchMilliseconds = 14000;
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
    private int _handoffVersion;
    private TaskCompletionSource<bool>? _handoff;
    // Observed during Serve, so an exception after the panel was ready cannot lose it.
    private bool _panelReady, _panelRetired;
    // Server state versions let the owner learn which state the view has really seen.
    // Every settings-bearing Welcome/State bumps _version and stores its snapshot; an
    // edit echoes the last accepted version, so the merge base is exact instead of guessed.
    internal const int KeptSnapshots = 8;
    private readonly Dictionary<int, Preferences> _snapshots = [];
    private int _version;
    private int _lastEditVersion;
    private Preferences? _lastEdited;

    // An elevated owner may start only another view of its own executable, and only
    // from a location a standard user cannot alter: the view loads every assembly
    // beside the image again on each launch. Keep the image open without
    // delete/write sharing until the owner exits. If the image or its location
    // cannot be verified the existing in-process view remains available.
    internal static bool CanLaunch(string? executable, bool elevated, out FileStream? pin,
        CancellationToken cancellation = default)
    {
        pin = null;
        if (executable == null || !Path.IsPathFullyQualified(executable) ||
            !Path.GetFileName(executable).Equals("Luma.exe", StringComparison.OrdinalIgnoreCase)) return false;
        if (!elevated) return true;
        try
        {
            if (!Environment.Is64BitProcess ||
                !string.Equals(Environment.ProcessPath, executable, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetDirectoryName(executable),
                Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase)) return false;
            if (Unprotected(executable, Alterable, cancellation) != null) return false;
            cancellation.ThrowIfCancellationRequested();
            pin = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
            return true;
        }
        // Reading a security descriptor can also fail with argument, not-supported
        // or invalid-operation errors. Each leaves the location unconfirmed, which
        // keeps the view in-process; none may break the start of the tray.
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        { return false; }
    }

    // The same verdict for a location whose image the owner already keeps pinned. The
    // short-lived pin of this check is released at once.
    internal static bool RemainsLaunchable(string? executable, bool elevated, CancellationToken cancellation = default)
    {
        if (!CanLaunch(executable, elevated, out var probe, cancellation)) return false;
        probe?.Dispose();
        return true;
    }

    // Only an administrator, SYSTEM or TrustedInstaller may own or change the image,
    // its folder and everything in it. Everyone, Users, Authenticated Users,
    // application packages and personal accounts are all within a standard user's reach.
    private static readonly SecurityIdentifier[] Privileged =
    [
        new(WellKnownSidType.LocalSystemSid, null), new(WellKnownSidType.BuiltinAdministratorsSid, null),
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464")
    ];
    // These two only ever apply to the owner, who is checked on its own.
    private static readonly SecurityIdentifier[] OwnerOnly =
        [new(WellKnownSidType.CreatorOwnerSid, null), new("S-1-3-4")];
    // Above the application folder only replacing, redirecting or re-permitting an entry
    // matters. Inside it, adding or appending a file matters just as much. A stored
    // entry may carry FILE_GENERIC_ALL and FILE_GENERIC_WRITE instead of specific rights.
    private const FileSystemRights Generic = (FileSystemRights)0x50000000;
    internal const FileSystemRights Replaceable = FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes | FileSystemRights.ChangePermissions |
        FileSystemRights.TakeOwnership | Generic;
    internal const FileSystemRights Writable = Replaceable | FileSystemRights.WriteData | FileSystemRights.AppendData;

    // True when a standard user can change this entry. The owner may always rewrite the
    // permissions, so the owner matters as much as the granted rights. An inherit-only
    // grant applies to entries created later, never to this one.
    internal static bool Alterable(FileSystemSecurity entry, FileSystemRights risky)
    {
        if (entry.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !Privileged.Contains(owner)) return true;
        // GetAccessRules leaves out an entry it cannot represent, such as one bound to
        // an object GUID. A grant this rule cannot read leaves the entry unjudged.
        var stored = new RawSecurityDescriptor(entry.GetSecurityDescriptorBinaryForm(), 0);
        if (stored.DiscretionaryAcl is { } raw)
            foreach (var ace in raw)
                if (ace.AceType is not (AceType.AccessAllowed or AceType.AccessDenied)) return true;
        foreach (FileSystemAccessRule rule in entry.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0 ||
                (rule.FileSystemRights & risky) == 0) continue;
            if (rule.IdentityReference is not SecurityIdentifier sid || !Privileged.Contains(sid) && !OwnerOnly.Contains(sid))
                return true;
        }
        return false;
    }

    // The first entry at or above an image that a standard user can alter, or null.
    // A reparse point is refused unread: its target is not this path. A walk that has
    // been given up ends at the next entry it would have read.
    internal static string? Unprotected(string executable, CancellationToken cancellation = default) =>
        Unprotected(executable, Alterable, cancellation);

    private static bool Alterable(FileSystemInfo entry, FileSystemRights risky)
    {
        FileSystemSecurity security = entry is FileInfo file
            ? file.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
            : ((DirectoryInfo)entry).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        return Alterable(security, risky);
    }

    // The verdict is a parameter so desktop checks can drive the walk over a known tree.
    internal static string? Unprotected(string executable, Func<FileSystemInfo, FileSystemRights, bool> alterable,
        CancellationToken cancellation = default)
    {
        static bool Linked(FileSystemInfo entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0;
        var application = new DirectoryInfo(Path.GetDirectoryName(executable)!);
        DirectoryInfo? folder = application;
        // The application folder must also refuse new files; its ancestors need not.
        for (bool inside = true; folder != null; folder = folder.Parent, inside = false)
        {
            cancellation.ThrowIfCancellationRequested();
            if (Linked(folder) || alterable(folder, inside ? Writable : Replaceable)) return folder.FullName;
        }
        var pending = new Stack<DirectoryInfo>();
        pending.Push(application);
        while (pending.TryPop(out DirectoryInfo? current))
            foreach (var entry in current.EnumerateFileSystemInfos())
            {
                cancellation.ThrowIfCancellationRequested();
                if (Linked(entry) || alterable(entry, Writable)) return entry.FullName;
                if (entry is DirectoryInfo child) pending.Push(child);
            }
        return null;
    }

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
        _panelReady = false;
        try
        {
            if (_stopping) return;
            // The verdict reads every entry of the location, so it stays off the
            // dispatcher, and it runs under the startup token from the start: an exit
            // cancels the wait instead of waiting for a file system that does not
            // answer, and a verdict that outlives its budget only reads. Once this has
            // stopped waiting it can no longer reach the session, start a view or
            // decide the fallback. Returning here leaves the panel not ready, and the
            // cleanup below keeps this and the following views in-process.
            using var setup = _starting = new CancellationTokenSource(verdictMilliseconds);
            // Taken while the source is alive: a verdict still queued when this has let
            // go is dropped before it starts, and never reads the disposed source.
            var token = setup.Token;
            bool permitted;
            try { permitted = await Task.Run(() => Permitted(token), token).WaitAsync(token); }
            catch (OperationCanceledException) { return; }
            // The dispatcher may only get back to a verdict that came back in time after
            // the budget of that verdict has ended. The source is cancelled by then, and
            // a later deadline does not revive it, so this counts as a late verdict too.
            if (!permitted || _stopping || setup.IsCancellationRequested) return;
            setup.CancelAfter(LaunchMilliseconds);
            var id = Guid.NewGuid();
            using var wire = await (launch ?? Launch)(id, token);
            await Serve(wire, setup);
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
            // Edits and their merge bases belong to one authenticated view.
            _snapshots.Clear();
            _lastEdited = _sent = null;
            model.WatchScreen(false);
            model.SetPreviewVisible(false);
            model.Flush();
            if (_child is { } child)
            {
                try
                {
                    // Closing the pipe sends the view through Session.DisposeAsync.
                    // Allow its in-flight login change to finish or reach the original
                    // deadline, then give the dispatcher time to tear down the window.
                    await child.WaitForExitAsync().WaitAsync(LoginAccess.Budget + TimeSpan.FromSeconds(1));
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
                if (!_panelReady || !_panelRetired && !_hidden) fallback();
                else if (_show) Show(_message);
            }
        }
    }

    // The location was judged when the tray started. Judge it again right before
    // another elevated view would load from it. A refusal, and a state that cannot
    // be read at all, both keep the view in-process. A walk that was given up ends
    // as a refusal, which nobody is waiting for any more.
    private bool Permitted(CancellationToken cancellation)
    {
        try { return verify?.Invoke(cancellation) ?? true; }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { return false; }
    }

    // Another view of this executable, authenticated over a pipe named for this launch.
    // Checked before anything exists: a token that ended before this got to run, by an
    // exit or by a budget while the dispatcher was busy, must not still start a process.
    internal async Task<PanelWire> Launch(Guid id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pipe = PanelWire.Listen(id);
        try
        {
            var command = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory
            };
            command.ArgumentList.Add("--panel");
            command.ArgumentList.Add(id.ToString("N"));
            command.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            _child = Process.Start(command) ?? throw new IOException("无法启动面板。");
            // The accepted wire owns the stream from here on.
            return await PanelWire.Accept(pipe, _child.Id, token);
        }
        catch { pipe.Dispose(); throw; }
    }

    // The connected phase of a panel lifetime. Split from Run so desktop checks can drive
    // the real serving loop over an accepted pipe without spawning a window process.
    // The outcome is recorded in fields as it happens: an exception after the panel was
    // ready (or hid itself) must not lose that and force the single-process fallback.
    internal async Task<(bool Ready, bool Retired)> Serve(PanelWire wire, CancellationTokenSource setup)
    {
        bool ready = false, retired = false;
        _wire = wire;
        _panelReady = _panelRetired = false;
        // A fresh connection starts a new edit chain; a version echoed from the previous
        // panel must never ride on that panel's last accepted edit.
        _lastEditVersion = 0;
        _lastEdited = null;
        _revision = 0;
        _hidden = false;
        _sent = model.Settings;
        _version++;
        _snapshots[_version] = model.Settings;
        TrimSnapshots();
        wire.Send(WithState(new(PanelOp.Welcome, Text: _message)
        {
            Devices = model.Report, Engine = EngineSnapshot(), Screen = model.Screen, Paused = model.ClipPaused,
            Position = _last, Settings = model.Settings, HeaderTest = model.HeaderTest,
            ChangingHeaders = model.ChangingHeaders, Version = _version
        }));
        _message = null;
        Listen();
        while (!_stopping)
        {
            var packet = await wire.Receive(ready ? default : setup.Token);
            if (_stopping) break;
            if (packet.Op == PanelOp.Ready)
            {
                ready = _panelReady = true;
                setup.CancelAfter(Timeout.Infinite);
                _starting = null;
                _show = false;
                continue;
            }
            if (packet.Op == PanelOp.Close)
            {
                retired = _panelRetired = true;
                _wire = null;
                break;
            }
            Handle(packet);
        }
        return (ready, retired);
    }

    private void TrimSnapshots()
    {
        while (_snapshots.Count > KeptSnapshots)
            _snapshots.Remove(_snapshots.Keys.Min());
    }

    private EngineView? EngineSnapshot() => model.Engine is { } engine
        ? new(engine.Busy, engine.Installing, engine.Running, engine.Status, engine.PreservingMsi) : null;

    /// <summary>
    /// A panel edit writes back the whole view it holds, which may be older than the tray's
    /// latest actions. Only fields that differ from the panel's last known view were really
    /// changed by the user; every other field keeps the tray's authoritative value. The
    /// current scene merges per field so a tray brightness change survives a colour edit.
    /// </summary>
    internal static Preferences Merge(Preferences current, Preferences known, Preferences edited)
    {
        if (edited == known) return current;
        bool Changed<T>(T a, T b) => !EqualityComparer<T>.Default.Equals(a, b);
        bool ChangedList<T>(T[] a, T[] b) => !ReferenceEquals(a, b) && !a.SequenceEqual(b);
        var changedUsb = known.DirectUsb ^ edited.DirectUsb;
        return current with
        {
            Power = Changed(edited.Power, known.Power) ? edited.Power : current.Power,
            Current = Changed(edited.Current, known.Current)
                ? MergeScene(current.Current, known.Current, edited.Current) : current.Current,
            Presets = ChangedList(edited.Presets, known.Presets) ? edited.Presets : current.Presets,
            Rules = ChangedList(edited.Rules, known.Rules) ? edited.Rules : current.Rules,
            ScheduleEnabled = Changed(edited.ScheduleEnabled, known.ScheduleEnabled) ? edited.ScheduleEnabled : current.ScheduleEnabled,
            OverrideUntil = Changed(edited.OverrideUntil, known.OverrideUntil) ? edited.OverrideUntil : current.OverrideUntil,
            SleepAt = Changed(edited.SleepAt, known.SleepAt) ? edited.SleepAt : current.SleepAt,
            IdleEnabled = Changed(edited.IdleEnabled, known.IdleEnabled) ? edited.IdleEnabled : current.IdleEnabled,
            IdleMinutes = Changed(edited.IdleMinutes, known.IdleMinutes) ? edited.IdleMinutes : current.IdleMinutes,
            IdleBrightness = Changed(edited.IdleBrightness, known.IdleBrightness) ? edited.IdleBrightness : current.IdleBrightness,
            LockOff = Changed(edited.LockOff, known.LockOff) ? edited.LockOff : current.LockOff,
            Theme = Changed(edited.Theme, known.Theme) ? edited.Theme : current.Theme,
            CloseToTray = Changed(edited.CloseToTray, known.CloseToTray) ? edited.CloseToTray : current.CloseToTray,
            OffOnExit = Changed(edited.OffOnExit, known.OffOnExit) ? edited.OffOnExit : current.OffOnExit,
            ReduceMotion = Changed(edited.ReduceMotion, known.ReduceMotion) ? edited.ReduceMotion : current.ReduceMotion,
            Output = Changed(edited.Output, known.Output) ? edited.Output : current.Output,
            SdkPort = Changed(edited.SdkPort, known.SdkPort) ? edited.SdkPort : current.SdkPort,
            WledAddress = Changed(edited.WledAddress, known.WledAddress) ? edited.WledAddress : current.WledAddress,
            OpenRgbMemoryOnly = Changed(edited.OpenRgbMemoryOnly, known.OpenRgbMemoryOnly) ? edited.OpenRgbMemoryOnly : current.OpenRgbMemoryOnly,
            PreserveMsiBoard = Changed(edited.PreserveMsiBoard, known.PreserveMsiBoard) ? edited.PreserveMsiBoard : current.PreserveMsiBoard,
            DirectMemory = Changed(edited.DirectMemory, known.DirectMemory) ? edited.DirectMemory : current.DirectMemory,
            DirectFusion = Changed(edited.DirectFusion, known.DirectFusion) ? edited.DirectFusion : current.DirectFusion,
            DirectUsb = (current.DirectUsb & ~changedUsb) | (edited.DirectUsb & changedUsb),
            CorsairLeds = Changed(edited.CorsairLeds, known.CorsairLeds) ? edited.CorsairLeds : current.CorsairLeds,
            UniFans = Changed(edited.UniFans, known.UniFans) ? edited.UniFans : current.UniFans,
            DirectAddressable = Changed(edited.DirectAddressable, known.DirectAddressable)
                ? edited.DirectAddressable : current.DirectAddressable,
            DirectSteelSeries = Changed(edited.DirectSteelSeries, known.DirectSteelSeries)
                ? edited.DirectSteelSeries : current.DirectSteelSeries,
            Screen = Changed(edited.Screen, known.Screen) ? edited.Screen : current.Screen,
            HeaderLeds = Changed(edited.HeaderLeds, known.HeaderLeds) ? edited.HeaderLeds : current.HeaderLeds,
            Order = Changed(edited.Order, known.Order) ? edited.Order : current.Order,
            Excluded = ChangedList(edited.Excluded, known.Excluded) ? edited.Excluded : current.Excluded
        };
    }

    private static Scene MergeScene(Scene current, Scene known, Scene edited)
    {
        if (edited == known) return current;
        bool Changed<T>(T a, T b) => !EqualityComparer<T>.Default.Equals(a, b);
        return current with
        {
            Name = Changed(edited.Name, known.Name) ? edited.Name : current.Name,
            Color = Changed(edited.Color, known.Color) ? edited.Color : current.Color,
            Secondary = Changed(edited.Secondary, known.Secondary) ? edited.Secondary : current.Secondary,
            Effect = Changed(edited.Effect, known.Effect) ? edited.Effect : current.Effect,
            Brightness = Changed(edited.Brightness, known.Brightness) ? edited.Brightness : current.Brightness,
            Speed = Changed(edited.Speed, known.Speed) ? edited.Speed : current.Speed
        };
    }

    private PanelPacket WithState(PanelPacket packet) => packet with
    {
        State = model.State, Color = model.PreviewColor, Folder = model.DataFolder,
        NextChange = model.NextChange, SaveProblem = model.SaveProblem, TrayWarning = model.TrayWarning
    };

    private void StateChanged()
    {
        var next = model.Settings;
        var settings = _sent == next ? null : next;
        var version = _version;
        if (settings != null)
        {
            version = ++_version;
            _snapshots[version] = next;
            TrimSnapshots();
        }
        _wire?.Send(WithState(new(PanelOp.State, _revision) { Settings = settings, Version = version }));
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

    internal async Task<bool> CanRetireAsync()
    {
        if (_wire == null) return _lifetime == null || _panelRetired;
        if (!_panelReady || _handoff != null) return false;
        var reply = _handoff = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _wire.Send(new(PanelOp.CheckHandoff, ++_handoffVersion));
            return await reply.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (TimeoutException) { return false; }
        finally { _handoff = null; }
    }

    private void Handle(PanelPacket packet)
    {
        switch (packet.Op)
        {
            case PanelOp.ReadyHandoff or PanelOp.BusyHandoff when packet.Number == _handoffVersion:
                _handoff?.TrySetResult(packet.Op == PanelOp.ReadyHandoff);
                break;
            case PanelOp.Edit when packet.Settings != null && packet.Number > _revision:
                var edited = packet.Settings.Validate();
                // The merge base is the state the panel confirms having seen. Two edits on
                // the same confirmation ride on the panel's own previous edit instead.
                var known = packet.Version != 0 && packet.Version == _lastEditVersion && _lastEdited is { } prior
                    ? prior
                    : _snapshots.TryGetValue(packet.Version, out var snap) ? snap : null;
                _revision = packet.Number;
                if (known == null)
                {
                    // The confirmation is too old to still be remembered. Applying the whole
                    // stale view would resurrect fields the tray has since moved, so the edit
                    // is refused: the authoritative state is pushed back for a fresh base.
                    _lastEditVersion = 0;
                    _lastEdited = null;
                    _sent = edited;
                    StateChanged();
                    break;
                }
                var settings = Merge(model.Settings, known, edited);
                var before = model.Settings;
                model.UserActivity();
                _lastEditVersion = packet.Version;
                _lastEdited = edited;
                // The panel still holds its own stale view; sending it as _sent forces the
                // merged result back so the view resyncs to the tray's newer actions.
                _sent = edited;
                model.Set(settings);
                if (settings == before)
                    // Session.Set skipped the change notification for a no-op merge; the
                    // view would keep its stale fields until the next unrelated change.
                    StateChanged();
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
            case PanelOp.RefreshReceiver: model.RefreshReceiver(); break;
            case PanelOp.HeaderTest: model.TestHeaders(packet.Number == 1); break;
            case PanelOp.ConfigureHeaders when packet.Text != null && packet.Lengths is { Length: >= 1 and <= 4 }:
                model.ConfigureHeaders(packet.Text, packet.Lengths);
                break;
            case PanelOp.Save: model.Flush(); break;
            case PanelOp.Record when packet.Event is { } entry:
                model.Record(entry);
                break;
            case PanelOp.ReadOutputValues:
                _wire?.Send(new(PanelOp.ReadOutputValues, packet.Number, model.OutputValues())
                    { DisplayHid = model.DisplayHid });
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
            case PanelOp.StartEngine or PanelOp.StopEngine or PanelOp.InstallDriver:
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
