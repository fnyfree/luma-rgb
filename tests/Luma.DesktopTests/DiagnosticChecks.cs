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

    internal static void UsbPrograms(Action<bool, string> verify)
    {
        var machine = new Inventory("", [], [], false) { LightingUsb = [new(0x1532, 0x0C04)] };
        const string prefix = "已检测到的灯控程序  ";
        static string Programs(string text) => text.Split(Environment.NewLine)
            .Single(line => line.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];
        HardwareSummary.Background Snapshot(UsbOwner flags) => new(
            new(false, false, false, false, false) { OtherUsb = flags },
            Service.Absent, false, Service.Absent, Service.Absent);

        (string Exe, string Label)[] cases =
        [
            ("Razer Synapse.exe", "雷蛇 Synapse / Chroma SDK"), ("NZXT CAM.exe", "NZXT CAM / liquidctl"),
            ("iCUE.exe", "iCUE / liquidctl"), ("AsrLed.exe", "华擎 Polychrome"),
            ("lghub_agent.exe", "罗技 G HUB / LGS / Options+"), ("L-Connect.exe", "联力 L-Connect"),
            ("Wootility.exe", "Wootility"), ("Vial.exe", "VIA / Keychron 工具")
        ];
        var together = new ControllerSnapshot.Matches();
        foreach (var (exe, label) in cases)
        {
            var single = new ControllerSnapshot.Matches();
            single.Add(exe, 123456);
            single.Add(Secret, 654321);
            together.Add(exe, 123456);
            var background = Snapshot(single.Apps.OtherUsb);
            var log = DiagnosticSnapshot.WithEnvironment("", machine, background);
            var summary = HardwareSummary.Describe(machine, DeviceReport.Searching, OutputKind.Auto, background);
            verify(Programs(log) == label && summary.Contains(label + "  ·  正在运行") &&
                !log.Contains("private") && !log.Contains(exe) && !log.Contains("123456") &&
                (single.Apps.OtherUsb != UsbOwner.Chroma || log.Contains("请先退出雷云和 Chroma SDK")),
                $"redacted log and hardware summary agree for {label} alone (reported {Programs(log)})");
        }
        together.Add("liquidctl.exe", 654321);
        together.Add("RzSDKService.exe", 123457);
        var labels = Programs(DiagnosticSnapshot.WithEnvironment("", machine, Snapshot(together.Apps.OtherUsb))).Split('、');
        verify(labels.Length == cases.Length && cases.All(pair => labels.Contains(pair.Label)),
            "overlapping CAM, Kraken, liquidctl and Synapse detections have one label per vendor family");
        verify(Programs(DiagnosticSnapshot.WithEnvironment("", machine, Snapshot(UsbOwner.Kraken))) == "NZXT CAM / liquidctl" &&
            Programs(DiagnosticSnapshot.WithEnvironment("", machine, Snapshot(UsbOwner.None))) == "无" &&
            DiagnosticSnapshot.WithEnvironment("", machine, Snapshot(UsbOwner.None) with { Controllers = null })
                .Contains("灯控程序状态暂不可读"), "Kraken, empty and unreadable snapshots remain distinct");
    }
    private static readonly LightDevice Board = new(Secret, Secret, "MSI", 0, DeviceClass.Motherboard)
    {
        Headers = Enumerable.Range(1, 4).Select(i => new SdkHeader(i - 1, i, Secret + i, 0, 0, 240)).ToArray(),
        UnconfiguredZones = 4
    };

    private static void SavedLayouts(Action<bool, string> verify)
    {
        var home = Directory.CreateTempSubdirectory("luma-migration-");
        try
        {
            string Read() => SavedControllerLayout.Read(home.FullName);
            verify(Read() == "" && home.GetFileSystemInfos().Length == 0 &&
                SavedControllerLayout.Read("relative") == "" &&
                SavedControllerLayout.Read(@"\\example.invalid\profiles") == "",
                "no missing OpenRGB directory is created and remote profiles are never probed");
            string root = home.CreateSubdirectory("OpenRGB").FullName;
            string file = Path.Combine(root, "Configuration.json");
            const string json = """
                { "profile_version":6, "profile_name":"Controller Configuration", "controllers":[
                  {"type":0, "serial":"SerialABC", "location":"private", "name":"private",
                   "zones":[{"name":"private","leds_count":0},{"leds_count":48},{"leds_count":123}]},
                  {"type":1, "display_name":"private", "colors":[12345678], "zones":[{"leds_count":8}]},
                  {"type":2, "zones":[{"leds_count":-2}]},
                  {"type":6, "zones":[{"leds_count":"99"}]},
                  {"type":13, "zones":[{"leds_count":222}]},
                  {"type":32767, "zones":[{"leds_count":16384}]}
                ]}
                """;
            File.WriteAllText(file, json);
            string description = Read();
            verify(File.ReadAllText(file) == json && description.Contains("主板  ·  0 / 48 / 123") &&
                description.Contains("内存  ·  8") && description.Split('\n').Length == 3 &&
                !description.Contains("private") && !description.Contains("SerialABC") &&
                !description.Contains("12345678") && !description.Contains("成功"),
                "existing configuration exposes only ordered public counts, never an identity, value or successful write");
            var invalid = new[] { "null", "{", "[]", json.Replace("Controller Configuration", "private"),
                json.Replace("version\":6", "version\":7"), json.Replace("leds_count", "private") };
            foreach (var bad in invalid)
            {
                File.WriteAllText(file, bad);
                if (Read().Length != 0) throw new Exception("Malformed layout accepted.");
            }
            using (var stream = File.OpenWrite(file)) stream.SetLength(SavedControllerLayout.MaxBytes + 1);
            verify(Read().Length == 0, "malformed, unrelated, oversized and unknown OpenRGB configurations are ignored");
            string preferences = Path.Combine(root, "OpenRGB.json");
            const string config = """
                {"Drivers":{"smbus_sleep_mode":1,"shared_smbus_access":false,"private":"SerialABC"},
                 "Detectors":{"detectors":{"MSI Mystic Light Common":false,"ENE SMBus DRAM":true,
                    "private":false,"ASUS Aura Motherboard":"false","SteelSeries Aerox 5 Wireless":false}},
                 "other":{"token":"private","username":"private","url":"https://example.invalid"}}
                """;
            File.WriteAllText(preferences, config);
            var saved = Read();
            verify(saved.Contains("SMBus 等待方式  1") && saved.Contains("共享 SMBus  关") &&
                saved.Contains("MSI Mystic Light Common、SteelSeries Aerox 5 Wireless") &&
                !new[] { "private", "SerialABC", "example.invalid", "ENE SMBus DRAM", "ASUS Aura Motherboard",
                    "成功", "保存的布局" }.Any(saved.Contains) && config == File.ReadAllText(preferences),
                "opt-in migration reports known disabled detectors and typed bus choices without other settings");
            File.WriteAllText(file, json);
            verify(Read().Contains(saved) && Read().Contains(description), "layout and driver clues coexist independently");
            foreach (var value in new[] { "null", "{", "[]", """{"Drivers":{"smbus_sleep_mode":99}}""",
                """{"Drivers":{"smbus_sleep_mode":"0","shared_smbus_access":"true"},"Detectors":[]}""" })
            {
                File.WriteAllText(preferences, value);
                if (Read() != description) throw new Exception("Untrusted settings changed the known layout.");
            }
            using (var stream = File.OpenWrite(preferences)) stream.SetLength(SavedControllerLayout.MaxBytes + 1);
            verify(Read() == description, "oversize optional settings cannot hide a valid local layout");
        }
        finally { home.Delete(true); }
    }

    private sealed class Fixture : IOutputFactory, ILightOutput
    {
        public string? Conflict(OutputKind kind) => null;
        public string Description => Secret;
        public bool IsAvailable => true;
        public IReadOnlyList<LightDevice> Devices { get; } =
        [
            new(Secret + 1, Secret, Secret, 8, DeviceClass.Memory) { MemoryAddress = 0x72, Command = new() },
            new(Secret + 2, Secret, Secret, 8, DeviceClass.Memory) { MemoryAddress = 0x73, Command = new() },
            new(Secret + 3, Secret, Secret, 1, DeviceClass.Graphics)
                { PciDevice = 0x75501002, UniformColor = true, Command = new() },
            new(Secret + 4, Secret, Secret, 16, DeviceClass.Keyboard)
            {
                Command = new(), Sections = [new("private-section", Secret, 0, 8), new(Secret + 6, Secret, 8, 8)]
            },
            new(Secret + 5, Secret, Secret, 1, DeviceClass.Mouse) { SteelSeriesProduct = 0x1830 }
        ];
        public IReadOnlyList<SkippedLight> Skipped { get; } = [new(Board, Secret, SkipCause.InactiveHeaders)];
        public Task<ILightOutput> ConnectAsync(Preferences settings, CancellationToken token) =>
            Task.FromResult<ILightOutput>(this);
        public ValueTask ApplyAsync(Rgb color, string[] excluded, CancellationToken token)
        {
            Devices[0].Command!.Completed(new(17, 68, 136));
            Devices[1].Command!.Completed(Rgb.Black, CommandKind.VerifiedBuffer);
            Devices[2].Command!.Brightness(63);
            Devices[3].Command!.Completed(new(35, 200, 19), CommandKind.PartialColor);
            return ValueTask.CompletedTask;
        }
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
        var session = new Session(settings, new SettingsStore(folder.FullName), fixture)
            { Desktop = new(true, true, true) };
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
                Service.Absent, false, Service.Running, Service.Running, PackageState.Missing, PackageState.Bundled);
            string log = DiagnosticSnapshot.WithEnvironment(session.ReadLogAsync().GetAwaiter().GetResult(), machine,
                environment, session.Report, settings);
            verify?.Invoke(log.Contains("控制权  ·  本地桌面独占  ·  管理员  ·  已接管普通权限进程"),
                "snapshot reports the tray's actual desktop role and permission without exposing process or user identity");
            verify?.Invoke(log.Contains(OutputFactory.Compact ? "精简离线版" : "完整离线版") &&
                log.Contains("OpenRGB  ·  可选兼容引擎未下载") && log.Contains("PawnIO  ·  随附离线包") &&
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
                verify(log.Contains("最近连接耗时") && log.Contains("首帧写入") && !log.Contains("退出关灯关"),
                    "even a static first output records the connection and first-write latencies separately");
                verify(log.Contains("输出设置") && log.Contains("此前成功输出  暂无记录") &&
                    log.Contains("内存 → OpenRGB SDK") && log.Contains("适配检查") &&
                    log.Contains("DDR5 × 2") && log.Contains("色序 RGB"),
                    "default snapshot includes requirements, actual routes, bus-independent settings and gaps");
                var expanded = AdapterReport.Details(machine, session.Report, settings, session.State);
                string Layout(string board, ushort vendor, ushort product) =>
                    AdapterReport.Details(machine with { Board = board, LightingUsb = [new(vendor, product)] },
                        DeviceReport.Searching, settings, session.State);
                string msi = Layout("MPG B850 EDGE TI WIFI (MS-7E62)", 0x0DB0, 0x0076);
                string shield = Layout("MPG X870E EDGE TI WIFI (MS-7E59)", 0x0DB0, 0x0076);
                string rainbow = Layout(Secret + " (MS-7D75)", 0x1462, 0x7D75);
                string mismatch = Layout(Secret + " (MS-7E62)", 0x0DB0, 0x0076);
                verify(msi.Contains("SDK 候选布局（依次）  JAF / JARGB 1 / JARGB 2 / JARGB 3") && !msi.Contains("IO Shield") &&
                    shield.Contains("IO Shield（固定）") && rainbow.Contains("JRGB2（固定）") &&
                    !rainbow.Contains(Secret) && mismatch.Contains("缺少匹配的主板布局") && !mismatch.Contains(Secret) &&
                    Layout("B460M DS3H AC", 0x048D, 0x5702).Contains("D_LED1") &&
                    !Layout("B460M DS3H AC", 0x048D, 0x5711).Contains("D_LED1"),
                    "candidate headers require matching product IDs and board rules and never echo arbitrary SMBIOS text");
                var values = session.ReadOutputValuesAsync().GetAwaiter().GetResult();
                verify(values.Contains("内存 #2  ·  OpenRGB SDK") && values.Contains("主板 #1  ·  OpenRGB SDK") &&
                    values.Contains("鼠标 #1  ·  OpenRGB SDK") && values.Contains("暂无提交记录") &&
                    !values.Contains(Secret), "expanded and default snapshots agree on source and per-category numbering");
                verify(values.Contains("SMBus 0x72  ·  #114488") && values.Contains("SMBus 0x73  ·  #000000（缓冲区回读一致）") &&
                    values.Contains("亮度 63%") && values.Contains("启用分区 #23C813，关闭分区 #000000") &&
                    values.Contains("已跳过") && expanded.Contains(values) &&
                    !log.Contains("#114488") && !log.Contains("#23C813") && !log.Contains("0x72"),
                    "only the expanded view carries channel values, brightness-only controls and verified reads");
                verify(expanded.Contains("1038:1830") && expanded.Contains("1002:7550") &&
                    expanded.Contains("1EAE:8811") && expanded.Contains("场景色") &&
                    !new[] { "private", "Users", "SerialABC", "example.test", "12345678", "aaaaaaaaaa",
                        "VID_", "PID_", folder.Name }.Any(expanded.Contains),
                    "opt-in parameter details contain public model values but no serials, scene names or paths");
                session.History.Save(folder.FullName);
                var summary = File.ReadAllText(Path.Combine(folder.FullName, OutputHistory.FileName));
                verify(!summary.Contains("private") && !summary.Contains("SerialABC") && !summary.Contains("114488") &&
                    session.LocalLog().Contains("此前成功输出  内存 → OpenRGB SDK"),
                    "previous successful control survives a new read without storing identity or colors");
                File.WriteAllText(Path.Combine(folder.FullName, OutputHistory.FileName),
                    "[{\"Output\":99,\"Group\":0,\"Zones\":2,\"Leds\":4}]");
                verify(session.LocalLog().Contains("此前成功输出  暂无记录"), "invalid route history is ignored");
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
        verify(DiagnosticSnapshot.SensorStatus(new(41, null, null, 0, Secret, true)) ==
            "CPU 温度 有 / 占用 缺  ·  显卡温度 缺 / 占用 有",
            "monitor diagnostics show availability, including real zeros, without vendor text or readings");
        verify(DiagnosticSnapshot.SensorProviders(new MonitorSample(49, 73, 52, 28, Secret, false)
            { Adl = true, CpuDirect = MemoryChipset.Amd }) == "AMD ADL、PawnIO · AMD Tctl" &&
            DiagnosticSnapshot.SensorProviders(new MonitorSample(49, 73, 52, 28, Secret, false)
            { Nvml = true, CpuDirect = MemoryChipset.Intel }) == "NVIDIA NVML、PawnIO · Intel 封装温度" &&
            DiagnosticSnapshot.SensorProviders(default) == "",
            "sensor origins use an allowlist without model names, temperatures, utilization or other raw strings");
        Sample(verify);
        SavedLayouts(verify);
        DirectProfiles(verify);
        var orderTest = new DeviceReport(ConnectionState.Ready, "", [
            new LightDevice("ene-70", Secret, Secret, 8, DeviceClass.Memory)
                { ControllerFirmware = "AUDA0-E6K5-0101", MemoryAddress = 0x70 }
        ])
        {
            Sources = [new(OutputKind.OpenRgb, ConnectionState.Unavailable, Secret, Skipped: 1),
                new(OutputKind.Ene, ConnectionState.Ready, Secret, 1)],
            Skipped = [new(new LightDevice(Secret, Secret, Secret, 8, DeviceClass.Memory), Secret)]
        };
        var ordered = AdapterReport.LightValues(orderTest);
        var standard = new StringBuilder();
        DiagnosticSnapshot.AppendDevices(standard, orderTest, []);
        verify(ordered.Contains("内存 #1  ·  OpenRGB SDK  ·  8 颗  ·  已跳过") &&
            ordered.Contains("内存 #2  ·  ENE 内存直连") && ordered.Contains("颜色缓冲区 0x8100  ·  RBG") &&
            standard.ToString().Contains("内存 #1  ·  跳过") && standard.ToString().Contains("内存 #2  ·  已启用") &&
            !ordered.Contains(Secret) && !standard.ToString().Contains("0x8100"),
            "a skipped SDK DIMM and a native DIMM cannot swap numbers in the opt-in report");
        string screen = AdapterReport.LightValues(DeviceReport.Searching, new(51, 0, 32));
        verify(screen.Contains("PM 51 / SUB 0") && screen.Contains("每帧 301 份") && screen.Contains("每组最多 32 份") &&
            !screen.Contains("灯区参数") && AdapterReport.LightValues(DeviceReport.Searching).Length == 0,
            "current display transfer details can be exported without any RGB devices or source names");
        var evidence = ControlEvidence.Read(name => name switch
        {
            "OpenRGB" => 4, "PawnIO" => 3, "LightingService" => 2, _ => -1
        }, new(true, AuraPreset.Static));
        var none = new Inventory("", [new("private", "private", "private", 16384, 0x22)], [], false);
        var services = new HardwareSummary.Background(new(false, false, false, false, false),
            Service.Absent, false, Service.Stopped, Service.Absent, Evidence: evidence);
        var incomplete = services with { PawnService = Service.Running,
            Evidence = evidence with { Library = PawnLibrary.Different } };
        var driverHint = DiagnosticSnapshot.WithEnvironment("", none, incomplete, settings: new());
        verify(driverHint.Contains("PawnIO 2.2.0 x64  ·  接口库与清单不匹配") &&
            driverHint.Contains("请核对 x64 安装版本") && !driverHint.Contains("管理员身份启动") &&
            !driverHint.Contains("PawnIOLib.dll") && !driverHint.Contains(ComponentStore.Native.Library.Hash),
            "a running driver with a mismatched API points to the local version before suggesting elevation");
        var legacy = DiagnosticSnapshot.WithEnvironment("", none, services, settings: new() { DirectMemory = false });
        verify(legacy.Contains("OpenRGB（已禁用）") && legacy.Contains("PawnIO（手动）") &&
            legacy.Contains("华硕上次保存的灯效  恒亮") && legacy.Contains("同步组已关") &&
            !legacy.Contains("private") && !legacy.Contains("此前成功输出") && evidence.Services.Length == 3,
            "service startup and saved Aura preset are separate from historical completed writes");
        verify(legacy.Contains("直连已关闭") && !legacy.Contains("缺少 PawnIO") &&
            DiagnosticSnapshot.WithEnvironment("", none, services, settings: new() { Output = OutputKind.Auto })
                .Contains("缺少 PawnIO") &&
            DiagnosticSnapshot.WithEnvironment("", none, services, settings: new() { Output = OutputKind.AuraSdk })
                .Contains("检查 Aura SDK") &&
            DiagnosticSnapshot.WithEnvironment("", none, services, settings: new(), packaged: true)
                .Contains("当前版本不提供驱动直连"),
            "advice follows the selected route, including disabled, packaged, SDK and missing-driver cases");
        var compiler = new ControllerSnapshot.Matches();
        var oldNative = new StringBuilder();
        OutputHistory.AppendSettings(oldNative, false,
            ["aura-18F3-0", "aura-18F3-4", "aura-18F3-2", "aura-1872-2", "aerox-1838",
             "ene-77", "ene-73", "ene-73", "fusion-5702"],
            new(ConnectionState.Ready, "", [new LightDevice("aura-18F3-2", Secret, "", 12)]));
        var nativeSummary = oldNative.ToString();
        var shared = new StringBuilder();
        OutputHistory.AppendSettings(shared, false, ["ene-77"], new(ConnectionState.Ready, "",
            [new LightDevice("ene-70", Secret, Secret, 8, DeviceClass.Memory)]));
        OutputHistory.AppendSettings(shared, false, ["ene-70", "ene-73"], new(ConnectionState.Ready, "",
            [new LightDevice("ene-77", Secret, Secret, 8, DeviceClass.Memory)]));
        verify(shared.Length == 0, "effective linked memory exclusions are not misclassified as stale");
        verify(nativeSummary.Contains("ASUS Aura USB × 2") && nativeSummary.Contains("ENE 内存直连 × 2") &&
            nativeSummary.Contains("华硕独立 ARGB（实验） × 1") && nativeSummary.Contains("技嘉 USB（实验） × 1") &&
            nativeSummary.Contains("赛睿鼠标直连（实验） × 1") &&
            !nativeSummary.Contains("18F3") && !nativeSummary.Contains("ene-") && !nativeSummary.Contains(Secret),
            "native route changes reveal counts only, deduplicating and skipping still-connected outputs");
        verify(new[] { "", "ene-74", "ene-71x", "ene- 1", "aura-FFFF-0", "aura-1872-4",
            "aura-19AF-5", "aura-19AF0", "fusion-5711-0", "aerox-1858", "-" + Secret, "sdk-" + Secret }
            .All(id => OutputHistory.ExclusionKind(id) == OutputKind.Auto),
            "ignore invalid or unknown stale zone keys");
        var stale = new StringBuilder();
        var hide = LightDevice.Key("sdk", Secret);
        var linked = LightDevice.Key("zone", Secret);
        OutputHistory.AppendSettings(stale, true, [hide, hide, linked, "sdk-" + Secret, LightDevice.Key("nv", "card")],
            new(ConnectionState.Ready, "", [new LightDevice("any", "board", "", 3)
                { Sections = [new(linked, Secret, 0, 3)] }]));
        string oldSettings = stale.ToString();
        verify(oldSettings.Contains("曾选随 Luma 启动 OpenRGB") && oldSettings.Contains("OpenRGB SDK × 1") &&
            oldSettings.Contains("NVIDIA 灯区 × 1") && !oldSettings.Contains("成功输出") &&
            !oldSettings.Contains("private") && !oldSettings.Contains(hide) && !oldSettings.Contains(linked),
            "unmatched legacy exclusions are grouped without leaking identifiers, duplicate keys or false successes");
        compiler.Add("gcc.exe", 1234);
        verify(!compiler.Apps.Fusion, "a compiler process cannot block the motherboard or memory");
        compiler.Add("GvLedService.exe", 1235);
        verify(compiler.Apps.Fusion, "the actual Fusion service still blocks direct access");
        const string panelPath = @"\\?\HID#VID_0416&PID_5302&MI_00#private";
        var liveScreen = new HidShape(0xFF06, 1, 37, 513, 9);
        HidShape Locked(string path) => new(Error: 32);
        string displayInfo = AdapterReport.WithInterfaces("", AuraHid.LightingMetadata([panelPath],
            _ => throw new InvalidOperationException("exclusive screen was reopened"), default, liveScreen));
        verify(displayInfo.Contains("来自当前水冷屏连接") && displayInfo.Contains("37 / 513 / 9") &&
            !displayInfo.Contains("private") && !displayInfo.Contains("代码 32"),
            "the diagnostic uses the real connected screen descriptor without reopening its exclusive handle");
        verify(AuraHid.LightingMetadata([panelPath], Locked, default, null).Single().Shape.Error == 32 &&
            AuraHid.LightingMetadata([panelPath], Locked, default, liveScreen with { Input = 1 }).Single().Shape.Error == 32 &&
            AuraHid.LightingMetadata([panelPath, panelPath + "2"], Locked, default, liveScreen)
                .All(item => item.Shape.Error == 32 && !item.Shape.FromScreen),
            "a disconnected, mismatched or duplicate screen never masks an actual sharing error");
        int opened = 0;
        var shapes = UsbInterface.Inspect([
            @"\\?\HID#VID_0DB0&PID_0076&MI_00#private",
            @"\\?\HID#VID_0DB0&PID_0076&MI_00#private2",
            @"\\?\HID#VID_1038&PID_1830&MI_03&COL01#SerialABC",
            @"\\?\HID#VID_1038&PID_1830&MI_01#SerialABC",
            @"\\?\HID#VID_0416&PID_5302#&MI_A1#SerialABC",
            @"\\?\HID#VID_DEAD&PID_BEEF&MI_02#unrelated"
        ], path =>
        {
            opened++;
            if (path.Contains("MI_01")) return new(1, 2, 8, 8, 8);
            if (path.Contains("0416")) return new(Error: 5);
            return path.Contains("MI_03") ? new(0xFF01, 1, 65, 65, 0) : new(0xFF00, 1, 64, 64, 761)
            {
                Fields = HidFields.From(761, [(0xB0, 8, 760), (0x50, 8, 289), (0x50, 8, 289),
                    (0x90, 0, 12), (0x91, 8, 761), (0x92, 65535, 65535)])
            };
        }, default);
        string detail = AdapterReport.WithInterfaces("公开", shapes, [new(0x1038, 0xFFFF)]);
        var candidate = shapes.Single(p => p.Model.Vendor == 0x0DB0);
        string ReportFields(UsbModel usb, HidShape shape) =>
            AdapterReport.WithInterfaces("", [new(usb, 0, shape)]);
        verify(detail.Contains("同时有分区灯效和逐灯字段") &&
            !ReportFields(candidate.Model, candidate.Shape with { Fields = null }).Contains("逐灯字段") &&
            !ReportFields(candidate.Model, candidate.Shape with { Usage = 2 }).Contains("逐灯字段") &&
            !ReportFields(new(0x1038, 0x1838), candidate.Shape).Contains("逐灯字段") &&
            ReportFields(new(0x1462, 0x7D75), new HidShape(0xFF00, 1, 0, 0, 185)
                { Fields = HidFields.From(185, [(0x52, 8, 184)]) }).Contains("微星配置字段"),
            "MSI protocol clues are tied to descriptor fields and collection, never inferred from the maximum length");
        verify(detail.Contains("0x50 = 8 × 289  ·  0xB0 = 8 × 760") && !detail.Contains("0x9") &&
            detail.Split("0x50").Length == 2 && HidFields.From(0, [(0, 8, 1)]) == null &&
            HidFields.From(65, Enumerable.Range(0, 200).Select(i => ((byte)i, (ushort)8, (ushort)64)))!
                .Description.Split("0x").Length == 17,
            "only bounded, unique, descriptor-sized HID feature shapes appear in the opt-in report");
        verify(opened == 5 && shapes.Length == 3 && detail.Contains("FF00:0001") &&
            detail.Contains("64 / 64 / 761") && detail.Contains("MI_03") && detail.Contains("代码 5") &&
            !detail.Contains("MI_A1") && !detail.Contains("MI_01") && !detail.Contains("private") &&
            !detail.Contains("SerialABC") && !detail.Contains("unrelated"),
            "opt-in descriptors deduplicate collections, omit serials and skip unrelated VID/PIDs and input usages");
        verify(detail.Contains("相同描述 × 2") && detail.Contains("使用原厂控制或检查 OpenRGB SDK") &&
            detail.Contains("1038:1830") && detail.Contains("1038:FFFF") &&
            detail.Contains("未找到匹配描述") && detail.Split("当前型号未加入直连").Length == 2 &&
            detail.Contains("当前型号未加入直连") && detail.Contains("暂无法核对"),
            "duplicate interfaces, unsupported models and blocked descriptors remain distinct");
        var match = AdapterReport.WithInterfaces("公开", [
            new(new(0x1038, 0x1838), 3, new(0xFFC0, 1, 65, 65)),
            new(new(0x0B05, 0x19AF), 2, new(0xFF72, 0xA1, 65, 65)),
            new(new(0x048D, 0x5711), 0, new(0xFF89, 0xCC, 0, 0, 64)),
            new(new(0x0416, 0x5302), 0, new(0xFF06, 1, 37, 513, 9)) ]);
        verify(match.Split("描述匹配").Length == 5 && match.Contains("MI_03  ·  用途 FFC0:0001") &&
            match.Contains("输入 37  ·  输出 513  ·  特征 9") && !match.Contains("已连接"),
            "HID criteria for Aura, Fusion, Aerox and PM51 are shared with adapters and never assert live control");
        var mismatch = AdapterReport.WithInterfaces("", [
            new(new(0x1038, 0x1838), 2, new(0xFFC0, 1, 65, 65)),
            new(new(0x0B05, 0x19AF), 2, new(0xFF72, 0xA1, 65, 64)),
            new(new(0x048D, 0x5711), 0, new(0xFF89, 0xCC, 0, 0, 65)) ],
            [new(0x0416, 0x5302)]);
        verify(mismatch.Split("未找到匹配描述").Length == 5 && mismatch.Contains("输入 65  ·  输出 65") &&
            !mismatch.Contains("描述匹配"), "a missing collection, wrong interface or wrong length reports the required values");
        const string msi = "MPG B850 EDGE TI WIFI (MS-7E62)";
        string Details(string boardName) => AdapterReport.Details(none with { Board = boardName },
            DeviceReport.Searching, new(), new(Scene.Default, 0, Reason.Manual, null));
        verify(Details(msi).Contains(msi) && !Details("private " + msi).Contains("private") &&
            !Details(msi + "#SerialABC").Contains("SerialABC"), "only exact known board models are included on opt-in");
        var amd = new DisplayAdapter("RX 9070 XT", 0x75501002, 0x88111EAE);
        var pair = none with { Adapters = [amd, new("other", 0x232310DE, 0)] };
        var video = new DeviceReport(ConnectionState.Ready, "",
            [new("other", "", "", 1, DeviceClass.Graphics) { PciDevice = 0x232310DE }]);
        string advice = DiagnosticSnapshot.WithEnvironment("", pair, services, video);
        verify(advice.Contains("ARGB 同步线") && !advice.Contains("NVIDIA") && !advice.Contains("9070"),
            "a second adapter still receives anonymous routing advice when the first one has a usable zone");
        var breathing = new LightingState(Scene.Default with { Effect = Effect.Breathe }, 33, Reason.Manual, null);
        var board = new TransferCadence(board: true);
        var memory = new TransferCadence();
        LightDevice[] mixed = [new("any", "brand X", "", 360) { Cadence = board },
            new("fast", "brand Y", "", 8) { Cadence = memory }];
        for (int i = 0; i < 8; i++)
        {
            board.Measure(TimeSpan.FromMilliseconds(i == 6 ? 500 : 72));
            memory.Measure(TimeSpan.FromMilliseconds(4));
        }
        verify(Session.BreathWindow(breathing, mixed, []) == 78 &&
            Session.HardwareInterval(breathing, mixed, []).TotalMilliseconds == 30 &&
            Session.HardwareInterval(breathing, mixed, ["fast"]).TotalMilliseconds == 78 &&
            Session.BreathWindow(breathing, mixed, ["any"]) == 0,
            "measured controller time isolates slow writers without using an ID or slowing down fast lights");
        for (int i = 0; i < 8; i++) board.Measure(TimeSpan.FromMilliseconds(8));
        verify(Session.BreathWindow(breathing, mixed, []) == 0 &&
            Session.HardwareInterval(breathing, mixed, ["fast"]).TotalMilliseconds == 30,
            "a faster controller with the same LED count recovers its unrestricted cadence");
        var varied = new TransferCadence(board: true);
        var smooth = new TransferCadence(board: true);
        var other = new TransferCadence();
        foreach (int duration in new[] { 84, 72, 78, 500, 76, 84, 74, 86 })
        {
            varied.Measure(TimeSpan.FromMilliseconds(duration));
            other.Measure(TimeSpan.FromMilliseconds(duration));
            smooth.Measure(TimeSpan.FromMilliseconds(84));
        }
        verify(varied.PeriodMs == 86 && smooth.PeriodMs == 91 && other.PeriodMs == 91,
            "board scheduling keeps margin over the upper quartile without double counting mixed delays");
        for (int i = 0; i < 8; i++) varied.Measure(TimeSpan.FromMilliseconds(i == 3 ? 500 : 84));
        verify(varied.PeriodMs == 86,
            "the hysteresis keeps one small update from oscillating the board cadence");
        LightDevice[] lights = [new("a", "", "", 1) { UniformColor = true }, new("b", "", "", 1)];
        var directPace = new TransferCadence();
        var via = lights[0] with { DirectUsb = new(0x3434, 0x0310) { ViaVersion = 12 }, Cadence = directPace };
        verify(Session.HardwareInterval(breathing, [via], []).TotalMilliseconds == 30,
            "a uniform native keyboard is not limited to the SDK mode interval");
        for (int i = 0; i < 8; i++) directPace.Measure(TimeSpan.FromMilliseconds(72));
        verify(Session.HardwareInterval(breathing, [via], []).TotalMilliseconds == 78 &&
            Session.HardwareInterval(breathing, [via, lights[1]], []).TotalMilliseconds == 30,
            "a slow native keyboard follows measured transfer cost without slowing another controller");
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
    private static void DirectProfiles(Action<bool, string> verify)
    {
        (OutputKind kind, UsbLightProfile profile, int leds, string detail)[] cases =
        [
            (OutputKind.Mystic, new(0x0DB0, 0x0076, 2), 120, "JARGB 3 · RGB"),
            (OutputKind.Nzxt, new(0x1E71, 0x2001, 4), 20, "通道位 0x08 · GRB"),
            (OutputKind.Kraken, new(0x1E71, 0x2014, 2), 8, "通道位 0x02 · GRB"),
            (OutputKind.Polychrome, new(0x26CE, 0x01A2, 3), 25, "灯区 3 · GRB"),
            (OutputKind.Polychrome, new(0x26CE, 0x01A6, 5) { SwapRedGreen = true }, 12, "灯区 5 · RGB"),
            (OutputKind.Corsair, new(0x1B1C, 0x0C0B, 2), 101, "每色 3 包"),
            (OutputKind.UniHub, new(0x0CF2, 0xA105, 3), 64, "4 把风扇 · 0xE0 · RBG"),
            (OutputKind.Chroma, new(0x1532, 0x0241, 5), 1, "MI_02 · 事务 0x1F"),
            (OutputKind.Logitech, new(0x046D, 0xC08B) { HidPlus = new(0x71, 5), StaticIndex = 3 }, 1, "常亮索引 3"),
            (OutputKind.Wooting, new(0x31E3, 0x1401), 1, "RGB565 0xF800"),
            (OutputKind.Keychron, new(0x3434, 0x0310) { ViaVersion = 12 }, 1, "HSV 0/255/255")
        ];
        foreach (var (kind, profile, leds, detail) in cases)
        {
            var lamp = new LightDevice(Secret, Secret, Secret, leds, DeviceClass.Peripheral)
                { DirectUsb = profile, UniformColor = leds == 1, Command = new() };
            lamp.Command.Completed(new(255, 0, 0));
            var report = new DeviceReport(ConnectionState.Ready, Secret, [lamp])
                { Sources = [new(kind, ConnectionState.Ready, Secret, 1)] };
            string parameters = AdapterReport.LightValues(report);
            var plain = new StringBuilder();
            DiagnosticSnapshot.AppendDevices(plain, report, []);
            if (!parameters.Contains(detail) || !parameters.Contains("#FF0000") ||
                parameters.Contains(Secret) || plain.ToString().Contains(Secret) ||
                plain.ToString().Contains(detail) || plain.ToString().Contains("#FF0000") ||
                plain.ToString().Contains("模式间隔")) throw new Exception($"Bad opt-in profile for {kind}: {parameters}");
        }
        var invalid = new StringBuilder();
        AdapterReport.AppendUsb(invalid, new(0xFFFF, 0xFFFF, 240), null, 0, null);
        AdapterReport.AppendUsb(invalid, new(0x1E71, 0x2001, 5), OutputKind.Nzxt, 1, null);
        AdapterReport.AppendUsb(invalid, new(0x1E71, 0x2001, 1), OutputKind.Chroma, 1, null);
        AdapterReport.AppendUsb(invalid, new(0x3434, 0x0310) { ViaVersion = 239 }, OutputKind.Keychron, 1, null);
        verify(invalid.Length == 0, "expanded USB diagnostics validate model, transport and layout without paths, names or raw replies");
    }
}
