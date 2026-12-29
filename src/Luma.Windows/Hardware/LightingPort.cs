using Luma.Core.Hardware;

namespace Luma.Windows.Hardware;

// These controllers are discoverable by public USB model only. Discovery
// cannot by itself authorize a command. Each adapter checks the interface
// again after opening it, then validates a controller-specific reply.
internal static class LightingPort
{
    // Each independent family has exactly one opt-in and one output worker.
    // Motherboard exclusivity and the shared SteelSeries writer are handled separately.
    private static readonly (UsbLighting Flag, OutputKind Kind)[] Families =
    [
        (UsbLighting.Nzxt, OutputKind.Nzxt), (UsbLighting.Polychrome, OutputKind.Polychrome),
        (UsbLighting.Kraken, OutputKind.Kraken),
        (UsbLighting.Corsair, OutputKind.Corsair), (UsbLighting.Chroma, OutputKind.Chroma),
        (UsbLighting.Logitech, OutputKind.Logitech), (UsbLighting.UniHub, OutputKind.UniHub),
        (UsbLighting.Wooting, OutputKind.Wooting), (UsbLighting.Keychron, OutputKind.Keychron)
    ];
    internal static ReadOnlySpan<(UsbLighting Flag, OutputKind Kind)> Independent => Families;

    internal static UsbOwner Owner(UsbModel? model) => model switch
    {
        { Vendor: MysticProtocol.Vendor, Product: MysticProtocol.Product } => UsbOwner.Mystic,
        { Vendor: NzxtProtocol.Vendor, Product: var id } when NzxtProtocol.Kraken(id) => UsbOwner.Kraken,
        { Vendor: NzxtProtocol.Vendor, Product: var id } when NzxtProtocol.Channels(id) != 0 => UsbOwner.Nzxt,
        { Vendor: PolychromeProtocol.Vendor, Product: var id } when PolychromeProtocol.Supported(id) => UsbOwner.Polychrome,
        { Vendor: CorsairProtocol.Vendor, Product: var id } when CorsairProtocol.Ports(id) != 0 => UsbOwner.Corsair,
        { Vendor: 0x1038, Product: var id } when SteelSeriesUsb.Extra(id) => UsbOwner.SteelExtra,
        { Vendor: ChromaProtocol.Vendor, Product: var id } when ChromaProtocol.Find(id) != null => UsbOwner.Chroma,
        { Vendor: LogitechProtocol.Vendor, Product: var id } when LogitechProtocol.Supported(id) => UsbOwner.Logitech,
        { Vendor: UniHubProtocol.Vendor, Product: var id } when UniHubProtocol.Supported(id) => UsbOwner.UniHub,
        { Vendor: WootingProtocol.Vendor, Product: var id } when WootingProtocol.Supported(id) => UsbOwner.Wooting,
        { Vendor: KeychronProtocol.Vendor, Product: var id } when KeychronProtocol.Supported(id) => UsbOwner.Keychron,
        _ => UsbOwner.None
    };

    internal static UsbOwner Requested(Preferences settings, string board)
    {
        UsbOwner allowed = UsbOwner.None;
        if (settings.MysticEnabled && MysticProtocol.PortCount(board) > 0) allowed |= UsbOwner.Mystic;
        if ((settings.DirectUsb & UsbLighting.SteelExtra) != 0) allowed |= UsbOwner.SteelExtra;
        foreach (var entry in Independent)
        {
            if ((settings.DirectUsb & entry.Flag) == 0) continue;
            if (entry.Flag == UsbLighting.UniHub && (!settings.UniFans.Valid || settings.UniFans == default)) continue;
            allowed |= entry.Kind.ClaimedBy();
        }
        return allowed;
    }

    // The router owns inventory. The Chroma writer reads its published path
    // snapshot and shares the retry budget with the router.
    internal sealed class HidInventory
    {
        internal ChromaScan Chroma { get; } = new();
        internal bool Steel { get; private set; }
        internal UsbOwner Extensions { get; private set; }
        private bool _retry;

        // Return whether LampArray exclusions changed. A Chroma-only path change
        // travels separately via Chroma.Revision, even if the owner set is unchanged.
        internal bool Refresh(Preferences settings, string board, bool full, Func<string[]> readPaths)
        {
            if (!full && !_retry) return false;
            _retry = false;
            var before = (Steel, Extensions);
            var requested = Requested(settings, board);
            // A failed list read is not evidence of removal. Keep only previously
            // detected devices that are still authorized by the current settings.
            Steel &= settings.DirectSteelSeries;
            Extensions &= requested;
            if ((requested & UsbOwner.Chroma) == 0) Chroma.Update(null);
            if (settings.DirectSteelSeries || requested != UsbOwner.None)
            {
                try
                {
                    var paths = readPaths();
                    Steel = settings.DirectSteelSeries && paths.Any(SteelOutput.Candidate);
                    if (requested != UsbOwner.None) Extensions = Present(paths, requested, Chroma);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    // Retry once on the next routing check, then wait for normal discovery.
                    _retry = full;
                }
            }
            return before != (Steel, Extensions);
        }
    }

    // Keep HID instance paths local to discovery. The router only needs to know
    // whether the set of eligible collections changed since the last scan.
    internal sealed class ChromaScan
    {
        private volatile string[] _paths = [];
        private int _lost, _retries;
        internal long Revision { get; private set; }
        internal int PathCount => _paths.Length;
        // A missing sibling can return at its old path. Share one bounded
        // retry budget across opening, the firmware query and the first RGB
        // acknowledgement, so a healthy sibling isn't reconnected forever.
        internal void RetryOnScan()
        {
            if (Interlocked.Increment(ref _retries) <= 3) Interlocked.Exchange(ref _lost, 1);
        }

