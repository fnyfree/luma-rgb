using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows;
using Luma.Windows.Controls;
using Luma.Windows.Hardware;
using Luma.Windows.Pages;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Any(a => a.StartsWith("--virtual-races", StringComparison.OrdinalIgnoreCase)))
            {
                if (args is not ["--virtual-races"]) throw new ArgumentException("Run --virtual-races alone.");
                RaceChecks.Run((ok, title) =>
                {
                    if (!ok) throw new Exception(title);
                    Console.WriteLine("PASS  " + title);
                }).GetAwaiter().GetResult();
                return 0;
            }
            if (args.Any(a => a.StartsWith("--virtual-handoffs", StringComparison.OrdinalIgnoreCase)))
            {
                if (args is not ["--virtual-handoffs"]) throw new ArgumentException("Run --virtual-handoffs alone.");
                HandoffChecks.Repeat(500).GetAwaiter().GetResult();
                Console.WriteLine("PASS  all 1500 listener lifetimes released before replacement");
                return 0;
            }
            if (args.Any(a => a.StartsWith("--virtual-panels", StringComparison.OrdinalIgnoreCase)))
            {
                if (args is not ["--virtual-panels"]) throw new ArgumentException("Run --virtual-panels alone.");
                PanelFormatChecks.Run((ok, title) =>
                {
                    if (!ok) throw new Exception(title);
                    Console.WriteLine("PASS  " + title);
                }, true);
                return 0;
            }
            if (args.Any(a => a.StartsWith("--virtual-controllers", StringComparison.OrdinalIgnoreCase)))
            {
                if (args is not ["--virtual-controllers"]) throw new ArgumentException("Run --virtual-controllers alone.");
                ControllerChecks.Run((ok, title) =>
                {
                    if (!ok) throw new Exception(title);
                    Console.WriteLine("PASS  " + title);
                });
                return 0;
            }
            if (args.Any(a => a.StartsWith("--virtual-usb", StringComparison.OrdinalIgnoreCase)))
            {
                if (args is not ["--virtual-usb"]) throw new ArgumentException("Run --virtual-usb alone.");
                VirtualUsb.Run();
                return 0;
            }
            if (args.Any(a => a.StartsWith("--virtual-performance", StringComparison.OrdinalIgnoreCase)))
            {
                if (args is not ["--virtual-performance"])
                    throw new ArgumentException("Run --virtual-performance alone.");
                VirtualPerformance.Run();
                return 0;
            }
            if (args.Any(a => a.StartsWith("--virtual-sessions", StringComparison.OrdinalIgnoreCase)))
            {
                if (args is ["--virtual-sessions-owner", var token] && Guid.TryParseExact(token, "N", out var id))
                    return DesktopOwnershipChecks.OwnerProcess(id).GetAwaiter().GetResult();
                if (args is not ["--virtual-sessions"])
                    throw new ArgumentException("Run --virtual-sessions alone.");
                DesktopOwnershipChecks.Run((ok, title) =>
                {
                    if (!ok) throw new Exception(title);
                    Console.WriteLine("PASS  " + title);
                }).GetAwaiter().GetResult();
                DesktopOwnershipChecks.ProcessExit().GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--login-inspect", var executable] && Path.IsPathFullyQualified(executable) &&
                string.Equals(Path.GetFileName(executable), "Luma.exe", StringComparison.OrdinalIgnoreCase))
            {
                LoginChecks.Inspect(executable);
                return 0;
            }
            if (args is ["--login-schema"])
            {
                LoginChecks.Schema();
                return 0;
            }
            if (args is ["--login-checks"])
            {
                LoginChecks.Run((ok, title) =>
                {
                    if (!ok) throw new Exception(title);
                    Console.WriteLine("PASS  " + title);
                }).GetAwaiter().GetResult();
                return 0;
            }
            if (args.Any(a => a.StartsWith("--login-", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Run --login-schema, --login-checks or --login-inspect <absolute Luma.exe path> alone.");
            // Exclusive mode. Never fall through to a physical probe or panel suite.
            if (args.Any(a => a.StartsWith("--virtual-steady", StringComparison.OrdinalIgnoreCase)))
            {
                if (args is not ["--virtual-steady"])
                    throw new ArgumentException("Run --virtual-steady alone.");
                VirtualRig.Run(steady: true);
                return 0;
            }
            if (args.Any(a => a.StartsWith("--virtual-rig", StringComparison.OrdinalIgnoreCase)))
            {
                if (args is not ["--virtual-rig"])
                    throw new ArgumentException("Run --virtual-rig alone.");
                VirtualRig.Run();
                return 0;
            }
            if (args is ["--aura-poll-profile"])
            {
                Performance.ComparePolling();
                return 0;
            }
            if (args.Contains("--inspect-adapters"))
            {
                // Manual release check. OS metadata and a file digest only.
                // No maps, raw reports, driver commands or SDK connections.
                var machine = Inventory.ForDevices();
                var text = DiagnosticSnapshot.WithEnvironment("适配参数检查", machine, HardwareSummary.Inspect(null));
                using var timeout = new CancellationTokenSource(2000);
                Console.WriteLine(AdapterReport.WithInterfaces(text, AuraHid.LightingMetadata(timeout.Token)));
                return 0;
            }
            if (args.Contains("--inspect-sdk"))
            {
                // Explicit read-only check. No session, router, installer, mode or colour commands.
                var log = new DiagnosticLog();
                using var timeout = new CancellationTokenSource(6500);
                try
                {
                    using var sdk = OpenRgbOutput.ConnectAsync(new Preferences().SdkPort, timeout.Token,
                        allowEmpty: true, localBoard: Inventory.BoardProduct()).GetAwaiter().GetResult();
                    foreach (var entry in LogEvent.Probe(sdk.Version, sdk.Devices, sdk.Skipped)) log.Add(entry);
                    Console.WriteLine(DiagnosticSnapshot.WithEnvironment(log.Format(), null, HardwareSummary.Inspect(null)));
                    return 0;
                }
                catch (Exception e)
                {
                    log.Add(LogEvent.Failure(LogArea.Sdk, e));
                    Console.Error.WriteLine(log.Format());
                    return 1;
                }
            }
            if (args.Contains("--media-test") || args.Contains("--screen-suite") || args.Contains("--verify-components"))
            {
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                long allowed = process.ProcessorAffinity;
                long four = 0;
                for (int n = 0; n < 4 && allowed != 0; n++)
                {
                    four |= allowed & -allowed;
                    allowed &= allowed - 1;
                }
                if (four != 0) process.ProcessorAffinity = (nint)four;
                if (args.Contains("--verify-components"))
                {
                    ComponentChecks.Verify(args[Array.IndexOf(args, "--verify-components") + 1], args.Contains("--no-detect-test"),
                        args.Contains("--verify-downloads"), args.Contains("--driver-only"));
                    return 0;
                }
                if (Array.IndexOf(args, "--screen-suite") is int start && start >= 0)
                    Task.Run(() => PanelSuite.Run(args[(start + 1)..])).GetAwaiter().GetResult();
                else Task.Run(() => ScreenChecks.Media(args[(Array.IndexOf(args, "--media-test") + 1)..])).GetAwaiter().GetResult();
                return 0;
            }
            if (args.Contains("--screen-probe"))
            {
                var option = Array.IndexOf(args, "--sustain");
                int seconds = option >= 0 ? int.Parse(args[option + 1]) : 0;
                ScreenChecks.Probe(args.Contains("--screen-handshake"), args.Contains("--screen-monitor"), seconds);
                return 0;
            }
            if (args.Contains("--probe")) Probe();
            if (args.Contains("--nvidia-info"))
            {
                using var api = NvApi.Open();
                foreach (var gpu in api.Devices(CancellationToken.None))
                {
                    var status = NvidiaOutput.Read(gpu, out var data);
                    Console.WriteLine($"{gpu.Name} public illumination status={status}, zones={NvidiaOutput.Count(data)}");
                }
                return 0;
            }
            if (args.Contains("--identify-igame"))
            {
                foreach (var name in new[] { "SignalRgb", "Luma", "OpenRGB", "iGameCenter", "iGameCenterService" })
                    if (System.Diagnostics.Process.GetProcessesByName(name).Length != 0)
                        throw new IOException($"Close {name} before the identification test.");
                using var cards = ColorfulOutput.Connect(CancellationToken.None);
                foreach (var card in cards.Devices)
                    Console.WriteLine($"Verified controller response: {card.Name}, {card.LedCount} direct RGB group(s).");
                return 0;
            }
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            // WPF queues OnStartup from the Application constructor, even if Run is never called.
            // Use a plain host so pumping the dispatcher cannot enter Luma's startup code.
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Luma;component/Controls/Styles.xaml")
            });
            app.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            if (app.GetType() != typeof(Application) || app.Windows.Count != 0)
                throw new InvalidOperationException("Desktop checks must start without the production application.");
            if (args.Contains("--profile")) Performance.Run();
            if (args.Contains("--breath-profile")) BreathProfile.Run();
            if (args.Contains("--breath-mixed-profile")) BreathProfile.Run(mixed: true);
            if (args.Contains("--breath-board-profile")) BreathProfile.Run(board: true);
            if (args.Contains("--native-profile")) BreathProfile.Run(native: true);
            if (args.Contains("--panel-retention")) PanelRetention();
            if (args.Contains("--tray-check")) Performance.TrayCheck();
            if (args.Contains("--draw-profile")) Performance.Draw();
            if (args.Contains("--icon")) GenerateIcon("src/Luma.Windows/Assets/Luma.ico");
            if (args.Length == 0 || args.Contains("--test")) Checks.Run();
            if (args.Contains("--render")) RenderPages();
            if (app.Windows.Count != 0)
                throw new InvalidOperationException("A desktop check leaked a window.");
            app.Shutdown();
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    // Exercise the in-process fallback when a separate view cannot start.
    // Hold its Session alive, as the tray does. Never start the app or open a
    // device. Explicit collections are confined to this opt-in leak check.
    private static void PanelRetention()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        void Sample(string stage)
        {
            process.Refresh();
            const double mib = 1024d * 1024;
            Console.WriteLine($"{stage}: WS {process.WorkingSet64 / mib:F2} MiB, " +
                $"private {process.PrivateMemorySize64 / mib:F2} MiB, " +
                $"GC committed {GC.GetGCMemoryInfo().TotalCommittedBytes / mib:F2} MiB, " +
                $"managed {GC.GetTotalMemory(false) / mib:F2} MiB");
        }
        Theme.Apply(Appearance.Dark);
        var session = new Session(new Preferences { Output = OutputKind.Preview, Power = false });
        var app = Application.Current;
        try
        {
            var retired = new List<WeakReference>();
            Sample("Before panel");
            for (int pass = 1; pass <= 12; pass++)
            {
                retired.Add(Visit(session, pass));
                app.MainWindow = null;
                app.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                if (pass == 1) Sample("After first panel");
                if (pass % 4 != 0) continue;
                for (int n = 0; n < 3; n++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    app.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                }
                int alive = retired.Count(r => r.IsAlive);
                Sample($"After {pass} panels, {alive} retained");
                if (pass == 12 && alive > 1) throw new InvalidOperationException("Closed WPF panels were retained");
            }
        }
        finally { session.DisposeAsync().AsTask().GetAwaiter().GetResult(); }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference Visit(Session session, int pass)
        {
            var panel = new MainWindow(session);
            try
            {
                for (int n = 0; n < 6; n++)
                {
                    panel.Go((pass + n) % 6);
                    Checks.Arrange(panel, 1100, 760);
                }
                return new WeakReference(panel);
            }
            finally { panel.ClosePanel(); }
        }
    }

    private static void Probe()
    {
        Console.WriteLine($"Mainboard: {AuraHid.BoardName}");
        var interfaces = AuraHid.Enumerate();
        Console.WriteLine($"Aura HID collections: {interfaces.Length}");
        foreach (var d in interfaces)
        {
            Console.WriteLine($"PID {d.Product:X4}, page {d.UsagePage:X4}, usage {d.Usage:X4}, {d.InputSize}/{d.OutputSize}, compatible {d.Compatible}, error {d.Error}");
            if (!d.Compatible) continue;
            // Only check Windows sharing. No firmware requests and no output reports.
            try
            {
                using var read = File.OpenHandle(d.Path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
                Console.WriteLine("Aura HID read handle opened without sharing write access.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                Console.WriteLine((error.HResult & 0xffff) == 32
                    ? "Aura HID already has another open handle incompatible with read-only sharing."
                    : $"Aura HID sharing check inconclusive, HRESULT=0x{error.HResult:X8}.");
            }
        }
        Console.WriteLine($"Status: {new OutputFactory().Conflict(OutputKind.Aura) ?? "No known conflicts"}");
        Console.WriteLine("Auto selection: " + string.Join(", ", new OutputFactory().Plan(new Preferences(), true).Kinds));
        _ = CoolerHid.OtherApp();
        _ = OutputFactory.Inspect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int n = 0; n < 8; n++)
        {
            _ = OutputFactory.Inspect();
            _ = CoolerHid.OtherApp();
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine($"Controller conflict check: {allocated / 8} B, " +
            $"{System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds / 8:0.00} ms mean of 8.");
        var machine = Inventory.Read();
        foreach (var dimm in machine.Memory)
            Console.WriteLine($"Memory: {dimm.Slot}, {dimm.Manufacturer} {dimm.Part} {dimm.Standard} {dimm.Capacity}");
        foreach (var gpu in machine.Adapters)
            Console.WriteLine($"Graphics: {gpu.Name} {gpu.Device:X8} {gpu.Subsystem:X8}, iGame: {gpu.IsColorful}");
        using var deadline = new CancellationTokenSource(5000);
        var native = Task.Run(() => LampNative.Find(deadline.Token)).GetAwaiter().GetResult();
        Console.WriteLine($"Windows LampArray descriptors: {native.Length}");
#if !LUMA_COMPACT
        var selector = global::Windows.Devices.Lights.LampArray.GetDeviceSelector();
        var lamps = Task.Run(async () => await global::Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(selector))
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        if (!native.Select(x => x.Id).Order().SequenceEqual(lamps.Select(x => x.Id).Order()))
            throw new Exception("Native LampArray differs from Windows SDK projection");
        const string hid = "System.Devices.InterfaceClassGuid:=\"{4D1E55B2-F16F-11CF-88CB-001111000030}\"";
        var comparison = Task.Run(() => LampNative.Find(deadline.Token, hid)).GetAwaiter().GetResult();
        var expected = Task.Run(async () => await global::Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(hid))
            .WaitAsync(deadline.Token).GetAwaiter().GetResult();
        if (!comparison.OrderBy(x => x.Id).SequenceEqual(expected.OrderBy(x => x.Id).Select(x =>
                new LampNative.Descriptor(x.Id, x.Name))))
            throw new Exception("Native DeviceInformation enumeration differs from Windows SDK");
        Console.WriteLine($"LampArray and {comparison.Length} read-only HID descriptors matched Windows SDK output.");
#endif
    }

    private static void GenerateIcon(string path)
    {
        var sizes = new[] { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
        var blobs = new List<byte[]>();
        foreach (var size in sizes)
        {
            var mark = new DrawingVisual();
            using (var context = mark.RenderOpen())
            {
                context.PushTransform(new ScaleTransform(size / 64d, size / 64d));
                BrandMark.Draw(context);
                context.Pop();
            }
            blobs.Add(Png(mark, size, size));
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = new BinaryWriter(File.Create(path));
        file.Write((short)0);
        file.Write((short)1);
        file.Write((short)blobs.Count);
        int offset = 6 + 16 * blobs.Count;
        for (var i = 0; i < blobs.Count; i++)
        {
            file.Write((byte)sizes[i]); file.Write((byte)sizes[i]);
            file.Write((short)0); file.Write((short)1); file.Write((short)32);
            file.Write(blobs[i].Length);
            file.Write(offset);
            offset += blobs[i].Length;
        }
        foreach (var blob in blobs) file.Write(blob);
        Console.WriteLine("Generated multi-resolution icon.");
    }

    internal static byte[] Png(Visual visual, int w, int h)
    {
        var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var bytes = new MemoryStream();
        encoder.Save(bytes);
        return bytes.ToArray();
    }

    private static void RenderPages()
    {
        var folder = Directory.CreateDirectory("artifacts/screens").FullName;
        var sample = DiagnosticChecks.Sample();
        File.WriteAllText("artifacts/diagnostic-sample.log", sample, new System.Text.UTF8Encoding(true));
        foreach (var appearance in new[] { Appearance.Dark, Appearance.Light })
        {
            Theme.Apply(appearance);
            RenderLog(sample, Path.Combine(folder, $"log-{appearance}.png"));
            var preferences = new Preferences { Theme = appearance, Output = OutputKind.Preview };
            var session = new Session(preferences);
            var window = new MainWindow(session);
            string[] names = ["home", "library", "automation", "devices", "settings", "screen"];
            for (int index = 0; index < names.Length; index++)
            {
                window.Go(index);
                Capture(window, Path.Combine(folder, $"{names[index]}-{appearance}.png"));
            }
            window.Go(0);
            session.Edit(preferences.Presets[1].Scene);
            Capture(window, Path.Combine(folder, $"fade-{appearance}.png"));
            session.TogglePower();
            Capture(window, Path.Combine(folder, $"off-{appearance}.png"));
            session.TogglePower();
            session.Edit(Scene.Default);
            window.Width = 875;
            window.Height = 588;
            Capture(window, Path.Combine(folder, $"compact-{appearance}.png"));
            window.Width = 1100;
            window.Height = 748;
            Capture(window, Path.Combine(folder, $"desktop-{appearance}.png"));
            window.Width = 1340;
            window.Height = 865;
            Capture(window, Path.Combine(folder, $"large-{appearance}.png"));
            window.ClosePanel();
            session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            WithConnectedDevices(appearance, (window, view) =>
            {
                Capture(window, Path.Combine(folder, $"sdk-{appearance}.png"));
                var devices = (DevicesPage)window.ActivePage;
                var board = new Inventory("ASUS", [], [], true) { SavedAura = AuraPreset.Dark };
                devices.ApplyInventory(board);
                Capture(window, Path.Combine(folder, $"aura-recovery-{appearance}.png"));
                window.Width = 875;
                window.Height = 588;
                Capture(window, Path.Combine(folder, $"aura-recovery-compact-{appearance}.png"));
                devices.ApplyInventory(null);
                Capture(window, Path.Combine(folder, $"sdk-compact-{appearance}.png"));
                ShowEmptyMsi(window, view);
                Capture(window, Path.Combine(folder, $"msi-setup-{appearance}.png"));
                devices.ApplyInventory(new Inventory("MPG B850 EDGE TI WIFI (MS-7E62)", [], [], false)
                    .WithUsb([@"\\?\HID#VID_0DB0&PID_0076#board", @"\\?\HID#VID_1038&PID_1838&MI_03#mouse"], []));
                view.Receive(new(PanelOp.Devices)
                {
                    Devices = new(ConnectionState.Ready, "OpenRGB SDK v6",
                        [new LightDevice("sdk-mouse", "Aerox 3 Wireless", "SteelSeries", 3, DeviceClass.Mouse)
                            { SteelSeriesProduct = 0x1838 }])
                    {
                        Sources = [new(OutputKind.OpenRgb, ConnectionState.Ready, "", 1, 0, 6)]
                    }
                });
                Capture(window, Path.Combine(folder, $"receiver-{appearance}.png"));
                window.Width = 1100;
                window.Height = 760;
                ShowNative(view, devices);
                Capture(window, Path.Combine(folder, $"native-{appearance}.png"));
                window.Width = 875;
                window.Height = 588;
                Capture(window, Path.Combine(folder, $"native-compact-{appearance}.png"));
                Checks.ShowUsbPanel(devices, view);
                Capture(window, Path.Combine(folder, $"usb-compact-{appearance}.png"));
                Checks.Find<Button>(devices, "管理直连").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.Width = 1100;
                window.Height = 800;
                Capture(window, Path.Combine(folder, $"usb-{appearance}.png"));
                Checks.Find<Button>(devices, "收起选项").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Checks.Arrange(window, 875, 588);
                Checks.Find<Button>(devices, "连接选项").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Checks.Arrange(window, 875, 588);
                window.Scroller.ScrollToEnd();
                Capture(window, Path.Combine(folder, $"links-{appearance}.png"));
            });
        }
    }

    private static void RenderLog(string sample, string file)
    {
        var parent = new Window { ShowInTaskbar = false, FontFamily = (FontFamily)Application.Current.FindResource("InterfaceFont") };
        try
        {
            // WPF requires a handle for the owner of a dialog. Neither window is shown.
            new WindowInteropHelper(parent).EnsureHandle();
            int refreshes = 0, reads = 0;
            var dialog = DevicesPage.LogPrompt(parent, sample,
                () => Task.FromResult(sample + " " + ++refreshes), _ => { }, out var viewer,
                () => Task.FromResult("Optional hardware IDs " + ++reads));
            try
            {
                var root = (FrameworkElement)dialog.Content;
                var space = new Size(dialog.Width, Math.Min(672, SystemParameters.WorkArea.Height - 28));
                viewer.MaxHeight = space.Height - 276;
                root.Measure(space);
                var size = new Size(space.Width, Math.Ceiling(root.DesiredSize.Height));
                root.Arrange(new Rect(size));
                root.UpdateLayout();
                if (viewer.Text != sample || !viewer.IsReadOnly || viewer.ActualHeight < 100 || viewer.ActualWidth < 300 ||
                    viewer.ExtentHeight <= viewer.ViewportHeight || dialog.Accept.ActualHeight < 25)
                    throw new InvalidOperationException($"Invalid diagnostic viewer {viewer.RenderSize}, {viewer.ExtentHeight}/{viewer.ViewportHeight}");
                var picture = new DrawingVisual();
                using (var canvas = picture.RenderOpen())
                {
                    canvas.DrawRectangle(dialog.Background, null, new Rect(size));
                    canvas.DrawRectangle(new VisualBrush(root) { AutoLayoutContent = false }, null, new Rect(size));
                }
                WriteCapture(picture, file, (int)size.Width, (int)size.Height);
                viewer.ScrollToEnd();
                root.UpdateLayout();
                if (viewer.VerticalOffset <= 0) throw new InvalidOperationException("Diagnostic events cannot scroll into view.");
                var attach = Checks.Find<System.Windows.Controls.CheckBox>(root, "附带适配参数");
                if (attach.IsChecked != false || reads != 0 || refreshes != 0 || viewer.IsUndoEnabled)
                    throw new InvalidOperationException("Extra device values enabled without consent.");
                attach.IsChecked = true;
                if (!viewer.Text.StartsWith("Optional hardware IDs 1") || !viewer.Text.EndsWith(sample + " 1") ||
                    !dialog.Accept.IsEnabled || !attach.IsEnabled)
                    throw new InvalidOperationException("Expanded diagnostic must refresh both snapshots.");
                attach.IsChecked = false;
                if (viewer.Text != sample + " 1" || reads != 1 || refreshes != 1 || viewer.CanUndo)
                    throw new InvalidOperationException("Unchecking the option must clear extra data without another read.");
                Console.WriteLine($"{Path.GetFileName(file)}: {size}, selectable and scrollable");
            }
            finally { dialog.Close(); }
        }
        finally { parent.Close(); }
    }

    // An offline fixture for the direct routes. Keep the same three separate
    // connectors and two independent memory zones as an actual tray report.
    private static void ShowNative(Session view, DevicesPage page)
    {
        page.ApplyInventory(new("ASUS ROG STRIX X870-A GAMING WIFI S",
            [new("", "", "A2", 16384, 0x22), new("", "", "B2", 16384, 0x22)], [], true));
        LightDevice Dimm(byte address) => new($"ene-{address:x2}", "ENE DRAM", "PawnIO · PIIX4", 8, DeviceClass.Memory)
            { MemoryAddress = address, ControllerFirmware = "AUDA0-E6K5-0101" };
        view.Receive(new(PanelOp.Devices)
        {
            Devices = new(ConnectionState.Ready, "Aura USB  ·  iGame  ·  ENE", [
                new("aura-19AF-4", "主板与 RGB 接口", "ASUS Aura USB", 3, DeviceClass.Motherboard),
                .. Enumerable.Range(0, 3).Select(i => new LightDevice($"aura-19AF-{i}", $"ARGB 接口 {i + 1}",
                    "可寻址灯带 / 风扇", 120, DeviceClass.Strip)),
                new("igame-sample", "iGame GeForce RTX 5080 Ultra W OC", "显卡  ·  NVIDIA 驱动直连", 1, DeviceClass.Graphics),
                Dimm(0x71), Dimm(0x73)])
            {
                Sources = [new(OutputKind.Aura, ConnectionState.Ready, "ASUS Aura USB", 4),
                    new(OutputKind.Colorful, ConnectionState.Ready, "七彩虹 iGame", 1),
                    new(OutputKind.Ene, ConnectionState.Ready, "ENE 内存直连", 2)]
            }
        });
    }

    internal static void ShowEmptyMsi(MainWindow window, Session view)
    {
        var page = (DevicesPage)window.ActivePage;
        var board = new LightDevice("sdk-msi", "MSI Mystic Light", "MSI", 0, DeviceClass.Motherboard)
        {
            UnconfiguredZones = 4,
            Headers = [new(0, 4, "jaf", 0, 0, 240), new(1, 1, "j1", 0, 0, 240),
                new(2, 2, "j2", 0, 0, 240), new(3, 3, "j3", 0, 0, 240)]
        };
        page.ApplyInventory(new("MPG B850 EDGE TI WIFI (MS-7E62)", [], [], false));
        view.Receive(new(PanelOp.Devices)
        {
            Devices = new(ConnectionState.Unavailable, "请填写已连接接口的灯珠数。", [])
            { Skipped = [new(board, "灯口均未启用。请在「设置灯口」选择已连接的接口。")] }
        });
    }

    // Exercise the real tray-to-window contract without opening hardware. This panel
    // receives a fixed inventory and has no running owner to act on its commands.
    internal static void WithConnectedDevices(Appearance appearance, Action<MainWindow, Session> run)
    {
        var id = Guid.NewGuid();
        using var timeout = new CancellationTokenSource(5000);
        using var pipe = PanelWire.Listen(id);
        var pair = Task.Run(async () =>
        {
            var accepting = PanelWire.Accept(pipe, Environment.ProcessId, timeout.Token);
            var client = await PanelWire.Connect(id, Environment.ProcessId, timeout.Token);
            return (client, owner: await accepting);
        }).GetAwaiter().GetResult();
        using var client = pair.client;
        using var owner = pair.owner;
        var preferences = new Preferences { Theme = appearance, Screen = new() { Enabled = true } };
        var headers = Enumerable.Range(1, 3).Select(i => new SdkHeader(i, i, $"zone-{i}", 3 + 120 * (i - 1), 120, 240))
            .ToArray();
        var board = new LightDevice("sdk-board", "ASUS ROG STRIX X870-A GAMING WIFI S", "ASUS", 363, DeviceClass.Motherboard)
        {
            Headers = headers,
            Sections = [new("fixed", "Aura Mainboard", 0, 3), .. headers.Select(h =>
                new LightSection(h.Section, $"Addressable RGB Header {h.Number}", h.First, h.Count))]
        };
        var packet = new PanelPacket(PanelOp.Welcome)
        {
            Settings = preferences, Folder = Path.GetTempPath(),
            State = Automation.Evaluate(preferences, DateTime.Now, TimeSpan.Zero, false),
            Devices = new(ConnectionState.Ready, "OpenRGB", [
                new LightDevice("sdk-first", "ENE DRAM", "ENE", 8, DeviceClass.Memory) { MemoryAddress = 0x71 },
                new LightDevice("sdk-second", "ENE DRAM", "ENE", 8, DeviceClass.Memory) { MemoryAddress = 0x73 },
                new("sdk-gpu", "iGame GeForce RTX 5080 Ultra W OC", "Colorful", 1, DeviceClass.Graphics), board
            ]),
            Screen = new(true, true, "已连接  ·  320 × 240  ·  PM 51", MonitorSample.Example)
        };
        var view = new Session(new PanelClient(client, packet), packet);
        var window = new MainWindow(view) { Width = 1100, Height = 760 };
        try
        {
            window.Go(3);
            run(window, view);
        }
        finally
        {
            window.ClosePanel();
            view.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void Capture(MainWindow window, string output)
    {
        int w = (int)window.Width, h = (int)window.Height;
        Checks.Arrange(window, w, h);
        var root = window.WindowArea;
        var picture = new DrawingVisual();
        using (var ctx = picture.RenderOpen())
        {
            ctx.DrawRectangle(Theme.Get("Shell"), null, new(0, 0, w, h));
            ctx.DrawRectangle(new VisualBrush(root) { AutoLayoutContent = false, Stretch = Stretch.None, AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top }, null, new(0, 0, w, h));
        }
        WriteCapture(picture, output, w, h);
        Console.WriteLine($"{Path.GetFileName(output)}: {w}x{h}, {window.Scroller.ScrollableHeight} scrollable");
    }

    private static void WriteCapture(Visual picture, string output, int w, int h)
    {
        File.WriteAllBytes(output, Png(picture, w, h));
        using var captured = File.OpenRead(output);
        var png = new PngBitmapDecoder(captured, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (png.Frames.Count != 1 || png.Frames[0].PixelWidth != w || png.Frames[0].PixelHeight != h)
            throw new InvalidDataException($"Invalid screenshot for {Path.GetFileName(output)}");
    }
}
