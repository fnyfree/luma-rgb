using System.Windows.Threading;

namespace Luma.Windows.Services;

internal sealed partial class Session
{
    private readonly ScreenRuntime? _screen;
    internal int ScreenFrames => _screen?.Frames ?? 0;
    internal int ScreenRepeats => _screen?.RepeatedFrames ?? 0;
    internal Core.Hardware.OutputActivity? ScreenTransfers => _screen?.Transfers;
    private ScreenReport? _screenDelivery;
    private bool _watchScreen;
    private int _seek;
    private long _seekVersion, _screenGeneration;
    private CancellationTokenSource? _import;
    public int? ImportProgress { get; private set; }
    public string? ImportIssue { get; private set; }
    public bool ClipPaused { get; private set; }
    public ScreenReport Screen { get; private set; } = ScreenReport.Initial;
    public event Action? ScreenChanged;
    public bool HasScreen => Screen.Found || Settings.Screen.Enabled || IsPreviewSession;

    private void PostScreenReport(ScreenReport report)
    {
        if (_dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _screenDelivery, report) != null) return;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (_disposed || Interlocked.Exchange(ref _screenDelivery, null) is not { } latest) return;
            if (latest.Diagnostic is { } status && Screen.Diagnostic != status) Record(status);
            Screen = latest;
            ScreenChanged?.Invoke();
        });
    }

    private void SendScreen()
    {
        if (!_started || _disposed || _screen == null || _store == null) return;
        _screen.Update(new(Settings.Screen, _store.Folder, !DesktopPaused && Settings.Output != OutputKind.Preview,
            State.IsLit, !DesktopPaused && _watchScreen, ClipPaused, _seek, _seekVersion, _screenGeneration));
    }

    public void WatchScreen(bool on)
    {
        if (_watchScreen == on) return;
        _watchScreen = on;
        if (_client != null) { _client.Send(new(PanelOp.WatchScreen, on ? 1 : 0)); return; }
        SendScreen();
    }

    public void ReconnectScreen()
    {
        if (_client != null) { _client.Send(new(PanelOp.ReconnectScreen)); return; }
        Record(new(LogArea.ScreenReconnect, LogState.Start));
        _screenGeneration++;
        SendScreen();
    }

    public void ToggleClip()
    {
        if (_client != null) { _client.Send(new(PanelOp.ToggleClip)); return; }
        if (Screen.Ended) { ClipPaused = false; SeekClip(0); }
        else { ClipPaused = !ClipPaused; SendScreen(); }
        ScreenChanged?.Invoke();
    }

    public void SeekClip(int milliseconds)
    {
        if (_client != null) { _client.Send(new(PanelOp.Seek, milliseconds)); return; }
        _seek = Math.Max(0, milliseconds);
        _seekVersion++;
        SendScreen();
    }

    internal void RestartClip()
    {
        if (_client != null) { _client.Send(new(PanelOp.RestartClip)); return; }
        ClipPaused = false;
        SeekClip(0);
        ScreenChanged?.Invoke();
    }

    public void CancelScreenImport() => _import?.Cancel();

    public async Task ImportScreenAsync(string path)
    {
        if (IsPreviewSession || _disposed || _import != null) return;
        Flush();
        var folder = DataFolder!;
        using var cancel = _import = new CancellationTokenSource();
        Record(new(LogArea.ScreenImport, LogState.Start));
        ImportProgress = 0;
        ImportIssue = null;
        ScreenChanged?.Invoke();
        try
        {
            var progress = new Progress<int>(value =>
            {
                if (_disposed || _import != cancel) return;
                ImportProgress = value;
                ScreenChanged?.Invoke();
            });
            var media = ScreenClip.IsVideo(path) || ScreenClip.IsGif(path);
            var hash = await Task.Run(() =>
            {
                if (media) return ScreenClip.Import(path, folder, cancel.Token, progress).Hash;
                cancel.Token.ThrowIfCancellationRequested();
                return ScreenRenderer.Import(path, folder, cancel.Token);
            }, cancel.Token);
            if (_disposed) return;
            var options = media
                ? Settings.Screen with { Face = ScreenFace.Motion, ClipHash = hash }
                : Settings.Screen with { Face = ScreenFace.Picture, ImageHash = hash };
            var next = Settings with { Screen = options };
            ClipPaused = false;
            if (next == Settings)
            {
                if (Screen.Found && !Screen.Connected && options.Enabled) ReconnectScreen();
                if (media) RestartClip();
            }
            else Set(next);
            Flush();
            Record(new(LogArea.ScreenImport, LogState.Ok));
            Inform("画面已导入。");
        }
        catch (Exception e)
        {
            Record(LogEvent.Failure(LogArea.ScreenImport, e, cancel.IsCancellationRequested));
            ImportIssue = e switch
            {
                OperationCanceledException => "导入已取消。",
                InvalidDataException => e.Message,
                FileNotFoundException => "找不到所选文件。",
                UnauthorizedAccessException or IOException => "文件读写失败，请检查媒体和配置目录。",
                PlatformNotSupportedException or DllNotFoundException or EntryPointNotFoundException =>
                    "系统媒体组件不可用，可先用图片或 GIF。",
                _ when ScreenClip.IsVideo(path) => "Windows 无法解码此视频，请使用 H.264 编码的 MP4。",
                _ => "无法读取图片或 GIF，请检查文件格式。"
            };
        }
        finally
        {
            _import = null;
            ImportProgress = null;
            if (!_disposed) ScreenChanged?.Invoke();
        }
    }
}
