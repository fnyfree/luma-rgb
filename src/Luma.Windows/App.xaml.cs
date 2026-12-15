using System.Security.Principal;
using System.Windows.Threading;
using Luma.Windows.Hardware;
using Luma.Windows.Services;

namespace Luma.Windows;

public partial class App : Application
{
    private Session? _session;
    private Tray? _tray;
    private MainWindow? _window;
    private PanelHost? _panels;
    private PanelClient? _view;
    private EventWaitHandle? _activation;
    private RegisteredWaitHandle? _registration;
    private bool _exiting;
    private bool _preview;
    private string? _notice;
    private readonly DispatcherTimer _retire = new(DispatcherPriority.ApplicationIdle)
        { Interval = TimeSpan.FromSeconds(2) };
    private int _page;
    private Rect _placement = Rect.Empty;
    private bool _maximized;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length != 0 && e.Args[0] == "--panel")
        {
            if (e.Args.Length == 3 && Guid.TryParseExact(e.Args[1], "N", out var id) &&
                int.TryParse(e.Args[2], out int parent) && parent > 0) _ = Present(id, parent);
            else Shutdown(1);
            return;
        }
        _preview = e.Args.Contains("--preview", StringComparer.OrdinalIgnoreCase);
        var silent = e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
        // Keep a preview isolated from the user's running lighting session.
        using var identity = WindowsIdentity.GetCurrent();
        var channel = _preview ? "Preview" : "Show";
        _activation = new EventWaitHandle(false, EventResetMode.AutoReset,
            $@"Local\LumaRGB-{channel}-{identity.User?.Value}", out var first);
        if (!first)
        {
            if (!silent)
            {
                _activation.Set();
                if (!_preview) ExplainUpgrade();
            }
            Shutdown();
            return;
        }
        _registration = ThreadPool.RegisterWaitForSingleObject(_activation,
            (_, _) => Dispatcher.BeginInvoke(ShowWindow), null, Timeout.Infinite, false);

        var store = _preview ? null : DesktopPackage.OpenSettings();
        var load = store?.Load() ?? new LoadResult(new Preferences
        {
            Output = OutputKind.Preview, CloseToTray = false, IdleEnabled = false
        }, null);
        _notice = load.Notice;
        Theme.TrayOnly = true;
        Theme.Apply(load.Settings.Theme);
        _session = new Session(load.Settings, store);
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
        if (!_preview && Environment.ProcessPath is { } program &&
            Path.GetFileName(program).Equals("Luma.exe", StringComparison.OrdinalIgnoreCase))
            _panels = new PanelHost(_session, _tray!.NotifyMinimized, ExitApp, LocalFallback);
        _retire.Tick += (_, _) => ReleaseHiddenPanel();
        _session.Start(foreground: !silent);
        if (!silent || _preview || _notice != null) DisplayPanel();
    }

    private static void ExplainUpgrade()
    {
        var requested = typeof(App).Assembly.GetName().Version;
        if (requested == null) return;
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
                    if (live.ToString(3) == requested.ToString(3))
                    {
                        if (string.Equals(info.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
                            !Directory.Exists(Path.Combine(AppContext.BaseDirectory, "Components"))) continue;
                        MessageBox.Show("已唤起其他目录中的 Luma RGB。要使用这份离线包，请先在原窗口的「设置」中选择「完全退出」，然后再打开本目录的 Luma.exe。",
                            "Luma RGB · 切换目录", MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }
                    MessageBox.Show($"已唤起正在运行的 Luma RGB {live}。\n\n要使用 {requested.ToString(3)}，请在当前窗口的「设置」中选择「完全退出」，然后重新打开此版本。",
                        "Luma RGB · 版本切换", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                    or ArgumentOutOfRangeException or FileNotFoundException) { }
            }
        }
        finally { foreach (var process in processes) process.Dispose(); }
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
        if (_panels != null)
        {
            _panels.Show(_notice);
            _notice = null;
            return;
        }
        _retire.Stop();
        if (_window == null)
        {
            // The long-lived hardware owner normally never creates the desktop visual tree.
            if (Resources.MergedDictionaries.Count == 0)
            {
                RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
                Resources.MergedDictionaries.Add(new ResourceDictionary
                    { Source = new Uri("pack://application:,,,/Luma;component/Controls/Styles.xaml") });
                Theme.TrayOnly = false;
                Theme.Apply(_session.Settings.Theme);
            }
            _window = new MainWindow(_session) { RequestExit = ExitApp, ShowActivated = !_preview };
            MainWindow = _window;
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

    private void LocalFallback()
    {
        _panels = null;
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
        MainWindow = null;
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
        _retire.Stop();
        _tray?.Dispose();
        _tray = null;
        _window?.ClosePanel();
        try
        {
            if (_panels != null) await _panels.StopAsync();
            if (_session != null) await _session.DisposeAsync();
        }
        finally { Shutdown(); }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        _session?.Flush();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _registration?.Unregister(null);
        _activation?.Dispose();
        _tray?.Dispose();
        _session?.Flush();
        base.OnExit(e);
    }
}