        internal void ResetRetries() => Interlocked.Exchange(ref _retries, 0);

        internal bool WaitForInventory(OutputKind kind, OutputStage stage, Exception error)
        {
            if (kind != OutputKind.Chroma || stage == OutputStage.Conflict) return false;
            // For an empty enumeration the handshake already distinguished
            // transient failures from unsupported or duplicate devices. A
            // transport exception or loss of the last writer needs one ticket.
            if (stage != OutputStage.Enumerate && error is not OutputIOException { Problem: OutputProblem.NoDevices })
                RetryOnScan();
            return true;
        }

        internal bool DiffersFromInventory(List<string>? candidates, out HashSet<ushort>? missingModels)
        {
            missingModels = null;
            var snapshot = _paths;
            if (snapshot.Length == 0 || SortAndMatch(candidates, snapshot)) return false;
            if (candidates == null) return true;

            // A missing collection makes another interface of the same model
            // ambiguous, even if the retry budget is already exhausted.
            foreach (var path in snapshot)
            {
                if (candidates.BinarySearch(path, StringComparer.OrdinalIgnoreCase) < 0 &&
                    UsbModel.Parse(path) is { } usb)
                    (missingModels ??= []).Add(usb.Product);
            }
            return true;
        }

        // Sort only the caller's local list, never the shared snapshot.
        private static bool SortAndMatch(List<string>? matches, string[] snapshot)
        {
            if (matches == null) return snapshot.Length == 0;
            matches.Sort(StringComparer.OrdinalIgnoreCase);
            return snapshot.SequenceEqual(matches, StringComparer.OrdinalIgnoreCase);
        }

        internal void Update(List<string>? matches)
        {
            bool retry = Interlocked.Exchange(ref _lost, 0) != 0;
            if (SortAndMatch(matches, _paths))
            {
                if (!retry || matches == null) return;
            }
            else
            {
                ResetRetries();
                _paths = matches?.ToArray() ?? [];
            }
            Revision++;
        }
    }

    internal static UsbOwner Present(IEnumerable<string> paths, UsbOwner requested, ChromaScan? chroma = null)
    {
        UsbOwner found = UsbOwner.None;
        List<string>? matches = null;
        foreach (var path in paths)
        {
            var owner = Owner(UsbModel.Parse(path)) & requested;
            if (owner == UsbOwner.SteelExtra && !SteelOutput.Candidate(path, false, true)) continue;
            if (owner == UsbOwner.Chroma)
            {
                if (!ChromaOutput.Candidate(path)) continue;
                if (chroma != null) (matches ??= []).Add(path);
            }
            if (owner == UsbOwner.UniHub && UsbInterface.InterfaceNumber(path) != HidProfile.UniHub.Interface) continue;
            found |= owner;
            if (found == requested && (chroma == null || (requested & UsbOwner.Chroma) == 0)) break;
        }
        chroma?.Update(matches);
        return found;
    }

    internal static (ushort Product, FileStream Stream) Open(UsbOwner owner, Func<HidShape, bool> suitable,
        CancellationToken token)
    {
        if (owner is not (UsbOwner.Nzxt or UsbOwner.Kraken or UsbOwner.Corsair or UsbOwner.Polychrome or UsbOwner.Logitech
            or UsbOwner.UniHub or UsbOwner.Wooting or UsbOwner.Keychron))
            throw new ArgumentOutOfRangeException(nameof(owner));
        string? selected = null;
        ushort product = 0;
        foreach (var path in AuraHid.PresentPaths())
        {
            token.ThrowIfCancellationRequested();
            if (UsbModel.Parse(path) is not { } usb || Owner(usb) != owner) continue;
            if (owner == UsbOwner.UniHub && UsbInterface.InterfaceNumber(path) != HidProfile.UniHub.Interface) continue;
            var shape = AuraHid.Shape(path);
            if (shape.Error != 0) throw new DeviceBusyException("灯光控制器接口正忙，请先退出原厂灯控。");
            if (!suitable(shape)) continue;
            if (selected != null)
                throw new OutputIOException(OutputProblem.Protocol, "检测到多个匹配的灯光控制器，已暂停直连。");
            selected = path;
            product = usb.Product;
        }
        if (selected == null) throw new OutputIOException(OutputProblem.NoDevices, "没有匹配的 USB 灯光接口。");
        token.ThrowIfCancellationRequested();
        var access = owner == UsbOwner.UniHub ? FileAccess.Write : FileAccess.ReadWrite;
        // VIA shares an endpoint with remapping utilities. Never interleave
        // its replies with a competing browser or vendor connection.
        var sharing = owner == UsbOwner.Keychron ? FileShare.None : FileShare.ReadWrite;
        var file = File.OpenHandle(selected, FileMode.Open, access, sharing, FileOptions.Asynchronous);
        try
        {
            if (!suitable(AuraHid.Metadata(file)) || !AuraHid.AcceptsRgbReports(file, owner))
                throw new OutputIOException(OutputProblem.Protocol, "USB 灯光接口信息已变化，请重新连接。");
            return (product, new FileStream(file, access, 1, isAsync: true));
        }
        catch { file.Dispose(); throw; }
    }
}
