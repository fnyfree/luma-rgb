using System.Windows.Threading;
using Luma.Core.Hardware;

namespace Luma.Windows.Services;

internal sealed class Tray : IDisposable
{
    private readonly Session _session;
    private readonly Action _show, _exit;
    private readonly ShellIcon? _icon;
    private TrayMenu? _menu;
    private readonly DispatcherTimer _retry = new(DispatcherPriority.Background);
    private int _attempt;
    private bool _notified, _disposed;
    private string _text = "";
    internal event Action? Unavailable;
    internal bool Registered { get; private set; }
    internal bool Located => _icon?.HasBounds() == true;
    internal int LastError => _icon?.LastError ?? 0;

    internal Tray(Session session, Action show, Action exit, bool visible = true)
    {
        _session = session;
        _show = show;
        _exit = exit;
        if (!visible) return;
        _icon = new ShellIcon();
        _icon.Selected += show;
        _icon.Middle += session.TogglePower;
        _icon.SessionEnding += session.Flush;
        _icon.Menu += OpenMenu;
        _icon.Recreated += () => { _attempt = 0; Schedule(); };
        _retry.Tick += (_, _) => Restore();
        _session.Changed += Update;
        _session.DevicesChanged += Update;
        _text = Tooltip();
        Restore();
    }

    private void OpenMenu(int x, int y) => (_menu ??= new(_session, _show, _exit)).Show(x, y);
    internal void BuildMenu() => (_menu ??= new(_session, _show, _exit)).BuildMenu();

    private string Tooltip()
    {
        var state = _session.State;
        if (_session.Report.State == ConnectionState.Searching) return "Luma RGB";
        var output = _session.Report.State switch
        {
            ConnectionState.Preview => " · 仅预览",
            ConnectionState.Paused => " · 已暂停",
            ConnectionState.Unavailable => " · 未连接",
            _ => ""
        };
        var info = state.IsLit ? $"{state.Scene.Name}  {state.Level}%" : "已熄灯";
        var text = $"Luma RGB  ·  {info}{output}";
        return text.Length <= 127 ? text : text[..126] + "…";
    }

    private void Update()
    {
        var text = Tooltip();
        if (_text == text || _disposed) return;
        _text = text;
        if (Registered && _icon?.Update(text) != true) Restore();
    }

    private void Schedule()
    {
        _retry.Stop();
        if (_disposed) return;
        if (++_attempt > 5)
        {
            _attempt = 0;
            Unavailable?.Invoke();
            return;
        }
        _retry.Interval = TimeSpan.FromMilliseconds(250 * (1 << (_attempt - 1)));
        _retry.Start();
    }

    private void Restore()
    {
        _retry.Stop();
        if (_disposed || _icon == null) return;
        Registered = _icon.Register(_text);
        _session.ReportTray(Registered ? null : LastError == 5
            ? "Windows 拒绝添加托盘图标。关闭时会最小化到任务栏，请检查程序所在目录的权限。"
            : "系统托盘暂不可用。关闭时会最小化到任务栏，仍可从设置完全退出。");
        if (Registered) _attempt = 0;
        else Schedule();
    }

    internal void NotifyMinimized()
    {
        // Revalidate with Explorer even when no settings or colors changed. Hidden overflow
        // icons can lack a rectangle, so a failed bounds query is not evidence of failure.
        Restore();
        if (!Registered || _notified || _disposed) return;
        _notified = _icon?.Balloon() == true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _retry.Stop();
        _session.Changed -= Update;
        _session.DevicesChanged -= Update;
        _icon?.Dispose();
        _menu?.Dispose();
        Registered = false;
    }
}
