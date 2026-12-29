using System.Security.Principal;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Luma.Windows.Hardware;
using Luma.Windows.Services;

// Luma's named P/Invokes are Windows or system driver APIs. In particular,
// an elevated launch must not look for them in a portable bundle or the cwd.
// The optional PawnIO API is opened separately by absolute path after hashing.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Luma.Windows;

public sealed partial class App
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private Application? _desktop;
    private int _exitCode;
    private Session? _session;
    private Tray? _tray;
    private MainWindow? _window;
    private PanelHost? _panels;
    private PanelStartup? _panelStartup;
    private bool _showPending;
    private PanelClient? _view;
    private DesktopOwnership? _ownership;
    private bool _exiting;
    private DesktopRetirement? _retirement;
    private bool _preview;
    private string? _notice;
    private readonly DispatcherTimer _retire = new(DispatcherPriority.ApplicationIdle)
        { Interval = TimeSpan.FromSeconds(2) };
    private int _page;
    private Rect _placement = Rect.Empty;
    private bool _maximized;

    // A tray needs an STA message pump but no WPF Application or resource
    // dictionaries. Build the visual environment only in a real window.
    [STAThread]
    public static int Main(string[] args)
    {
        using var participant = DesktopOwnership.MarkProcess();
        var app = new App();
        try
        {
            app._dispatcher.BeginInvoke(() => app.Start(args));
            Dispatcher.Run();
            return app._exitCode;
        }
        finally { app.Cleanup(); }
    }

    private async void Start(string[] args)
    {
        if (args.Length != 0 && args[0] == "--panel")
        {
            if (args.Length == 3 && Guid.TryParseExact(args[1], "N", out var id) &&
                int.TryParse(args[2], out int parent) && parent > 0) _ = Present(id, parent);
            else Shutdown(1);
            return;
        }
        _preview = args.Contains("--preview", StringComparer.OrdinalIgnoreCase);
        var silent = args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
        // Keep a preview isolated from the user's running lighting session.
        using var identity = WindowsIdentity.GetCurrent();
        var channel = _preview ? "Preview" : "Show";
        var owner = $@"Local\LumaRGB-{channel}-{identity.User?.Value}";
        var intent = UpdateGate.Parse(args, args.Length > 1 ? UpdateGate.CurrentScope() : "", PawnBus.Elevated);
        if (intent == LaunchIntent.Invalid || DesktopPackage.Installed && intent != LaunchIntent.Normal)
        {
            Shutdown((int)Handoff.Invalid);
            return;
        }
        if (!await AcquireOwnerAsync(owner, intent, silent)) return;

        var store = _preview ? null : DesktopPackage.OpenSettings();
        var load = store?.Load() ?? new LoadResult(new Preferences
        {
            Output = OutputKind.Preview, CloseToTray = false, IdleEnabled = false
        }, null);
        _notice = load.Notice;
        Theme.TrayOnly = true;
        Theme.Apply(load.Settings.Theme);
        _session = new Session(load.Settings, store)
        {
            Desktop = _preview ? null : new(PawnBus.Elevated, _ownership!.TookOver, silent)
        };
        if (store is { HasData: false })
        {
            _session.Flush();
            _notice ??= _session.SaveProblem;
        }
        if (!_preview)
        {
            _tray = new Tray(_session, ShowWindow, ExitApp);
            _tray.Unavailable += TrayUnavailable;
        }
        _retire.Tick += (_, _) => ReleaseHiddenPanel();
        if (!_ownership!.CanStart)
        {
            ExitApp();
            return;
        }
        _retirement = new(_session, () => _ownership.ShouldRetire, () => _ownership.CanStart,
            () => _panels?.CanRetireAsync() ?? Task.FromResult(true), ExitApp);
        _ownership.Publish(() => _dispatcher.BeginInvoke(() =>
        {
            if (!_exiting && !_retirement.Pending && _ownership.CanStart && !_session.DesktopPaused) DisplayPanel();
        }), RequestRetirementAsync);
        if (!_preview) _session.CheckDesktop += _retirement.CheckDesktop;
        _session.Start(foreground: !silent);
        if (!_preview)
        {
            // Only the choice of panel waits for the image. The tray, handoff and
            // hardware are already running, including during a silent start.
            _panelStartup = new PanelStartup(token =>
            {
                bool allowed = PanelHost.CanLaunch(Environment.ProcessPath, PawnBus.Elevated, out var pin, token);
                return (allowed, pin);
            }, PanelHost.VerdictMilliseconds);
            bool allowed = await _panelStartup.WaitAsync();
            if (_exiting) return;
            if (allowed)
                _panels = new PanelHost(_session, _tray!.NotifyMinimized, ExitApp, LocalFallback,
                    token => PanelHost.RemainsLaunchable(Environment.ProcessPath, PawnBus.Elevated, token));
            else ReleasePanelImage();
        }
        if (!silent || _preview || _notice != null || _showPending) DisplayPanel();
    }

    private async Task<bool> RequestRetirementAsync()
    {
        // A delayed UI thread must not exit later on a stale update request.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        return await _dispatcher.InvokeAsync(() => _retirement!.RetireAsync(deadline.Token),
            DispatcherPriority.Normal, deadline.Token).Task.Unwrap().ConfigureAwait(false);
    }

    internal sealed class DesktopRetirement(Session session, Func<bool> shouldRetire, Func<bool> attached,
        Func<Task<bool>> confirm, Action exit)
    {
        internal bool Pending { get; private set; }
        private bool _closing;

        internal void BeginClose()
        {
            _closing = true;
            // No more heartbeats after this point. Even a switch since the
            // last tick (or a transient unknown console) vetoes exit writes.
            if (!attached()) session.PauseDesktop(true);
        }

        private bool SampleDesktop()
        {
            // Coalesce requests, not console samples. A slow panel may be
            // deciding an ordinary upgrade while the active account changes.
            bool away = shouldRetire();
            if (away) session.PauseDesktop(true);
            // The debounce window may have restarted after a brief return.
            // Only a current positive console ID can resume a paused writer.
            else if (!Pending && session.DesktopPaused && attached()) session.PauseDesktop(false);
            return away;
        }

        internal async void CheckDesktop()
        {
            if (!_closing && SampleDesktop() && !Pending)
                await RetireAsync(CancellationToken.None, detached: true);
        }

        internal async Task<bool> RetireAsync(CancellationToken token, bool detached = false)
        {
            if (_closing) return true;
            if (Pending || !session.CanRetire) return false;
            Pending = true;
            try
            {
                if (!await confirm()) return false;
                if (_closing) return true;
                if (token.IsCancellationRequested || !session.SaveForHandoff() || token.IsCancellationRequested ||
                    detached && !shouldRetire()) return false;
                exit();
                return true;
            }
            finally
            {
                Pending = false;
                // A veto, cancellation or failed save can outlive the switch
                // in either direction. Resume only after the console is back.
                if (!_closing) SampleDesktop();
            }
        }
    }

    private async Task<bool> AcquireOwnerAsync(string owner, LaunchIntent intent, bool silent)
    {
        _ownership = new(owner, Environment.ProcessPath ?? "", PawnBus.Elevated, DesktopPackage.Installed,
            _preview ? null : ConsoleSeat.Current(), DesktopOwnership.Machine, DesktopOwnership.HasLegacyDesktop);
        var result = await _ownership.EnterAsync(intent, silent, AskToSwitch, WindowsLogin.PreferAdminAsync);
        if (result == null && _ownership.CanStart) return true;
        result ??= Handoff.OtherDesktop;
        bool authorized = _ownership.RequestedAdmin || intent != LaunchIntent.Normal;
        _ownership.Dispose();
        _ownership = null;

        if (result == Handoff.Access && !silent && !_preview && !PawnBus.Elevated && !DesktopPackage.Installed)
        {
            // The requester drops every ticket before opening UAC. The elevated
            // child checks the account, session and console all over again.
            if (authorized || MessageBox.Show("当前程序需要管理员权限才能打开已有的控制窗口。是否继续？",
                "Luma RGB", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK)
                result = await UpdateGate.ElevateAsync(intent == LaunchIntent.Normal ? LaunchIntent.Admin : intent,
                    UpdateGate.CurrentScope());
            else result = Handoff.Cancelled;
        }
        if (!silent && intent != LaunchIntent.Prepare && result is not (Handoff.Ready or Handoff.Cancelled))
            MessageBox.Show(UpdateGate.Explain(result.Value), "Luma RGB", MessageBoxButton.OK, MessageBoxImage.Information);
        Shutdown((int)result.Value);
        return false;
    }

    private static bool AskToSwitch()
    {
        var requested = typeof(App).Assembly.GetName().Version;
        if (requested == null) return false;
        using var self = Process.GetCurrentProcess();
        var processes = Process.GetProcessesByName("Luma");
        try
        {
            foreach (var other in processes)
            {
                try
                {
                    if (self.Id == other.Id || self.SessionId != other.SessionId ||
                        other.MainModule?.FileVersionInfo is not { ProductName: "Luma RGB" } info) continue;
                    var live = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
                    if (string.Equals(info.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) continue;
                    return MessageBox.Show($"正在运行 Luma RGB {live}。要切换到这个目录里的 {requested.ToString(3)} 吗？\n\n" +
                        "原程序会先保存设置、释放设备，然后退出。选择「否」打开原窗口。",
                        "Luma RGB · 切换版本", MessageBoxButton.YesNo, MessageBoxImage.Question,
                        MessageBoxResult.No) == MessageBoxResult.Yes;
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                    or ArgumentOutOfRangeException or FileNotFoundException) { }
            }
        }
        finally { foreach (var process in processes) process.Dispose(); }
        return false;
    }

    private void TrayUnavailable()
    {
        if (_exiting) return;
        if (_session?.TrayWarning is not { } warning) return;
        if (_panels != null) { _panels.TrayUnavailable(warning); return; }
        if (_window?.IsVisible == true) { _window.ToastMessage(warning); return; }
        _notice = warning;
        DisplayPanel();
    }

    private void ShowWindow()
    {
        if (_exiting) return;
        _session?.UserActivity();
        DisplayPanel();
    }

    private void DisplayPanel()
    {
        if (_exiting || _session == null) return;
        // Coalesce activations until startup has selected one kind of window.
        if (_panelStartup != null && _panels == null) { _showPending = true; return; }
        if (_panels != null)
        {
            _panels.Show(_notice);
            _notice = null;
            return;
        }
        ShowLocalPanel();
    }

    private void ShowLocalPanel()
    {
        if (_session == null) return;
        _retire.Stop();
        if (_window == null)
        {
            if (_desktop == null)
            {
                RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
                _desktop = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                _desktop.SessionEnding += (_, _) => _session.Flush();
                _desktop.Exit += (_, e) =>
                {
                    _exitCode = e.ApplicationExitCode;
                    _dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                };
                _desktop.Resources.MergedDictionaries.Add(new ResourceDictionary
                    { Source = new Uri("pack://application:,,,/Luma;component/Controls/Styles.xaml") });
                Theme.TrayOnly = false;
                Theme.Apply(_session.Settings.Theme);
            }
            _window = new MainWindow(_session) { RequestExit = ExitApp, ShowActivated = !_preview };
            _desktop.MainWindow = _window;
            _window.HiddenToTray += OnHidden;
            if (!_placement.IsEmpty && SystemParameters.WorkArea.Contains(_placement))
            {
                _window.WindowStartupLocation = WindowStartupLocation.Manual;
                _window.Left = _placement.Left;
                _window.Top = _placement.Top;
                _window.Width = _placement.Width;
                _window.Height = _placement.Height;
            }
            if (_page > 0) _window.Go(_page);
            if (_maximized) _window.WindowState = WindowState.Maximized;
            _window.Show();
        }
        else _window.ShowPanel();
        if (_notice != null)
        {
            _window.ToastMessage(_notice);
            _notice = null;
        }
    }

    private void ReleasePanelImage()
    {
        _panelStartup?.Dispose();
        _panelStartup = null;
    }

    private void LocalFallback()
    {
        _panels = null;
        ReleasePanelImage();
        _notice = "独立窗口暂不可用，已切换到单进程显示。";
        DisplayPanel();
    }

    private async Task Present(Guid id, int parent)
    {
        int code = 0;
        try
        {
            using var timeout = new CancellationTokenSource(10000);
            using var wire = await PanelWire.Connect(id, parent, timeout.Token);
            var hello = await wire.Receive(timeout.Token);
            if (hello.Op != PanelOp.Welcome || hello.Settings == null) throw new InvalidDataException();
            _view = new(wire, hello);
            _session = new Session(_view, hello);
            if (hello.Position is { } where)
            {
                _page = Math.Clamp(where.Page, 0, 5);
                _placement = new Rect(where.Left, where.Top, where.Width, where.Height);
                _maximized = where.Maximized;
            }
            _notice = hello.Text;
            _retire.Tick += (_, _) => ReleaseHiddenPanel();
            DisplayPanel();
            wire.Send(new(PanelOp.Ready));
            while (true)
            {
                var packet = await wire.Receive();
                if (packet.Op == PanelOp.Show)
                {
                    _notice = packet.Text;
                    DisplayPanel();
                }
                else _session.Receive(packet);
            }
        }
        catch (Exception e) when (e is EndOfStreamException or IOException or ObjectDisposedException) { }
        catch (Exception e) when (e is not (StackOverflowException or OutOfMemoryException))
        {
            Debug.WriteLine($"Panel error {e.GetType().Name} {e.HResult:X8}");
            code = 1;
        }
        finally
        {
            _exiting = true;
            _retire.Stop();
            _window?.ClosePanel();
            if (_session != null) await _session.DisposeAsync();
            Shutdown(code);
        }
    }

    private void OnHidden()
    {
        if (_window == null) return;
        var box = _window.RestoreBounds;
        if (box.IsEmpty) box = new Rect(_window.Left, _window.Top, _window.Width, _window.Height);
        var where = new PanelPosition(_window.SelectedIndex, box.Left, box.Top, box.Width, box.Height,
            _window.WindowState == WindowState.Maximized);
        _view?.Send(new(PanelOp.Hide) { Position = where });
        _tray?.NotifyMinimized();
        _retire.Start();
    }

    private void ReleaseHiddenPanel()
    {
        if (_session?.KeepPanel == true) return;
        _retire.Stop();
        if (_exiting || _window == null || _window.IsVisible) return;
        if (_view != null)
        {
            _view.Send(new(PanelOp.Close));
            return;
        }
        _page = _window.SelectedIndex;
        _placement = _window.RestoreBounds;
        _maximized = _window.WindowState == WindowState.Maximized;
        _window.ClosePanel();
        _window = null;
        _desktop!.MainWindow = null;
    }

    private async void ExitApp()
    {
        if (_exiting) return;
        if (_view != null)
        {
            _view.Send(new(PanelOp.Exit));
            return;
        }
        _exiting = true;
        _retirement?.BeginClose();
        _ownership?.BeginClose();
        _retire.Stop();
        if (_panels == null) ReleasePanelImage();
        _tray?.Dispose();
        _tray = null;
        _window?.ClosePanel();
        try { await StopSessionAsync(_session, _panels == null ? null : _panels.StopAsync); }
        finally { Shutdown(); }
    }

    internal static async Task StopSessionAsync(Session? session, Func<Task>? stopPanel)
    {
        // The panel can be finishing a login change. Retire the owner's
        // transports now and keep the machine lease until both have stopped.
        var stopping = session?.DisposeAsync() ?? ValueTask.CompletedTask;
        try { if (stopPanel != null) await stopPanel(); }
        finally { await stopping; }
    }

    private void Shutdown(int code = 0)
    {
        _exitCode = code;
        if (_desktop != null) _desktop.Shutdown(code);
        else _dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
    }

    private void Cleanup()
    {
        ReleasePanelImage();
        _tray?.Dispose();
        _session?.Flush();
        _ownership?.HoldThroughExit();
    }
}
