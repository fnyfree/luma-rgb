using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Windows.Threading;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;
using Service = Luma.Windows.Hardware.OutputFactory.ServiceState;

namespace Luma.DesktopTests;

internal static class DiagnosticChecks
{
    private const string Secret = @"C:\Users\private\SerialABC\file?key=private@example.test";
    private static readonly LightDevice Board = new(Secret, Secret, "MSI", 0, DeviceClass.Motherboard)
    {
        Headers = Enumerable.Range(1, 4).Select(i => new SdkHeader(i - 1, i, Secret + i, 0, 0, 240)).ToArray(),
        UnconfiguredZones = 4
    };

    private sealed class Fixture : IOutputFactory, ILightOutput
    {
        public string? Conflict(OutputKind kind) => null;
        public string Description => Secret;
        public bool IsAvailable => true;
        public IReadOnlyList<LightDevice> Devices { get; } =
        [
            new(Secret + 1, Secret, Secret, 8, DeviceClass.Memory) { MemoryAddress = 0x72 },
            new(Secret + 2, Secret, Secret, 8, DeviceClass.Memory) { MemoryAddress = 0x73 },
            new(Secret + 3, Secret, Secret, 1, DeviceClass.Graphics) { PciDevice = 0x75501002, UniformColor = true },
            new(Secret + 4, Secret, Secret, 16, DeviceClass.Keyboard)
            {
                Sections = [new("private-section", Secret, 0, 8), new(Secret + 6, Secret, 8, 8)]
            },
            new(Secret + 5, Secret, Secret, 1, DeviceClass.Mouse) { SteelSeriesProduct = 0x1830 }
        ];
        public IReadOnlyList<SkippedLight> Skipped { get; } = [new(Board, Secret, SkipCause.InactiveHeaders)];
        public Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken token) =>
            Task.FromResult<ILightOutput>(this);
        public ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken token) => ValueTask.CompletedTask;
        public void Dispose() { }
    }

    // A real tray session with a simulated five-plus-one output. It cannot touch hardware.
    internal static string Sample(Action<bool, string>? verify = null)
    {
        var folder = Directory.CreateTempSubdirectory("luma-log-");
        var settings = new Preferences
        {
            IdleEnabled = false, Output = OutputKind.OpenRgb, Excluded = [Secret + 2, "private-section"],
            Current = Scene.Default with { Name = "private scene", Brightness = 33, Effect = Effect.Breathe },
            Screen = new() { Face = ScreenFace.Picture, ImageHash = new string('a', 64) }
        };
        var fixture = new Fixture();
        var session = new Session(settings, new SettingsStore(folder.FullName), fixture);
        var loop = new DispatcherFrame();
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        timeout.Tick += (_, _) => loop.Continue = false;
        session.DevicesChanged += () => { if (session.Report.State == ConnectionState.Ready) loop.Continue = false; };
        try
        {
            timeout.Start();
            session.Start();
            Dispatcher.PushFrame(loop);
            if (session.Report.State != ConnectionState.Ready) throw new TimeoutException("No simulated light report");
            if (verify == null)
            {
                // Include actual output timing from the fake session in the exported example.
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (session.Report.Sources.Single().Activity?.Writes < 32 && watch.ElapsedMilliseconds < 3000)
                    Thread.Sleep(25);
            }
            var machine = new Inventory(Secret, [new(Secret, Secret, Secret, 32768, 0x22), new(Secret, Secret, Secret, 32768, 0x22)],
                [new(Secret, 0x75501002, 0x88111EAE)], false)
                .WithUsb([@"\\?\HID#VID_1038&PID_1830&MI_03#SerialABC", @"\\?\HID#VID_0DB0&PID_0076#private"], []);
            var environment = new HardwareSummary.Background(new(false, true, false, false, false)
                { OpenRgbService = true, SoleEnginePid = 12345678, SteelSeries = true, MysticLight = true },
                Service.Absent, false, Service.Running, Service.Running, PackageState.Bundled, PackageState.Bundled);
            string log = DiagnosticSnapshot.WithEnvironment(session.ReadLogAsync().GetAwaiter().GetResult(), machine,
                environment, session.Report);
            verify?.Invoke(log.Contains(OutputFactory.Compact ? "精简离线版" : "完整离线版") &&
                log.Contains("OpenRGB  ·  随附离线包") && log.Contains("PawnIO  ·  随附离线包") &&
                !log.Contains("便携版"), "offline diagnostic uses the component check rather than guessing from the executable");
            verify?.Invoke(log.Contains("部分连接  灯区 5  跳过 1") && log.Contains("主板 #1  ·  跳过") &&
                log.Contains("灯口均未启用") && log.Contains("JARGB 1 = 0 颗") && log.Contains("JAF = 0 颗") &&
                log.Contains("跳过 主板 × 1"), "five-plus-one shows the controller category, disabled ports and remedy");
            verify?.Invoke(log.Contains("内存 #2  ·  已单独关闭") && log.Contains("分区 1 已关闭") &&
                log.Contains("亮度 33%") && log.Contains("自适应采样 41–120 ms") && log.Contains("速度 45%") &&
                log.Contains("统一调色（模式间隔 100 ms）") && log.Contains("已写入") && log.Contains("上次完成于") &&
                log.Contains("OpenRGB 服务  运行中") && log.Contains("PawnIO  运行中"),
                "snapshot distinguishes output, exclusions, sections, effective level and local services");
            verify?.Invoke(!new[] { "private", "Users", "SerialABC", "example.test", "0x72", "0x73", "7550", "8811",
                "12345678", "aaaaaaaaaa", "1038:", "1830", "Rival", "VID_", "PID_", folder.Name }.Any(log.Contains),
                "the actual export omits names, raw skip messages, file and bus paths, addresses, hashes, PCI and process ids");
            if (verify != null)
            {
                verify(log.Contains("赛睿无线接收器") && log.Contains("已接入灯区") &&
                    log.Contains("SteelSeries GG") && log.Contains("MSI Mystic Light") && log.Contains("微星 Mystic Light USB"),
                    "user-selected diagnostic contains receiver presence and known lighting apps without product IDs");
                session.TogglePower();
                var dark = session.LocalLog();
                verify(dark.Contains("亮度 0%") && dark.Contains("总开关已关"), "a software blackout is explicit even with a working controller");
                for (int n = 0; n < 140; n++) session.Record(new(LogArea.Sdk, LogState.Enumerated, Devices: n));
                string latest = session.LocalLog();
                verify(latest.Contains("最近 80 条") && latest.Contains("灯区 139") && latest.Contains("灯口均未启用") &&
                    !latest.Contains("会话  开始"), "evicting early events never loses the active skip diagnosis");
                verify(!folder.EnumerateFiles("*.log").Any(), "viewing a log never creates a file");
            }
            return log;
        }
        finally
        {
            timeout.Stop();
            session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            folder.Delete(true);
        }
    }

    internal static void Run(Action<bool, string> verify)
    {
        Sample(verify);
        var breathing = new LightingState(Scene.Default with { Effect = Effect.Breathe }, 33, Reason.Manual, null);
        LightDevice[] lights = [new("a", "", "", 1) { UniformColor = true }, new("b", "", "", 1)];
        verify(Session.HardwareInterval(breathing, lights, []).TotalMilliseconds == 30 &&
               Session.HardwareInterval(breathing, lights, ["b"]).TotalMilliseconds == 100 &&
               Session.HardwareInterval(breathing, lights, ["a", "b"]) == TimeSpan.Zero &&
               Session.HardwareInterval(breathing with { Level = 0 }, lights, []) == TimeSpan.Zero,
               "full speed for active pixels, mode limit for uniform-only, no animation for all disabled lights");
        LightDevice[] split = [new("a", "", "", 2)
            { Sections = [new("s1", "", 0, 1), new("s2", "", 1, 1)] }];
        verify(Session.HardwareInterval(breathing, split, ["s1", "s2"]) == TimeSpan.Zero &&
            Session.HardwareInterval(breathing, split, ["s2"]) > TimeSpan.Zero,
            "muting all child sections suspends pulses until a single section returns");
        var usb = new Inventory("", [], [], false).WithUsb(
            [@"\\?\hid#vid_1038&pid_1838&mi_00#private", @"\\?\hid#vid_1038&pid_1838&mi_03&col01#SerialABC",
             @"\\?\hid#vid_1038&pid_1838&mi_03&col02#SerialABC", @"\\?\hid#vid_1038&pid_1644&mi_01#SerialABC",
             @"\\?\hid#vid_1038&pid_ABCD#secret", @"\\?\hid#vid_1038&pid_18380&mi_03#private",
             @"\\?\hid#vid_9999&pid_1038#vid_1038&pid_1838&mi_03#private"], [0xABCD]);
        var noMouse = new DeviceReport(ConnectionState.Ready, Secret, [])
        { Sources = [new(OutputKind.OpenRgb, ConnectionState.Ready, Secret, 0, 0, 6)] };
        verify(usb.SteelSeries.Length == 3 && usb.SteelSeries.Single(p => p.Product == 0x1838) is
            { Interface3: true, Receiver: "Aerox 3 Wireless", LampArray: false },
            "receiver collections deduplicate by product and malformed or unrelated paths are ignored");
        var usbLog = DiagnosticSnapshot.WithEnvironment("", usb, null, noMouse);
        verify(!usbLog.Contains("内存 0 条") && !usbLog.Contains("离线版") && !usbLog.Contains("便携版"),
            "a USB-only inventory never invents zero memory or an unverified package type");
        verify(usbLog.Contains("未发现接收器的灯控接口") && usbLog.Contains("OpenRGB 未返回匹配灯区") &&
            usbLog.Contains("可用 Windows 动态照明") && !usbLog.Contains("1038:") && !usbLog.Contains("SerialABC") &&
            !usbLog.Contains("private") && !usbLog.Contains("Apex"),
            "wireless diagnostics isolate missing interface, missing SDK result and Windows alternatives");
        string report = HardwareSummary.Describe(usb, noMouse, OutputKind.Auto);
        verify(report.Contains("1038:1838") && report.Contains("Aerox 3 Wireless") && !report.Contains("SerialABC") &&
            !report.Contains("private"), "only the user-reviewed compatibility report lists receiver model and product");
        var basis = new Preferences();
        verify(PanelHost.Merge(basis with { PreserveMsiBoard = true }, basis, basis with { Power = false })
            is { PreserveMsiBoard: true, Power: false } &&
            PanelHost.Merge(basis, basis, basis with { PreserveMsiBoard = false }).PreserveMsiBoard == false,
            "a stale panel edit cannot silently drop the user's MSI reservation");
        var log = new DiagnosticLog();
        var fault = OutputFault.From(new IOException(Secret, new UnauthorizedAccessException(Secret)), OutputStage.Write, 8);
        var partial = new DeviceReport(ConnectionState.Ready, Secret, [new(Secret, Secret, Secret, 8, DeviceClass.Memory)])
        {
            Sources = [new(OutputKind.OpenRgb, ConnectionState.Ready, Secret, 1, 0, 6),
                new(OutputKind.Colorful, ConnectionState.Unavailable, Secret, Fault: fault)]
        };
        log.Connection(DeviceReport.Searching, partial);
        var recovered = partial with { Sources = [partial.Sources[0], new(OutputKind.Colorful, ConnectionState.Ready, Secret, 1)],
            Devices = [.. partial.Devices, new(Secret, Secret, Secret, 1, DeviceClass.Graphics)] };
        log.Connection(partial, recovered);
        string history = log.Format();
        verify(history.Contains("部分连接") && history.Contains("OpenRGB SDK v6  已写入") &&
            history.Contains("七彩虹 iGame  不可用") && history.Contains("写入  ·  访问被拒绝  0x80070005") &&
            history.Contains("重试间隔 8s") && history.Contains("七彩虹 iGame  已写入") && !history.Contains("private"),
            "a failed transport remains diagnosable after another succeeds and the failed one recovers");
        log.Add(LogEvent.Failure(LogArea.Sdk, new IOException(Secret, new SocketException(10061))));
        verify(log.Format().Contains("连接被拒绝") && log.Format().Contains("代码 10061") && !log.Format().Contains("private"),
            "the SDK probe retains the wrapped socket error without printing its endpoint");
        var snapshot = new StringBuilder();
        foreach (var cause in Enum.GetValues<SkipCause>())
        {
            var skipped = new SkippedLight(Board, Secret, cause, 3);
            DiagnosticSnapshot.AppendDevices(snapshot, partial with { Skipped = [skipped] }, []);
        }
        var content = snapshot.ToString();
        verify(!content.Contains("private") && content.Contains("取消隐藏") && content.Contains("自动保存") &&
            content.Contains("代码 3") && content.Contains("Windows 动态照明") && content.Contains("灯珠数为 0") &&
            content.Contains("未提供可用的跳过原因"), "all skipped controllers use fixed explanations including the unknown fallback");
        var fixture = new Fixture();
        var many = Enumerable.Range(0, 128).Select(i => new SkippedLight(Board, Secret, SkipCause.Rejected, i)).ToArray();
        var events = LogEvent.Probe(6, fixture.Devices, many).ToArray();
        var probe = new DiagnosticLog();
        foreach (var entry in events) probe.Add(entry);
        verify(events.Length < DiagnosticLog.Capacity && probe.Format().Contains("另有 112 个") &&
            probe.Format().Contains("内存 × 2") && probe.Format().Contains("已枚举") && !probe.Format().Contains("已写入"),
            "large read-only scans summarize repeated classes, keep the journal and never claim a write");
        var signal = OutputFactory.Automatic(new(true, false, false, false, false), true, true, true);
        log.Connection(recovered, signal.Idle!);
        verify(log.Format().Contains("SignalRGB 正在运行") && log.Format().Contains("重试间隔 1s"),
            "a planner-level SignalRGB pause survives without a worker");
    }
}
