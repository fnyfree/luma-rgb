using Luma.Core.Hardware;
using Luma.Windows.Hardware;

namespace Luma.Windows.Services;

internal sealed partial class Session
{
    private long _headerStart;
    private CancellationTokenSource? _headerChange;
    private Task _headerWork = Task.CompletedTask;
    internal bool ChangingHeaders { get; private set; }
    internal HeaderPhase HeaderTest { get; private set; }

    internal static bool IsHeader(LightDevice device) =>
        device.Category == DeviceClass.Strip && device.Id.StartsWith("aura-", StringComparison.Ordinal);

    internal static bool IsInactiveBoard(LightDevice device) =>
        device is { Category: DeviceClass.Motherboard, Detail: "MSI" or "ASUS", LedCount: 0, Headers.Length: >= 1 and <= 4 } &&
        device.Headers.All(h => h.Count == 0 && h.Maximum is > 0 and <= 240);

    internal static IEnumerable<LightDevice> ConfigurableBoards(DeviceReport report) =>
        report.Devices.Where(d => d.Headers.Length > 0)
            .Concat(report.Skipped.Select(s => s.Device).Where(IsInactiveBoard));

    internal static IEnumerable<int> EnabledHeaders(DeviceReport report, string[] excluded)
    {
        int direct = 0;
        foreach (var device in report.Devices)
        {
            if (IsHeader(device))
            {
                direct++;
                if (!excluded.Contains(device.Id)) yield return direct;
            }
            if (excluded.Contains(device.Id)) continue;
            foreach (var header in device.Headers)
                if (header.Count > 0 && !excluded.Contains(header.Section)) yield return header.Number;
        }
    }

    internal bool CanTestHeaders => !_disposed && !DesktopPaused && !IsPreviewSession && !_locked && !ChangingHeaders &&
        State.IsLit && State.Reason is not (Reason.Locked or Reason.Idle) && Engine?.Busy != true &&
        Report.State == ConnectionState.Ready &&
        EnabledHeaders(Report, Settings.Excluded).Any();

    internal bool CanConfigureHeaders => !_disposed && !DesktopPaused && !IsPreviewSession && !_locked && !ChangingHeaders &&
        HeaderTest == HeaderPhase.None && Engine?.Busy != true &&
        (Report.State == ConnectionState.Ready || Report.State == ConnectionState.Unavailable &&
            Report.Skipped.Any(s => IsInactiveBoard(s.Device))) &&
        Settings.Output is OutputKind.Auto or OutputKind.OpenRgb;

    // The working-state preset can stay on Static while OpenRGB owns the active
    // stream. Only the service's software layout can be edited in this case.
    // This never grants a second USB handle or changes Aura's live or saved modes.
    internal static bool CanEditSdkLayout(OutputFactory.EnvironmentState state, bool auraSdkInUse) =>
        !state.Signal && !auraSdkInUse && (!state.Lighting || state.IdleGroup ||
            state is { OpenRgb: true, OpenRgbService: true, Aura: AuraPreset.Static });

    internal void ConfigureHeaders(string deviceId, HeaderLength[] lengths)
    {
        var board = ConfigurableBoards(Report).FirstOrDefault(d => d.Id == deviceId);
        if (!CanConfigureHeaders || board == null || Settings.ReserveMsiForSdk == true && board.Detail == "MSI" ||
            !OpenRgbOutput.MatchesHeaders(board, lengths))
        {
            Inform("接口可能已改变或正忙，请稍后重新打开灯口设置。");
            return;
        }
        if (lengths.All(item => item.Before == item.After)) return;
        if (_client != null)
        {
            _client.Send(new(PanelOp.ConfigureHeaders, Text: deviceId) { Lengths = lengths });
            return;
        }
        if (!_started || _output == null) return;
        _headerChange = new(TimeSpan.FromSeconds(15));
        ChangingHeaders = true;
        _headerWork = ChangeLengthsAsync(_output, Settings.SdkPort, deviceId, lengths, _headerChange);
        DevicesChanged?.Invoke();
    }

    private async Task ChangeLengthsAsync(OutputRouter router, int port, string deviceId, HeaderLength[] lengths,
        CancellationTokenSource cancel)
    {
        try
        {
            Record(new(LogArea.Headers, LogState.Start));
            using var hold = await router.PauseAsync("正在设置 ARGB 接口长度…", cancel.Token);
            var state = await Task.Run(OutputFactory.Inspect, cancel.Token);
            if (!CanEditSdkLayout(state, AuraSdkOutput.InUse))
                throw new DeviceBusyException("其他软件可能正在控制主板，已暂停调整灯口长度。");
            await OpenRgbOutput.SetHeaderLengthsAsync(port, deviceId, lengths, cancel.Token, Inventory.BoardProduct());
            Record(new(LogArea.Headers, LogState.Ok));
            if (!_disposed) Inform("已核对灯口设置，正在恢复灯效。");
        }
        catch (Exception e) when (e is IOException or DeviceBusyException or InvalidOperationException
            or OperationCanceledException or System.Net.Sockets.SocketException or InvalidDataException
            or System.ComponentModel.Win32Exception or System.Security.SecurityException or UnauthorizedAccessException)
        {
            Record(LogEvent.Failure(LogArea.Headers, e));
            if (!_disposed) Inform(e is DeviceBusyException ? e.Message :
                "未能确认全部灯口长度，已停止调整。请查看重新连接后的数值。");
        }
        finally
        {
            _headerChange = null;
            ChangingHeaders = false;
            cancel.Dispose();
            if (!_disposed) DevicesChanged?.Invoke();
        }
    }

    internal void TestHeaders(bool start)
    {
        if (_disposed || start && DesktopPaused) return;
        if (_client != null)
        {
            _client.Send(new(PanelOp.HeaderTest, start ? 1 : 0));
            return;
        }
        if (!_started || start == (HeaderTest != HeaderPhase.None)) return;
        if (start)
        {
            UserActivity();
            if (!CanTestHeaders)
            {
                Inform("请先开灯并启用至少一个 ARGB 接口。");
                return;
            }
            _headerStart = Stopwatch.GetTimestamp();
        }
        HeaderTest = start ? HeaderPhase.Colors : HeaderPhase.None;
        Record(new(LogArea.HeaderTest, start ? LogState.Colors : LogState.Closed));
        // Refresh the schedule first so the diagnostic phase carries its own deadline
        // from this very moment, then publish the phase to the outputs.
        UpdateTimers();
        Publish();
        DevicesChanged?.Invoke();
    }

    internal static HeaderPhase TestPhase(TimeSpan elapsed) => elapsed.TotalSeconds switch
    {
        >= 0 and < 30 => HeaderPhase.Colors,
        >= 30 and < 40 => HeaderPhase.Dark,
        _ => HeaderPhase.None
    };

    // Run on the tray heartbeat, even after the panel has gone away. A settings edit,
    // lock, idle transition, schedule transition or transport handover takes priority.
    private bool UpdateHeaderTest(bool cancel)
    {
        if (HeaderTest == HeaderPhase.None || _client != null) return false;
        var next = cancel || !CanTestHeaders ? HeaderPhase.None :
            TestPhase(Stopwatch.GetElapsedTime(_headerStart));
        if (HeaderTest == next) return false;
        HeaderTest = next;
        Record(new(LogArea.HeaderTest, next == HeaderPhase.Dark ? LogState.Dark : LogState.Closed));
        DevicesChanged?.Invoke();
        return true;
    }
}
