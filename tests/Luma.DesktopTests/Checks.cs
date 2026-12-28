using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows;
using Luma.Windows.Controls;
using Luma.Windows.Hardware;
using Luma.Windows.Pages;
using Luma.Windows.Services;
using ServiceState = Luma.Windows.Hardware.OutputFactory.ServiceState;

namespace Luma.DesktopTests;

internal static class Checks
{
    private static int _passed;
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS  " + message);
        _passed++;
    }

    private static void CheckActivity()
    {
        static Session Start(bool foreground, bool power = true)
        {
            var model = new Session(new Preferences { Output = OutputKind.Preview, Power = power },
                idle: () => TimeSpan.FromMinutes(30));
            model.Start(foreground);
            return model;
        }
        var tray = Start(false);
        Require(tray.State is { Level: 0, Reason: Reason.Idle }, "silent startup respects inactivity");
        tray.UserActivity();
        Require(tray.State.Level == Scene.Default.Brightness, "opening the tray panel restores idle lighting");
        tray.DisposeAsync().AsTask().GetAwaiter().GetResult();
        var opened = Start(true);
        Require(opened.State.Level == Scene.Default.Brightness, "foreground launch counts as activity");
        opened.DisposeAsync().AsTask().GetAwaiter().GetResult();
        var off = Start(true, false);
        off.UserActivity();
        off.Refresh();
        Require(!off.State.IsLit && !off.Settings.Power, "reconnect and activation preserve manual blackout");
        off.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static void CheckSelection()
    {
        var clean = new OutputFactory.EnvironmentState(false, false, false, false, false);
        var ram = new MemoryModule("Vendor A", "Model A", "A2", 32768, 0x22);
        var other = ram with { Part = "other" };
        var automatic = new Preferences { Output = OutputKind.Auto };
        var boardOnly = new DeviceReport(ConnectionState.Ready, "", [])
            { Sources = [new(OutputKind.Aura, ConnectionState.Ready, "")] };
        Require(DevicesPage.OfferMemoryRestart(automatic, boardOnly, true) &&
            DevicesPage.OfferMemoryRestart(automatic, new(ConnectionState.Unavailable, "", []), true) &&
            !DevicesPage.OfferMemoryRestart(automatic, boardOnly, false) &&
            !DevicesPage.OfferMemoryRestart(automatic with { DirectMemory = false }, boardOnly, true),
            "automatic mode offers elevation for skipped memory with a verified driver and no opt-out");
        Require(!DevicesPage.OfferMemoryRestart(automatic, boardOnly with { State = ConnectionState.Paused }, true) &&
            !DevicesPage.OfferMemoryRestart(automatic, boardOnly with { Devices = [new("ram", "", "", 8, DeviceClass.Memory)] }, true) &&
            !DevicesPage.OfferMemoryRestart(automatic, boardOnly with { Sources = [new(OutputKind.AuraSdk, ConnectionState.Ready, "")] }, true) &&
            !DevicesPage.OfferMemoryRestart(automatic, boardOnly with { Sources = [new(OutputKind.OpenRgb, ConnectionState.Ready, "")] }, true),
            "no redundant memory prompts while paused, connected or managed by another controller");
        Require(OutputFactory.UseMemory([ram, ram], null) && !OutputFactory.UseMemory([ram], false) &&
            OutputFactory.UseMemory([ram, other], null) && !OutputFactory.UseMemory([], true) &&
            OutputFactory.UseMemory([other with { Part = "", MemoryType = 0x1A }], null) &&
            OutputFactory.UseMemory([other], true) && !OutputFactory.UseMemory([ram with { MemoryType = 0x18 }], true),
            "DDR4/5 controller discovery works across brands and honors explicit opt-out");
        Require(OutputFactory.Automatic(clean, true, true, false, memory: true).Kinds.SequenceEqual(
            new[] { OutputKind.Aura, OutputKind.Colorful, OutputKind.Ene }) &&
            !OutputFactory.Automatic(clean with { Lighting = true }, true, true, false, memory: true).Kinds.Contains(OutputKind.Ene) &&
            !OutputFactory.Automatic(clean with { OpenRgb = true }, true, true, false, ramOnly: true, memory: true)
                .Kinds.Contains(OutputKind.Ene), "one owner for DRAM, split native USB and GPU");
        Require(!OutputFactory.MemoryConflict(clean, false) && OutputFactory.MemoryConflict(clean, true) &&
            OutputFactory.MemoryConflict(clean with { OpenRgb = true }, false) &&
            OutputFactory.MemoryConflict(clean with { Signal = true }, false) &&
            OutputFactory.MemoryConflict(clean with { MysticLight = true }, false) &&
            OutputFactory.MemoryConflict(clean with { Lighting = true }, false) &&
            !OutputFactory.MemoryConflict(clean with { Lighting = true, IdleGroup = true }, false),
            "don't open a second memory writer");
        var app = typeof(Luma.Windows.App).Assembly;
        var imports = app.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();
        Require(imports?.Paths == DllImportSearchPath.System32 && app.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(m => m.IsDefined(typeof(DllImportAttribute)))
            .All(m => (m.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>() ?? imports).Paths ==
                DllImportSearchPath.System32), "named native imports use the system directory for portable and elevated launches");
        Require(PawnBus.Module(MemoryChipset.Amd).Length == 42404 && PawnBus.Module(MemoryChipset.Intel).Length == 55540 &&
            PawnBus.IsController(MemoryChipset.Amd, 0x3458494950, 0x790B1022) &&
            !PawnBus.IsController(MemoryChipset.Amd, 0x3458494950, 0x790C1022) &&
            PawnBus.IsController(MemoryChipset.Intel, 0x31303869, 0x7A238086) &&
            !PawnBus.IsController(MemoryChipset.Intel, 0x3458494950, 0x7A238086) &&
            !PawnBus.IsController(MemoryChipset.Unknown, 0x3458494950, 0x790B1022),
            "embedded SMBus module digests and controller identity checks");
        var legacy = new Preferences { StartHardwareEngine = true, Power = false }.Validate();
        var merged = PanelHost.Merge(legacy, legacy with { Power = true },
            legacy with { Power = true, DirectMemory = true });
        Require(!legacy.StartHardwareEngine && merged.DirectMemory == true && !merged.Power &&
            !DevicesPage.OutputOptions(packaged: true).Contains(OutputKind.Ene),
            "legacy engine autostart stays off, panel merge preserves blackout and Store has no direct RAM option");
        OutputPlan Select(OutputFactory.EnvironmentState state) => OutputFactory.Automatic(state, true, true, true);
        Require(Select(clean).Kinds.SequenceEqual(new[] { OutputKind.Aura, OutputKind.Colorful, OutputKind.Windows }),
            "auto combines USB, Colorful and Windows");
        var service = clean with { Lighting = true };
        Require(Select(service).Kinds.SequenceEqual(new[] { OutputKind.AuraSdk, OutputKind.Colorful }),
            "active Aura Sync and USB never compete");
        Require(Select(service with { IdleGroup = true }).Kinds.Contains(OutputKind.Aura),
            "a disabled Aura Sync group permits direct control");
        var open = service with { OpenRgb = true };
        Require(Select(open).Kinds.SequenceEqual(new[] { OutputKind.OpenRgb }), "running OpenRGB owns its hardware");
        Require(OutputFactory.ExclusiveSdk(OutputKind.Auto, false, true, false, 0) &&
            OutputFactory.ExclusiveSdk(OutputKind.OpenRgb, false, true, true, 1234) &&
            !OutputFactory.ExclusiveSdk(OutputKind.Auto, true, true, false, 0) &&
            !OutputFactory.ExclusiveSdk(OutputKind.Auto, false, false, false, 0) &&
            !OutputFactory.ExclusiveSdk(OutputKind.Auto, false, true, true, 0) &&
            !OutputFactory.ExclusiveSdk(OutputKind.Auto, false, true, false, 1234) &&
            !OutputFactory.ExclusiveSdk(OutputKind.Aura, false, true, false, 0),
            "only a live exclusive SDK can skip unrelated vendor service queries");
        var owned = open with { SoleEnginePid = 1234, IdleGroup = true };
        Require(OutputFactory.CanRetainAura(owned, 1234, true) &&
            !OutputFactory.CanRetainAura(owned, 1234, false) && !OutputFactory.CanRetainAura(owned, 4321, true) &&
            !OutputFactory.CanRetainAura(owned with { IdleGroup = false }, 1234, true) &&
            !OutputFactory.CanRetainAura(owned with { Signal = true }, 1234, true) &&
            !OutputFactory.CanRetainAura(owned with { SoleEnginePid = 0 }, 1234, true) &&
            !OutputFactory.CanRetainAura(owned with { SoleEnginePid = 0 }, 0, true),
            "direct Aura requires exactly the owned companion, a clean inventory and no competing owner");
        Require(OutputFactory.Automatic(owned, true, true, true, true, keepBoard: true).Kinds
                .SequenceEqual(new[] { OutputKind.OpenRgb, OutputKind.Aura }),
            "retaining direct USB never duplicates the GPU, COM or LampArray");
        var categories = Enum.GetValues<DeviceClass>();
        LightSection[] sections = [new("zone-1", "One", 0, 2), new("zone-2", "Two", 2, 2)];
        Require(DevicesPage.MergeSections(["dimmer", "board", "zone-1"], sections, ["zone-2", "unrelated"])!
            .SequenceEqual(new[] { "dimmer", "board", "zone-2" }) &&
            DevicesPage.MergeSections(Enumerable.Range(0, 512).Select(i => $"saved-{i}").ToArray(), sections,
                ["zone-1"]) == null, "zone controls preserve other devices and enforce the saved setting limit");
        Require(categories.Select(HardwareSummary.Category).Distinct().Count() == categories.Length,
            "all known device categories have distinct localized report names");
        foreach (var category in categories)
        {
            var glyph = new Glyph { Kind = DevicesPage.DeviceIcon(category), Foreground = Brushes.Black };
            glyph.Measure(new Size(24, 24));
            glyph.Arrange(new Rect(0, 0, 24, 24));
            if (Program.Png(glyph, 24, 24).Length < 110) throw new InvalidOperationException($"Empty icon: {category}");
        }
        Require(true, "all device glyphs render at toolbar size");
        Require(OutputFactory.Automatic(open, true, true, true, ramOnly: true).Kinds.SequenceEqual(
            new[] { OutputKind.OpenRgb, OutputKind.Colorful }), "RAM sharing never activates Aura SDK or LampArray");
        Require(OutputFactory.Automatic(open with { IdleGroup = true }, true, true, true, true, true).Kinds.SequenceEqual(
            new[] { OutputKind.OpenRgb, OutputKind.Aura, OutputKind.Colorful, OutputKind.Nvidia }),
            "RAM-only SDK can coexist with idle USB and graphics interfaces");
        Require(OutputFactory.Automatic(open with { Signal = true }, true, true, true, ramOnly: true).Kinds.Length == 0,
            "SignalRGB also suspends shared memory mode");
        Require(LampOutput.Claimed(@"HID#VID_0b05&pid_19af&MI_00", UsbOwner.Aura) &&
            LampOutput.Claimed("VID_0B05&PID_19AF", UsbOwner.Aura) &&
            !LampOutput.Claimed("VID_0B05&PID_19AF", UsbOwner.None) &&
            !LampOutput.Claimed("VID_0B05&PID_0000", UsbOwner.Aura) &&
            !LampOutput.Claimed("VID_0B05&PID_19", UsbOwner.Aura),
            "LampArray excludes only matching Aura USB interfaces");
        Require(!LampOutput.Claimed(@"\\?\HID#VID_1234&PID_5678#VID_0B05&PID_19AF&MI_00", UsbOwner.Aura) &&
            !LampOutput.Claimed(@"\\?\HID#VID_048D&PID_57112#extra", UsbOwner.Fusion) &&
            !LampOutput.Claimed(@"HID#VID_1038&PID_1838#fixture", UsbOwner.Fusion | UsbOwner.Aura) &&
            LampOutput.Claimed(@"HID#VID_1038&PID_1838#fixture", UsbOwner.Steel) &&
            UsbModel.Parse(@"HID#VID_1038&PID_1838#fixture") == null,
            "LampArray ignores serial lookalikes, short ownership IDs never authorize a direct connection");
        Require(LampNative.ColorWord(new Rgb(0x12, 0x34, 0x56)) == 0x563412ff &&
            LampOutput.Category(1) == DeviceClass.Keyboard && LampOutput.Category(2) == DeviceClass.Mouse &&
            LampOutput.Category(7) == DeviceClass.Case && LampOutput.Category(255) == DeviceClass.Peripheral,
            "LampArray categories and Windows.UI.Color byte order");
        var signal = Select(open with { Signal = true });
        Require(signal.Kinds.Length == 0 && signal.Idle?.State == ConnectionState.Paused,
            "SignalRGB takes priority over all hardware transport modes");
        Require(AuraSdkOutput.Category(0x70000) == DeviceClass.Memory &&
            AuraSdkOutput.Category(0x20000) == DeviceClass.Graphics &&
            AuraSdkOutput.Bgr(new(1, 2, 3)) == 0x030201, "Aura SDK maps DRAM, GPU and BGR values");
        var sample = new Inventory(@"C:\Users\private", [new("Test", "T1", "private-slot", 32768, 0x22)],
            [new("Example", 0x2C0210DE, 0x15017377)], true);
        var anonymous = HardwareSummary.Describe(sample, new DeviceReport(ConnectionState.Ready, "private-path",
            [new("private-hash", "private-serial", "private-detail", 1, DeviceClass.Graphics)])
        {
            Sources = [new(OutputKind.Colorful, ConnectionState.Ready, "private-error")]
        }, OutputKind.Auto);
        Require(!anonymous.Contains("private") && anonymous.Contains("7377:1501") && anonymous.Contains("DDR5"),
            "compatibility report excludes serials, SDK labels, paths, instance IDs and error details");
        var inventory = sample with { Memory =
        [
            new("Gloway", "Model1", "private-1", 32768, 0x22),
            new("Gloway", "Model1", "private-2", 32768, 0x22)
        ] };
        var first = new LightDevice("sdk-private-1", "ENE DRAM", "ENE", 8, DeviceClass.Memory) { MemoryAddress = 0x71 };
        var second = first with { Id = "sdk-private-2", MemoryAddress = 0x73 };
        var mainboard = new LightDevice("sdk-private-3", "private-board", "", 243, DeviceClass.Motherboard)
        {
            Headers = [new(1, 1, "zone-a", 3, 120, 240), new(2, 2, "zone-b", 123, 0, 240),
                new(3, 3, "zone-c", 123, 120, 240)]
        };
        var live = new DeviceReport(ConnectionState.Ready, "OpenRGB", [first, second, mainboard]);
        Require(HardwareSummary.DisplayName(first, inventory, live) == "光威 DDR5  ·  0x71" &&
            HardwareSummary.DisplayName(second, inventory, live) == "光威 DDR5  ·  0x73" &&
            HardwareSummary.DisplayName(first, sample, live) == "ENE DRAM  ·  0x71" &&
            HardwareSummary.DisplayName(second with { Name = "我的内存" }, inventory, live).StartsWith("我的内存"),
            "ENE labels distinguish controllers without guessing physical slots or overriding custom names");
        var differentKit = inventory with { Memory = inventory.Memory.Select(m => m with
            { Manufacturer = "Kingston", Part = "kit", MemoryType = 0x1A }).ToArray() };
        var mixedKit = inventory with { Memory = [inventory.Memory[0], differentKit.Memory[1]] };
        Require(HardwareSummary.DisplayName(first, differentKit, live) == "Kingston DDR4  ·  0x71" &&
            HardwareSummary.DisplayName(second, mixedKit, live) == "ENE DRAM  ·  0x73" &&
            HardwareSummary.DisplayName(first, inventory, live with { Devices = [first, first] }) == "ENE DRAM  ·  0x71",
            "retail labels work across vendors and never infer a DIMM mapping for mixed or duplicate reports");
        Require(Session.EnabledHeaders(live, []).SequenceEqual([1, 3]) &&
            Session.EnabledHeaders(live, ["zone-a"]).SequenceEqual([3]) &&
            !Session.EnabledHeaders(live, [mainboard.Id]).Any(),
            "fan legend preserves connector numbers and respects device, zone and zero-length exclusions");
        var headerReport = HardwareSummary.Describe(null, live, OutputKind.Auto);
        Require(headerReport.Contains("1 号 120、2 号 0、3 号 120") && !headerReport.Contains("private") &&
            !headerReport.Contains("0x71") && !headerReport.Contains("直连输出"),
            "SDK diagnostics list configured lengths without leaking addresses or claiming direct USB");
        var msi = mainboard with
        {
            Detail = "MSI", LedCount = 96, UnconfiguredZones = 2,
            Headers = [new(0, 4, "private-d", 0, 60, 240), new(1, 1, "private-a", 60, 36, 240),
                new(2, 2, "private-b", 96, 0, 240), new(3, 3, "private-c", 96, 0, 240)]
        };
        var msiReport = HardwareSummary.Describe(null, new(ConnectionState.Ready, "", [msi]), OutputKind.Auto);
        Require(msiReport.Contains("微星 ARGB  ·  灯珠数  ·  JAF 60、JARGB 1 36、JARGB 2 0、JARGB 3 0") &&
            !msiReport.Contains("华硕") && !msiReport.Contains("private"), "MSI header labels and lengths are anonymous");
        var inactive = msi with { LedCount = 0, Headers = msi.Headers.Select(h => h with { First = 0, Count = 0 }).ToArray() };
        var skipped = HardwareSummary.Describe(null, new(ConnectionState.Unavailable, "", [])
        {
            Skipped = [new(inactive, "private-reason")]
        }, OutputKind.Auto);
        Require(skipped.Contains("0 个已连接灯区") && skipped.Contains("JARGB 1 0") &&
            skipped.Contains("JAF 0") && !skipped.Contains("private") && !skipped.Contains("华硕"),
            "MSI boards without active outputs still expose connector states without private skip reasons");
        var summary = HardwareSummary.Describe(null, new(ConnectionState.Ready, "busy",
            [new("aura-19AF-1", "sample", "", 120, DeviceClass.Strip),
            new LightDevice("sdk-private", "private-name", "", 4)
                { Sections = [new("s-1", "private-section", 0, 2), new("s-2", "", 2, 2)] }]), OutputKind.Auto,
            new(owned with { SoleEnginePid = 76543 }, ServiceState.Running, false,
                ServiceState.Absent, ServiceState.Absent), true);
        Require(summary.Contains("仅后台服务运行中") && summary.Contains("同步组已关闭") &&
            summary.Contains("Luma 扩展引擎") && summary.Contains("1 路直连输出") && summary.Contains("2 个独立分区") &&
            !summary.Contains("目视确认") && !summary.Contains("不代表") &&
            !summary.Contains("76543") && !summary.Contains("private"),
            "on-demand report distinguishes services, ownership and interfaces without exposing PIDs or zone names");
        var missing = new HardwareSummary.Background(clean, ServiceState.Absent, true,
            ServiceState.Absent, ServiceState.Absent, PackageState.Missing, PackageState.Missing);
        string Extensions(HardwareSummary.Background snapshot) => HardwareSummary.Describe(sample,
            new(ConnectionState.Unavailable, @"C:\Users\private\error.log", []), OutputKind.Auto, snapshot);
        var plain = OutputFactory.Compact ? "精简版" : "便携版";
        var absent = Extensions(missing);
        Require(absent.Contains(plain) && absent.Contains("OpenRGB  ·  系统服务未安装  ·  可选兼容引擎未下载") &&
            absent.Contains("PawnIO  ·  驱动服务未安装  ·  未找到安装包") && absent.Contains("TRCC") &&
            !absent.Contains("private"), "fresh installations report missing packages separately from absent services");
        var cached = Extensions(missing with
        {
            Controllers = open with { OpenRgbService = true, SoleEnginePid = 76543 },
            OpenRgbService = ServiceState.Running, PawnService = ServiceState.Stopped,
            Engine = PackageState.Downloaded, Driver = PackageState.Damaged
        });
        Require(cached.Contains(plain) && cached.Contains("OpenRGB  ·  系统服务运行中  ·  本机缓存") &&
            cached.Contains("PawnIO  ·  驱动服务已安装，未运行  ·  安装包损坏或不可读") &&
            cached.Split("OpenRGB").Length == 2 && !cached.Contains("76543") && !cached.Contains("private"),
            "a cached installer, damaged driver and installed services are distinct in one anonymous row each");
        var bundled = missing with { Engine = PackageState.Bundled, Driver = PackageState.Bundled };
        var offline = Extensions(bundled);
        Require(offline.Contains(OutputFactory.Compact ? "精简离线版" : "完整离线版") &&
            offline.Split("随附离线包").Length == 3 && !offline.Contains("private") &&
            Extensions(bundled with { Driver = PackageState.Downloaded }).Contains(plain),
            "only two verified bundled installers identify an offline edition");
        static AuraProfile ReadProfile(string value)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(value);
            return AuraProfile.Inspect(bytes, bytes.Length);
        }
        static bool Idle(string value) => ReadProfile(value).GroupDisabled;
        const string profile = "<root><header>ASUS_AURA</header><device key='Group'><isenabled>0</isenabled></device></root>";
        Require(Idle(profile) && !Idle(profile.Replace(">0<", ">1<")) && !Idle(profile.Replace("Group", "Unknown"))
            && !Idle("<root/>"), "only a known disabled ASUS group is considered inactive");
        var xml = System.Text.Encoding.UTF8.GetBytes(profile);
        Require(AuraProfile.Inspect(xml, xml.Length).GroupDisabled && AuraProfile.Inspect(xml, xml.Length).GroupDisabled,
            "repeat reads of an unchanged Aura profile");
        xml[Array.IndexOf(xml, (byte)'0')] = (byte)'1';
        Require(!AuraProfile.Inspect(xml, xml.Length).GroupDisabled, "same-size Aura profile edits invalidate cached handover");
        xml[Array.IndexOf(xml, (byte)'1')] = (byte)'0';
        Require(AuraProfile.Inspect(xml, xml.Length).GroupDisabled, "Aura profile can return to the idle group");
        const string dark = """
            <root><header>ASUS_AURA</header><version>1.2</version>
              <ingroupdevice key="Mainboard_Master">0</ingroupdevice>
              <ingroupdevice key="AddressableStrip">8</ingroupdevice>
              <device key="Group">
                <isenabled>0</isenabled>
                <scene key="Non-S0"><state>Non-S0</state><mode key="100"/></scene>
                <scene key="S0"><state>S0</state><mode key="1"><led><color>0</color></led></mode></scene>
              </device>
            </root>
            """;
        string steady = dark.Replace("enabled>0", "enabled>1").Replace("key=\"1\"", "key=\"100\"");
        Require(ReadProfile(dark) == new AuraProfile(true, AuraPreset.Dark) &&
            ReadProfile(steady) == new AuraProfile(false, AuraPreset.Static),
            "working-state dark and static are distinct even when both have zero color fields");
        Require(ReadProfile(profile).Preset == AuraPreset.Unknown &&
            ReadProfile(dark.Replace("S0", "Sleep")).Preset == AuraPreset.Unknown &&
            ReadProfile(dark.Replace("1.2", "1.3")).Preset == AuraPreset.Unknown &&
            ReadProfile(dark.Replace("AddressableStrip", "Extra")).Preset == AuraPreset.Unknown &&
            ReadProfile(steady.Replace("enabled>1", "enabled>0")).Preset == AuraPreset.Unknown,
            "a disabled group, shutdown effect or unknown profile alone cannot diagnose dark fans");
        Require(ReadProfile(dark.Replace("</mode>", "</mode><mode key='100'/>")).Preset == AuraPreset.Unknown &&
            ReadProfile(dark.Replace("</device>", "</device><device key='Group'/>")) == default &&
            ReadProfile(dark.Replace("</header>", "</header><header>ASUS_AURA</header>")) == default &&
            ReadProfile(dark.Replace("</scene>", "</scene><scene key='S0'/>")).Preset == AuraPreset.Unknown,
            "ambiguous entries never count as an exact working-state match");
        Require(ReadProfile(dark[..^8]) == default && ReadProfile("<!DOCTYPE root>" + dark) == default &&
            AuraProfile.Inspect(xml, xml.Length + 1) == default && AuraProfile.Inspect(xml, -1) == default &&
            AuraProfile.Inspect(new byte[1_048_577], 1_048_577) == default &&
            ReadProfile(steady).Preset == AuraPreset.Static,
            "truncated or oversized profiles and DTDs are rejected without retaining an old status");
        Require(ReadProfile(dark).Preset == AuraPreset.Dark &&
            ReadProfile(dark.Replace("key=\"1\"", "key=\"5\"")).Preset == AuraPreset.Unknown,
            "same-size S0 mode changes clear the warning without a timestamp dependency");
        var running = open with { Aura = AuraPreset.Static, OpenRgbService = true };
        string Describe(OutputFactory.EnvironmentState state) => HardwareSummary.Describe(inventory, live, OutputKind.Auto,
            new(state, ServiceState.Running, false, state.OpenRgbService ? ServiceState.Running : ServiceState.Absent,
                ServiceState.Absent));
        Require(Describe(running).Contains("恒亮") && !Describe(running).Contains("黑暗") &&
            Describe(open with { Aura = AuraPreset.Dark, IdleGroup = true }).Contains(HardwareSummary.AuraDark) &&
            !Describe(owned).Contains("黑暗") && !Describe(owned).Contains("恒亮"),
            "device report shows only confirmed vendor presets");
        Require(Session.CanEditSdkLayout(running, false) && !Session.CanEditSdkLayout(running, true) &&
            !Session.CanEditSdkLayout(running with { Signal = true }, false) &&
            !Session.CanEditSdkLayout(running with { OpenRgbService = false }, false) &&
            !Session.CanEditSdkLayout(running with { Aura = AuraPreset.Unknown }, false) &&
            !Session.CanEditSdkLayout(running with { OpenRgb = false }, false) &&
            Select(running).Kinds.SequenceEqual(new[] { OutputKind.OpenRgb }) &&
            !Select(running with { OpenRgb = false, OpenRgbService = false }).Kinds.Contains(OutputKind.Aura),
            "only the configured SDK may resize in static mode and direct USB still stays out");
    }

    internal static Inventory UsbInventory() =>
        new Inventory("MPG B850 EDGE TI WIFI (MS-7E62)", [], [], false).WithUsb(
        [
            @"\\?\hid#vid_0db0&pid_0076#board", @"\\?\hid#vid_26ce&pid_01a2#strip",
            @"\\?\hid#vid_1e71&pid_2001#cooler", @"\\?\hid#vid_1b1c&pid_0c10#node",
            @"\\?\hid#vid_1e71&pid_2007#kraken",
            @"\\?\hid#vid_1532&pid_0241&mi_02#keyboard", @"\\?\hid#vid_046d&pid_c08b&mi_01#mouse",
            @"\\?\hid#vid_31e3&pid_1401&mi_02#keys", @"\\?\hid#vid_3434&pid_0310&mi_01#via",
            @"\\?\hid#vid_0cf2&pid_a105&mi_01#fans", @"\\?\hid#vid_1038&pid_1836&mi_03#mouse",
            @"\\?\hid#vid_1038&pid_1836&mi_02#other", @"\\?\hid#vid_3434&pid_ffff&mi_01#unknown"
        ], []);

    internal static void ShowUsbPanel(DevicesPage page, Session view)
    {
        view.Receive(new(PanelOp.Devices)
        {
            Devices = new(ConnectionState.Ready, "ENE 内存直连", [
                new LightDevice("ene-71", "ENE DRAM", "PawnIO", 8, DeviceClass.Memory) { MemoryAddress = 0x71 },
                new LightDevice("ene-73", "ENE DRAM", "PawnIO", 8, DeviceClass.Memory) { MemoryAddress = 0x73 }
            ]) { Sources = [new(OutputKind.Ene, ConnectionState.Ready, "ENE 内存直连", 2)] }
        });
        page.ApplyInventory(UsbInventory());
    }

    private static void CheckUsbPanel(MainWindow window, Session view)
    {
        var page = (DevicesPage)window.ActivePage;
        CheckBox Toggle(OutputKind kind) => Find<CheckBox>(page, HardwareSummary.Mode(kind));
        ComboBox Fans() => Find<ComboBox>(page, "联力灯口 3 风扇数量");
        bool Has(string text) => Descendants(page).OfType<TextBlock>().Any(t => t.Text.Contains(text));
        var initial = view.Settings;
        ShowUsbPanel(page, view);
        Arrange(window, 875, 588);
        Require(Has("可选 11 项") && !Has(HardwareSummary.Mode(OutputKind.Wooting)) &&
            view.Settings == initial && UsbInventory().SteelSeries.Single().Label.Contains("Aerox 3"),
            "many optional devices collapse without consent or duplicate collections, wired names stay visible");
        Find<Button>(page, "管理直连").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Arrange(window, 875, 588);
        foreach (var (flag, kind) in LightingPort.Independent)
            Require(Toggle(kind).IsChecked == false && Toggle(kind).IsEnabled == (flag != UsbLighting.UniHub),
                $"USB option {kind} uses its own prerequisites");
        Require(Toggle(OutputKind.Mystic).IsEnabled && Find<CheckBox>(page, "赛睿扩展鼠标直连（实验）").IsEnabled &&
            !view.Settings.MysticEnabled, "a recognized board and mouse expose separate opt-ins");
        Require(Has("可启用「赛睿扩展鼠标直连」") && !Has("已开启直连。"),
            "a supported wired mouse points to its actual switch before consent");
        Find<CheckBox>(page, "赛睿扩展鼠标直连（实验）").IsChecked = true;
        Arrange(window, 875, 588);
        Require(Has("已开启直连。请退出 GG") && !Has("可启用「赛睿扩展鼠标直连」"),
            "a pending wired opt-in no longer suggests enabling the same switch");
        Find<CheckBox>(page, "赛睿扩展鼠标直连（实验）").IsChecked = false;
        Arrange(window, 875, 588);
        Toggle(OutputKind.Mystic).IsChecked = true;
        Arrange(window, 875, 588);
        Require(view.Settings.MysticEnabled && Has("已开启微星直连") && !Has("由微星控制主板灯光"),
            "a pending Mystic connection is not misreported as a vendor handoff");
        Toggle(OutputKind.Mystic).IsChecked = false;
        Arrange(window, 875, 588);
        Require(view.Settings.PreserveMsiBoard == true && !Has("已开启微星直连") && Has("由微星控制主板灯光"),
            "disabling direct MSI leaves the board with the vendor without a scan");
        view.Set(initial);
        Arrange(window, 875, 588);
        Fans().SelectedIndex = 3;
        Arrange(window, 875, 588);
        Require(view.Settings.UniFans == new UniFanLayout(0, 0, 3, 0) && Toggle(OutputKind.UniHub).IsEnabled &&
            view.Settings.DirectUsb == UsbLighting.None, "setting a fan count alone does not authorize USB writes");
        Toggle(OutputKind.UniHub).IsChecked = true;
        Arrange(window, 875, 588);
        Toggle(OutputKind.Keychron).IsChecked = true;
        Arrange(window, 875, 588);
        Require(view.Settings.DirectUsb == (UsbLighting.UniHub | UsbLighting.Keychron) && Has("已允许 2 项"),
            "permission count follows independent USB switches");
        Fans().SelectedIndex = 0;
        Arrange(window, 1100, 760);
        Require(!Toggle(OutputKind.UniHub).IsEnabled && Toggle(OutputKind.UniHub).IsChecked == false &&
            view.Settings.DirectUsb == UsbLighting.Keychron && view.Settings.UniFans == default,
            "removing the last fan disables only its own hub");
        page.ApplyInventory(new("Unknown", [], [], false));
        Arrange(window, 875, 588);
        Require(Toggle(OutputKind.Keychron).IsChecked == true && !Has("管理直连"),
            "saved permission remains revocable after unplugging");
        Toggle(OutputKind.Keychron).IsChecked = false;
        Require(view.Settings == initial, "revoking the last permission preserves the scene, output and screen settings");
        Find<Button>(page, "连接选项").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Arrange(window, 875, 588);
        var address = Find<TextBox>(page, "WLED 局域网 IPv4 地址");
        Require(!Has("每个 ARGB 接口的灯珠数"), "unrelated USB controllers do not show ASUS-specific length controls");
        var connect = Find<Button>(page, "连接 WLED");
        address.Text = "example.invalid";
        connect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(connect.IsEnabled && view.Settings.WledAddress == null, "WLED has no default and rejects a hostname");
        address.Text = "192.168.100.59";
        Require(view.Settings.WledAddress == null, "editing an address alone does not enable a destination");
        connect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Arrange(window, 875, 588);
        var log = new System.Text.StringBuilder();
        DiagnosticSnapshot.AppendCurrent(log, view, 4200);
        Require(view.Settings.WledAddress == "192.168.100.59" && log.ToString().Contains("UDP 21324") &&
            !log.ToString().Contains("192.168.100.59"), "the panel can save a WLED setting without putting the IP in the log");
        Find<Button>(page, "停用 WLED").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(view.Settings == initial, "stopping WLED forgets the address without changing other options");
    }

    private static void CheckConnectedPanel(MainWindow window, Session view)
    {
        var page = (DevicesPage)window.ActivePage;
        var dark = new Inventory("ASUS", [], [], true) { SavedAura = AuraPreset.Dark };
        bool Has(string content) => Descendants(page).OfType<TextBlock>().Any(t => t.Text.Contains(content));
        var initial = view.Settings;
        page.ApplyInventory(dark);
        Arrange(window, 1100, 760);
        Require(Has(HardwareSummary.AuraDark) && Has(HardwareSummary.AuraRecovery) &&
            Has("仅预览") && Find<Button>(page, "测试风扇灯").IsEnabled && view.Settings == initial,
            "the dark preset guide appears even with four connected controllers and sends no edits");
        page.ApplyInventory(dark with { Aura = false });
        Arrange(window, 875, 588);
        Require(!Has(HardwareSummary.AuraDark), "no dark preset warning for an unrelated controller");
        page.ApplyInventory(dark with { SavedAura = AuraPreset.Static });
        Arrange(window, 1100, 760);
        Require(!Has(HardwareSummary.AuraDark) && !Has(HardwareSummary.AuraRecovery),
            "returning to a static vendor preset removes the hint");
        var previous = view.Report;
        page.ApplyInventory(new("MPG B850 EDGE TI WIFI (MS-7E62)", [], [], false));
        Arrange(window, 875, 588);
        Require(Find<CheckBox>(page, "由微星控制主板灯光").IsChecked == true && view.Settings == initial,
            "a new companion offers a conservative MSI scan default before its USB interfaces are visible");
        Program.ShowEmptyMsi(window, view);
        Arrange(window, 875, 588);
        Require(Find<CheckBox>(page, "由微星控制主板灯光").IsChecked == false &&
                Has("JARGB 1 未启用") && Has("JAF 未启用") && Find<Button>(page, "设置灯口").IsEnabled &&
                !Find<Button>(page, "测试风扇灯").IsEnabled && !Has("已连接 1 个灯区"),
            "an unconfigured MSI board offers explicit setup without enabling test frames");
        view.Receive(new(PanelOp.Devices) { Devices = previous });
        page.ApplyInventory(dark with { SavedAura = AuraPreset.Static });
        Arrange(window, 1100, 760);
        var output = Find<ComboBox>(page, "输出方式");
        var screen = view.Screen;
        const string pending = "仅预览";
        view.Receive(new(PanelOp.Screen) { Screen = screen with { Connected = false, Message = pending } });
        Require(Has(pending) && !Has(screen.Message), "the devices page follows a still-present LCD into preview");
        view.Receive(new(PanelOp.Screen) { Screen = screen });
        view.Receive(new(PanelOp.Screen) { Screen = screen with { Position = 123 } });
        Require(!Has(pending) && Has(screen.Message) && ReferenceEquals(output, Find<ComboBox>(page, "输出方式")),
            "LCD reconnect clears the stale preview label without replacing the active selector");
        const string warning = "系统托盘暂不可用，关闭时最小化到任务栏。";
        var state = new PanelPacket(PanelOp.State) { State = view.State, TrayWarning = warning };
        view.Receive(state);
        window.Go(4);
        Arrange(window, 875, 588);
        Require(view.TrayWarning == warning && Descendants(window.ActivePage).OfType<TextBlock>()
            .Any(t => t.Text == warning) && Find<Button>(window.ActivePage, "任务栏设置").IsEnabled,
            "a failed notification icon is reported to the panel without hiding the issue");
        view.Receive(state with { TrayWarning = null });
        Require(view.TrayWarning == null && view.Settings == initial,
            "Explorer recovery clears the warning without changing user preferences");
    }

    private static void CheckNvidiaZones()
    {
        var data = NvidiaOutput.NewControl();
        Require(data.Length == 6476 && BitConverter.ToInt32(data) == (6476 | 1 << 16),
            "NVAPI illumination V1 layout and version");
        data[8] = 4;
        for (int i = 0; i < 4; i++)
        {
            data[76 + i * 200] = (byte)(i + 1);
            data[76 + i * 200 + 4] = 1;
            data[76 + i * 200 + 100] = 123;
            NvidiaOutput.Update(data, i, i + 1, new Rgb(65, 129, 30));
        }
        Require(data.AsSpan(84, 4).SequenceEqual(new byte[] { 65, 129, 30, 100 }) &&
            data.AsSpan(484, 5).SequenceEqual(new byte[] { 65, 129, 30, 0, 100 }),
            "NVAPI RGB and RGBW select manual color without double scaling");
        Require(data[284] == 51 && data[684] == 51, "fixed-color GPU zones track brightness only");
        NvidiaOutput.Update(data, 2, 3, Rgb.Black);
        Require(data[488] == 0 && data[84] == 65 && data[80] == 0 && data[576] == 123,
            "NVAPI blackout preserves peer zones and reserved fields");
        data[4] = 1;
        Require(NvidiaOutput.Count(data) == 0, "driver default settings can never become a write target");
        data[4] = 0;
        data[8] = 33;
        Require(NvidiaOutput.Count(data) == 0 && NvidiaOutput.Count(data[..200]) == 0,
            "NVAPI rejects oversized and truncated zone records");
        data[8] = 4;
        try
        {
            NvidiaOutput.Update(data, 1, 1, Rgb.White);
            throw new InvalidOperationException("NVAPI changed zone type was accepted.");
        }
        catch (InvalidDataException) { Require(data[284] == 51, "changed zone type is never overwritten"); }
    }

    private static void CheckStorePreview(Preferences settings)
    {
        Require(DesktopPackage.InPackage(@"D:\Install\Package", @"d:\install\Package\") &&
            !DesktopPackage.InPackage(@"D:\Install\Package", @"D:\Install\Package-Copy\") &&
            !DesktopPackage.InPackage(@"D:\Launcher", @"D:\Programs\Luma") &&
            !DesktopPackage.InPackage("", ""),
            "package identity requires the application to be at its own installation root");
        var model = new Session(settings with { StartHardwareEngine = true }, packaged: true);
        var window = new MainWindow(model);
        try
        {
            window.Go(3);
            Arrange(window, 875, 588);
            Find<Button>(window.ActivePage, "硬件扩展").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Arrange(window, 875, 588);
            var actions = Descendants(window.ActivePage).OfType<Button>().Select(AutomationProperties.GetName);
            Require(model.Engine == null && !Find<Button>(window.ActivePage, "检查接口").IsEnabled &&
                !actions.Any(name => name is "获取驱动" or "获取引擎" or "安装服务" or "安装驱动" or "启动引擎"),
                "Store edition keeps local SDK access with no driver or executable installer controls");
            window.Go(4);
            Arrange(window, 875, 588);
            Require(!Find<Button>(window.ActivePage, "打开启动应用").IsEnabled &&
                !Descendants(window.ActivePage).OfType<CheckBox>().Any(c => AutomationProperties.GetName(c) == "登录 Windows 时启动"),
                "Store edition defers login tasks to Windows instead of writing a Run entry");
        }
        finally
        {
            window.ClosePanel();
            model.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    internal static void Run()
    {
        CheckBusClock();
        Task.Run(() => HandoffChecks.Run(Require)).GetAwaiter().GetResult();
        Task.Run(() => DesktopOwnershipChecks.Run(Require)).GetAwaiter().GetResult();
        Task.Run(() => LoginChecks.Run(Require)).GetAwaiter().GetResult();
        AuraChecks.Run(Require).GetAwaiter().GetResult();
        Performance.ExitDuringConnection(Require);
        Performance.TrayAnimation(Require);
        OutputClockChecks.Run(Require);
        OutputClockChecks.SessionDeadlines(Require);
        OutputClockChecks.HeaderTestFrames(Require);
        OutputClockChecks.IdleOverride(Require);
        OutputClockChecks.LapsedOverride(Require);
        CheckActivity();
        SnapshotChecks.Run();
        Require(true, "lighting conflict detection validates Windows process records and rejects partial snapshots");
        CheckSelection();
        FusionChecks.Run(Require);
        ControllerChecks.Run(Require);
        PanelFormatChecks.Run(Require);
        Task.Run(() => LampChecks.Run(Require)).GetAwaiter().GetResult();
        CheckNvidiaZones();
        ComponentChecks.Offline(Require);
        DiagnosticChecks.Run(Require);
        Task.Run(PanelChecks.LocalPipe).GetAwaiter().GetResult();
        Require(true, "local panel state, edits, stale replies, exact frame bytes and optional engine status");
        Task.Run(PanelChecks.HostedSync).GetAwaiter().GetResult();
        Require(true, "hosted panel sync keeps tray authority, panel intent and no-op resync");
        Task.Run(PanelChecks.Guard).GetAwaiter().GetResult();
        Require(true, "wrong window process and invalid frame sizes are rejected");
        PanelChecks.Location();
        Require(true, "an elevated view starts only from a location a standard user can neither own nor alter");
        Task.Run(PanelChecks.Startup).GetAwaiter().GetResult();
        Require(true, "startup keeps a verified image pinned and releases late handles after exit or timeout");
        Task.Run(PanelChecks.Launch).GetAwaiter().GetResult();
        Require(true, "every elevated view re-judges its location and stays in-process when that can no longer be confirmed");
        Task.Run(PanelChecks.PendingVerdict).GetAwaiter().GetResult();
        Require(true, "an exit does not wait for a pending panel verdict, and a verdict that times out falls back once");
        Task.Run(PanelChecks.LateContinuation).GetAwaiter().GetResult();
        Require(true, "a verdict acted on only after its budget has ended starts no view and falls back once");
        Task.Run(PanelPreviewChecks.Run).GetAwaiter().GetResult();
        Require(true, "preview reuse, legacy peers, progress, rotation, clearing and backpressure");
        ScreenChecks.Offline(Require);
        ScreenEfficiencyChecks.Run(Require);
        HidWindowChecks.Run(Require);
        RigPreviewChecks.Run();
        Require(true, "retained lighting layers recolor, clip, turn off and recover");
        Task.Run(ScreenBusChecks.Exercise).GetAwaiter().GetResult();
        Require(true, "screen preview, conflict handoff, unplug, reconnect and final blackout on simulated USB");
        Task.Run(ScreenBusChecks.WedgedExit).GetAwaiter().GetResult();
        Require(true, "a wedged LCD transfer cannot hang the bounded shutdown wait");
        Task.Run(ScreenBusChecks.HiddenBlackout).GetAwaiter().GetResult();
        Require(true, "a hidden, unchanged blackout keeps the deadline of its own keep-alive interval across early wakes");
        Theme.Apply(Appearance.Light);
        Program.WithConnectedDevices(Appearance.Light, CheckUsbPanel);
        Theme.Apply(Appearance.Dark);
        Program.WithConnectedDevices(Appearance.Dark, CheckConnectedPanel);
        var settings = new Preferences { Theme = Appearance.Dark, Output = OutputKind.Preview, IdleEnabled = false };
        CheckStorePreview(settings);
        var model = new Session(settings);
        var window = new MainWindow(model);
        try
        {
            Arrange(window, 1100, 640);
            var home = (HomePage)window.ActivePage;
            Require(home.Power.IsChecked == true && home.Hex.Text == "#56B7FF", "initial color and power state");
            Require(home.LiveText.Text == "仅预览" &&
                Labels.Connection(new(ConnectionState.Paused, "SignalRGB 正在运行。请退出后重试。", [])) == "SignalRGB 正在运行  ·  仅预览" &&
                Labels.Connection(new(ConnectionState.Ready, "Test", [])) == "实时同步", "hardware status never labels a paused preview as live");
            home.ConnectionLink.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(window.ActivePage is DevicesPage, "home status links to device details");
            window.Go(1);
            Arrange(window, 1100, 640);
            Require(Find<Button>(window.ActivePage, "删除「冰川蓝」").IsEnabled &&
                Find<Button>(window.ActivePage, "导出「暖白阅读」").IsEnabled,
                "scene actions identify their target to screen readers");
            window.Go(0);
            home.Power.IsChecked = false;
            Require(!model.Settings.Power && !model.State.IsLit && home.OutputLevel.Text == "0%",
                "accessible power-off sets a black preview and zero output");
            home.Power.IsChecked = true;
            Require(model.Settings.Power && model.State.IsLit && home.OutputLevel.Text == "75%", "power-on restores level");
            home.Brightness.Value = 42;
            var effects = home.Choices.Children.OfType<RadioButton>().ToArray();
            effects[2].IsChecked = true;
            home.Speed.Value = 25;
            Require(model.State.Scene is { Brightness: 42, Speed: 25, Effect: Effect.Fade }
                && home.SecondColor.IsVisible == home.IsVisible && home.SecondColor.Visibility == Visibility.Visible,
                "fade type, second color, speed and brightness");
            home.Power.IsChecked = false;
            home.Power.IsChecked = true;
            Require(model.State.Level == 42 && model.State.Scene.Effect == Effect.Fade, "scene survives a power cycle");
            effects[0].IsChecked = true;
            Require(!home.Speed.IsEnabled && home.SecondColor.Visibility == Visibility.Collapsed, "solid effect hides gradient controls");
            var prepared = SceneActions.NewPresets(settings.Presets, [Scene.Default, Scene.Default, settings.Presets[1].Scene]);
            Require(prepared[0].Scene.Name == "冰川蓝 (2)" && prepared[1].Scene.Name == "冰川蓝 (3)"
                && prepared[2].Scene.Name == "落日余晖 (2)", "deduplicate imported scene names");
            var longName = new string('色', 27) + "🌊123";
            var newNames = SceneActions.NewPresets([], Enumerable.Repeat(Scene.Default with { Name = longName }, 12));
            Require(newNames.All(p => Scene.ValidName(p.Scene.Name)) && newNames.Select(p => p.Scene.Name).Distinct().Count() == 12,
                "long Unicode names remain valid");
            Require(AutomationPage.ParseTime("7:15", out var parsed) && parsed == new TimeOnly(7, 15)
                && AutomationPage.ParseTime("1630", out _) && !AutomationPage.ParseTime("24:00", out _)
                && !AutomationPage.ParseTime("12:60", out _), "24-hour input validation");
            Require(Labels.Days(31) == "工作日" && Labels.Days(96) == "周末" && Labels.Days(65) == "周一、日", "repeat day labels");
            Require(Startup.Command(@"D:\Apps Test\灯光\Luma.exe") == "\"D:\\Apps Test\\灯光\\Luma.exe\" --tray", "quoted startup command");

            foreach (var appearance in new[] { Appearance.Dark, Appearance.Light })
            {
                model.Set(settings with { Theme = appearance });
                foreach (var (width, height) in new[] { (875, 588), (910, 620), (980, 640), (1000, 669), (1001, 670),
                    (1100, 640), (1100, 748), (1280, 800), (1440, 900) })
                {
                    Arrange(window, width, height);
                    Require(window.Scroller.ScrollableHeight < 1 && home.ColorCard.ActualWidth > 305 &&
                        home.Wheel.ActualWidth > 144 && home.Hex.ActualWidth >= 77,
                        $"{appearance} {width}x{height} fits without scrolling or hiding color controls");
                }
                for (int i = 0; i < 6; i++)
                {
                    window.Go(i);
                    Arrange(window, 988, 715);
                    Require(window.ActivePage.ActualWidth > 650 && window.ActivePage.ActualHeight > 150,
                        $"{appearance} page {i + 1} content");
                }
                window.Go(0);
            }

            window.Go(2);
            Arrange(window, 1100, 640);
            var toggle = Find<CheckBox>(window.ActivePage, "空闲时调整灯光");
            toggle.IsChecked = true;
            Arrange(window, 1100, 640);
            var delay = Find<ComboBox>(window.ActivePage, "空闲时间");
            delay.SelectedIndex = 1;
            Require(model.Settings.IdleEnabled && model.Settings.IdleMinutes == 2, "idle switch and delay");
            Arrange(window, 1100, 640);
            var level = Find<ComboBox>(window.ActivePage, "空闲亮度");
            level.SelectedIndex = 2;
            Require(model.Settings.IdleBrightness == 10, "idle brightness");
            var rule = new ScheduleRule(Guid.NewGuid(), "night", true, 127, new(22, 45), new(6, 15), null);
            model.Set(model.Settings with { Rules = [rule], SleepAt = DateTimeOffset.Now.AddMinutes(15) });
            Arrange(window, 1100, 640);
            Require(Find<CheckBox>(window.ActivePage, "night").IsChecked == true, "overnight rule renders");
            Find<CheckBox>(window.ActivePage, "night").IsChecked = false;
            Require(!model.Settings.Rules.Single().Enabled, "rule enabled change and countdown coexist");
            model.Set(model.Settings with { SleepAt = DateTimeOffset.Now.AddSeconds(-1) });
            model.Tick();
            Require(!model.Settings.Power && model.Settings.SleepAt == null, "expired timer powers off in the session");
            window.Go(3);
            var choices = DevicesPage.OutputOptions();
            foreach (var output in choices)
            {
                model.Set(model.Settings with { Output = output });
                Arrange(window, 1100, 640);
                var source = Find<ComboBox>(window.ActivePage, "输出方式");
                Require(choices[source.SelectedIndex] == output && !source.IsEnabled, $"{output} renders, no writes in preview");
            }
            Find<Button>(window.ActivePage, "硬件扩展").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Arrange(window, 1100, 748);
            Require(!Find<Button>(window.ActivePage, "启动引擎").IsEnabled &&
                !Find<Button>(window.ActivePage, "获取驱动").IsEnabled &&
                !Find<CheckBox>(window.ActivePage, "内存灯光直连").IsEnabled,
                "preview cannot download, install or start a hardware engine");
            Find<Button>(window.ActivePage, "返回设备").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.Go(5);
            Arrange(window, 1100, 748);
            Require(!Find<CheckBox>(window.ActivePage, "开启水冷屏").IsEnabled &&
                !Find<Button>(window.ActivePage, "导入画面").IsEnabled, "test screen never opens HID or media");
            Find<ComboBox>(window.ActivePage, "数据刷新").SelectedIndex = 4;
            Arrange(window, 875, 588);
            Require(model.Settings.Screen.UpdateSeconds == 10, "update interval uses seconds");
            Find<ComboBox>(window.ActivePage, "显示内容").SelectedIndex = 1;
            Arrange(window, 1100, 748);
            Find<ComboBox>(window.ActivePage, "屏幕方向").SelectedIndex = 1;
            Arrange(window, 1100, 748);
            Find<Slider>(window.ActivePage, "屏幕亮度").Value = 56;
            Require(Find<Image>(window.ActivePage, "水冷屏预览").Source is { Width: 240, Height: 320 } &&
                model.Settings.Screen is { Brightness: 56, Face: ScreenFace.Clock, Angle: 90, Enabled: false },
                "clock portrait preview, brightness and setting retention");
            Find<CheckBox>(window.ActivePage, "跟随灯光开关").IsChecked = false;
            Arrange(window, 875, 588);
            Require(!model.Settings.Screen.FollowPower &&
                Find<Image>(window.ActivePage, "水冷屏预览").Opacity is > 0.55 and < 0.57,
                "screen power linking can be disabled independently");
            window.Go(4);
            Arrange(window, 1100, 640);
            Require(!Find<CheckBox>(window.ActivePage, "登录 Windows 时启动").IsEnabled, "preview cannot edit startup registry");
            Require(!Find<Button>(window.ActivePage, "以管理员身份重启").IsEnabled &&
                !Find<ComboBox>(window.ActivePage, "登录启动权限").IsEnabled,
                "preview cannot elevate or select a privileged login mode");
            model.UpdatingLogin = true;
            Require(model.KeepPanel && !model.CanRetire && !model.SaveForHandoff(),
                "pending login changes keep the panel alive and prevent a competing handoff");
            model.UpdatingLogin = false;
            Require(!model.KeepPanel && model.CanRetire, "finished login changes release the panel");
            using var tray = new Tray(model, () => { }, () => { }, visible: false);
            tray.BuildMenu();
            model.TogglePower();
            tray.BuildMenu();
            Require(model.State.IsLit, "tray icon resource and menu rebuild across states");
            Console.WriteLine($"{_passed} desktop checks passed.");
        }
        finally
        {
            window.ClosePanel();
            model.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void CheckBusClock()
    {
        int starts = 0, releases = 0;
        var timer = new PawnWait(period => { starts++; return period == 1 && starts != 2 ? 0u : 97u; },
            period => { if (period != 1) throw new InvalidOperationException(); releases++; return 0; });
        timer.End(); // controller initialization does not request a period
        timer.Begin();
        for (int i = 0; i < 32; i++) timer.Transfer();
        timer.End();
        timer.End();
        Require(PawnWait.Mode == 1 && starts == 1 && releases == 1 &&
            timer.Last is { Transfers: 32, Precise: true, ElapsedMs: >= 0 },
            "hybrid SMBus wait pairs one 1 ms request with one release for a complete batch");
        var device = new LightDevice("ene-71", "private", "private", 8, DeviceClass.Memory) { MemoryTiming = timer };
        var report = new DeviceReport(ConnectionState.Ready, "private", [device, device with { Id = "ene-73" }]);
        string status = AdapterReport.LightValues(report);
        Require(status.Contains("1 ms 计时请求成功") && status.Contains("上次传输 32 笔") &&
            !status.Contains("private") && status.Split("混合等待").Length == 2,
            "optional diagnostics show one bus sample across multiple modules without path or name");
        timer.Begin();
        timer.Transfer();
        timer.End();
        Require(releases == 1 && timer.Last is { Transfers: 1, Precise: false } &&
            AdapterReport.LightValues(report).Contains("系统默认计时"),
            "a rejected period request falls back without releasing another component's timer");
        timer.Begin();
        try { throw new OperationCanceledException(); }
        catch (OperationCanceledException) { }
        finally { timer.End(); }
        Require(starts == 3 && releases == 2 && timer.Last.Transfers == 1,
            "interrupted bus leases restore the period and keep the last nonempty transfer");
    }

    internal static void Arrange(MainWindow window, int width, int height)
    {
        // An unshown Window does not have a native client rectangle. Pin the off-screen root so
        // WPF cannot fall back to a previous desired size when rendering consecutive captures.
        var root = window.WindowArea;
        root.Width = width;
        root.Height = height;
        window.Width = width;
        window.Height = height;
        window.Measure(new(width, height));
        window.Arrange(new(0, 0, width, height));
        window.UpdateLayout();
        root.Measure(new(width, height));
        root.Arrange(new(0, 0, width, height));
        root.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        root.UpdateLayout();
        if (Math.Abs(root.ActualWidth - width) > 1 || Math.Abs(root.ActualHeight - height) > 1)
            throw new InvalidOperationException($"Invalid offscreen layout {root.RenderSize} for {width}x{height}");
    }

    internal static T Find<T>(DependencyObject root, string name) where T : FrameworkElement =>
        Descendants(root).OfType<T>().First(control => AutomationProperties.GetName(control) == name);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var item in Descendants(child)) yield return item;
        }
    }
}
