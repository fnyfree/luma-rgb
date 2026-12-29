using System.IO;
using Luma.Core;
using Luma.Core.Hardware;
using Luma.Windows.Hardware;
using Luma.Windows.Services;

namespace Luma.DesktopTests;

internal static class ChromaChecks
{
    private static readonly HidShape Valid = new(1, 2, 9, 0, 91);
    private static readonly Rgb Blue = new(0x12, 0x34, 0x56);

    internal sealed class Port(ushort pid) : ChromaOutput.IPort
    {
        public HidShape Shape { get; set; } = Valid;
        public readonly List<byte[]> Requests = [];
        public bool Closed, Reject, ForeverBusy, Busy, WrongCrc, ChangedFirmware, ColorBusy, StaleQuery;
        public int Reads, OldReplies;
        public void CancelFeature() { }
        public void Send(byte[] report)
        {
            if (Closed || !ChromaProtocol.Allowed(report, ChromaProtocol.Find(pid)!.Value))
                throw new Exception("Unexpected feature");
            Requests.Add((byte[])report.Clone());
        }

        public void Read(byte[] reply)
        {
            if (Closed || reply.Length != 91 || reply.Any(b => b != 0)) throw new Exception("Uncleared read");
            Reads++;
            var index = Requests.Count - 1;
            if (OldReplies > 0) { index--; OldReplies--; }
            if (StaleQuery) index = 0;
            Requests[index].CopyTo(reply, 0);
            reply[1] = (byte)(ForeverBusy || Busy || ColorBusy && index > 0 ? 1 : Reject ? 3 : 2);
            Busy = false;
            if (reply[8] == 0x81)
            {
                reply[9] = (byte)(ChangedFirmware ? 2 : 3);
                reply[10] = 19;
                reply[89] = (byte)(ChangedFirmware ? 0x92 : 0x93);
            }
            if (WrongCrc) reply[89] ^= 0x80;
        }

        public void Dispose()
        {
            if (Closed) throw new Exception("Port disposed twice");
            Closed = true;
        }
    }

    private static string PathFor(ushort pid, byte mi) => $@"\\?\HID#VID_1532&PID_{pid:x4}&MI_{mi:X2}#fixture-private";
    internal static ChromaOutput Connect(string[] paths, Func<ushort, Port> open, LightingPort.ChromaScan? scan = null) =>
        ChromaOutput.HandshakeAsync(paths, _ => Valid, (model, _) => open(model.Product), default, scan)
            .GetAwaiter().GetResult();
    private static void Send(ILightOutput output, Rgb color, params string[] muted) =>
        output.ApplyAsync(color, muted, default).AsTask().GetAwaiter().GetResult();

    internal static void DuplicateInventory(Action<bool, string> check)
    {
        List<string> paths = [];
        for (int i = 0; i <= ushort.MaxValue; i++)
            if (ChromaProtocol.Find((ushort)i) is { } model) paths.Add(PathFor(model.Product, model.Interface));
        var scan = new LightingPort.ChromaScan();
        LightingPort.Present(paths.Concat(paths.Select(p => p + "-second")), UsbOwner.Chroma, scan);
        using var duplicates = Connect([.. paths], _ => throw new Exception("Ambiguous Chroma model opened"), scan);
        check(duplicates.Devices.Count == 0 && duplicates.Skipped.Count == 48 &&
            duplicates.Skipped.All(s => s.Cause == SkipCause.DuplicateModel),
            "Chroma guard rejects a missing duplicate across all 48 supported models");

        // Equal total path count. An unrelated collection must not make a
        // stable keyboard ambiguous, even when its other HID interface is unsuitable.
        string key = PathFor(0x0241, 2), input = key + "-input", pad = PathFor(0x0C04, 0);
        LightingPort.Present([key, input, pad, pad + "-second"], UsbOwner.Chroma, scan);
        var keyboard = new Port(0x0241);
        var strip = PathFor(0x0F09, 2);
        using var mixed = ChromaOutput.HandshakeAsync([pad, input, key.ToLowerInvariant(), strip],
            p => p == input || p == strip ? Valid with { Feature = 90 } : Valid,
            (model, _) => model.Product == 0x0241 ? keyboard : throw new Exception("Ambiguous mat opened"), default, scan)
            .GetAwaiter().GetResult();
        Send(mixed, Blue);
        check(mixed.Devices.Count == 1 && mixed.Skipped.Single().Cause == SkipCause.DuplicateModel &&
            keyboard.Requests.Count == 2 && keyboard.Requests[1].AsSpan(15, 3).SequenceEqual(new byte[] { Blue.R, Blue.G, Blue.B }),
            "Chroma guard isolates only the ambiguous model on equal-count collection changes");
    }

    internal static void FirmwareReply(Action<bool, string> check)
    {
        const ushort pid = 0x0241;
        foreach (int repeats in new[] { 1, 4, 5 })
        {
            var port = new Port(pid);
            using var output = Connect([PathFor(pid, 2)], _ => port);
            port.OldReplies = repeats;
            bool failed = false;
            try { Send(output, Blue); }
            catch (OutputIOException e) when (e.Problem == OutputProblem.Protocol) { failed = true; }
            check(port.Requests.Count == 2 && port.Reads == 1 + Math.Min(5, repeats + 1) &&
                (repeats < 5 ? !failed && output.Devices.Single().Command!.Read().Color == Blue : failed && port.Closed),
                $"first Chroma color respects the five-read limit with {repeats} stale firmware replies");
        }
        foreach (bool corrupt in new[] { false, true })
        {
            var bad = new Port(pid);
            using var rejected = Connect([PathFor(pid, 2)], _ => bad);
            bad.OldReplies = 1;
            bad.WrongCrc = corrupt;
            bad.ChangedFirmware = !corrupt;
            try { Send(rejected, Blue); }
            catch (OutputIOException e) when (e.Problem == OutputProblem.Protocol) { }
            check(bad.Closed && bad.Reads == 2, corrupt ? "a damaged firmware echo fails immediately" :
                "an unknown firmware echo with a valid checksum fails immediately");
        }
    }

    internal static void StaleReply(Action<bool, string> check)
    {
        const ushort keyboard = 0x0241;
        var port = new Port(keyboard);
        using var output = Connect([PathFor(keyboard, 2)], _ => port);
        Send(output, Blue);
        var accepted = output.Devices.Single().Command!;
        int before = port.Reads;
        port.OldReplies = 1;
        Send(output, Rgb.Black);
        check(port.Reads == before + 2 && port.Requests.Count == 3 && accepted.Read().Color == Rgb.Black,
            "a stale blue response cannot confirm blackout, a fresh response succeeds without resending");
        // Equal XOR checksums must not make two different RGB values interchangeable.
        var collision = new Rgb(17, 17, 0);
        Send(output, collision);
        before = port.Reads;
        port.OldReplies = 5;
        bool failed = false;
        try { Send(output, Rgb.Black); }
        catch (OutputIOException e) when (e.Problem == OutputProblem.Protocol) { failed = true; }
        check(failed && port.Reads == before + 5 && port.Requests.Count == 5 && port.Closed &&
            port.Requests[^1][89] == port.Requests[^2][89] && accepted.Read().Color == collision,
            "five stale replies with a matching checksum never mark the requested black as confirmed");
        Span<byte> expected = stackalloc byte[ChromaProtocol.Bytes];
        Span<byte> reply = stackalloc byte[ChromaProtocol.Bytes];
        int verified = 0;
        for (int id = 0; id <= ushort.MaxValue; id++)
        {
            if (ChromaProtocol.Find((ushort)id) is not { } model) continue;
            ChromaProtocol.Static(expected, model, Rgb.Black);
            expected.CopyTo(reply);
            reply[1] = 2;
            if (!ChromaProtocol.Complete(reply, expected)) throw new Exception("Fresh black echo rejected");
            // Flip a pair of equal bits so the packet checksum still verifies.
            reply[10] ^= 1;
            reply[11] ^= 1;
            if (ChromaProtocol.Complete(reply, expected)) throw new Exception("Wrong LED echo confirmed");
            ChromaProtocol.Static(reply, model, Blue);
            reply[1] = 2;
            if (ChromaProtocol.Complete(reply, expected)) throw new Exception("Previous RGB confirmed");
            verified++;
        }
        check(verified == 48, "all Chroma model fixtures validate both target LED and RGB, including black");
    }

    internal static void Run(Action<bool, string> check)
    {
        const ushort keyboard = 0x0241, mat = 0x0C04, strip = 0x0F1F;
        string one = PathFor(keyboard, 2), two = PathFor(mat, 0), three = PathFor(strip, 0);
        Span<byte> request = stackalloc byte[91];
        var model = ChromaProtocol.Find(keyboard)!.Value;
        ChromaProtocol.Firmware(request, model);
        check(request[..9].SequenceEqual(Convert.FromHexString("00001F000000020081")) && request[89] == 0x83 &&
            request[9..89].IndexOfAnyExcept((byte)0) < 0, "Chroma sends firmware read alone before enabling RGB");
        ChromaProtocol.Static(request, model, Blue);
        check(request[..18].SequenceEqual(Convert.FromHexString("00001F000000090F02000501000001123456")) &&
            request[18..89].IndexOfAnyExcept((byte)0) < 0 && request[89] == 0x71 && request[90] == 0,
            "Chroma keyboard requests volatile RGB on channel 5 with exact feature size and checksum");
        request[9] = 1;
        request[89] ^= 1;
        check(!ChromaProtocol.Allowed(request, model), "storage writes are forbidden even with a valid packet checksum");

        int known = 0;
        for (int i = 0; i <= ushort.MaxValue; i++)
        {
            if (ChromaProtocol.Find((ushort)i) is not { } item) continue;
            known++;
            string path = PathFor((ushort)i, item.Interface);
            if (!ChromaOutput.Candidate(path) || ChromaOutput.Candidate(PathFor((ushort)i, 1)) ||
                !LampOutput.Claimed(path, UsbOwner.Chroma) || LampOutput.Claimed(path, ~UsbOwner.Chroma) ||
                !ChromaOutput.Suitable(item, Valid) || ChromaOutput.Suitable(item, Valid with { Feature = 90 }) ||
                ChromaOutput.Suitable(item, Valid with { Error = 5 }) || ChromaOutput.Suitable(item, Valid with { Usage = 6 }))
                throw new Exception("Chroma model or collection mismatch");
            ChromaProtocol.Static(request, item, Rgb.Black);
            if (!ChromaProtocol.Allowed(request, item) || request[9] != 0 || request[15..18].IndexOfAnyExcept((byte)0) >= 0)
                throw new Exception("Chroma blackout mismatch");
        }
        check(known == 48 && !ChromaOutput.Candidate(PathFor(0x0C00, 0)) &&
            !ChromaOutput.Candidate(PathFor(0x00A4, 0)), "48 explicit Chroma product/interface combinations, no generic VID fallback");

        var keys = new Port(keyboard) { Busy = true };
        var pad = new Port(mat);
        var leds = new Port(strip) { WrongCrc = true };
        var paths = new[] { one, two, three, PathFor(keyboard, 1), PathFor(0xFFFF, 2) };
        using (var output = Connect(paths, id => id switch { keyboard => keys, mat => pad, strip => leds, _ => throw new Exception() }))
        {
            check(output.Devices.Count == 2 && output.Skipped.Single().Cause == SkipCause.FeatureRejected &&
                keys.Requests.Count == 1 && keys.Reads == 2 && leds.Closed && leds.Requests.Count == 1,
                "busy firmware response is reread without a resend and corrupt firmware is isolated");
            Send(output, Blue);
            Send(output, Blue);
            check(keys.Requests.Count == 2 && pad.Requests.Count == 2 && pad.Requests[1][2] == 0x3F &&
                pad.Requests[1][10] == 0 && pad.Requests[1][89] == 0x74 &&
                output.Devices.All(d => d.Command?.Read().Color == Blue), "different product types share RGB and suppress duplicates");
            Send(output, Blue, output.Devices[0].Id);
            check(keys.Requests.Count == 3 && pad.Requests.Count == 2 && keys.Requests[2].AsSpan(15, 3).IndexOfAnyExcept((byte)0) < 0,
                "muting one Chroma accessory leaves its peer untouched");
            pad.Reject = true;
            Send(output, Rgb.Black);
            check(pad.Closed && !keys.Closed && output.Devices.Count == 1 && output.Skipped.Count == 2,
                "a failed color acknowledgement removes only the affected model");
            keys.ForeverBusy = true;
            int before = keys.Reads;
            try { Send(output, Blue); throw new Exception("unconfirmed color accepted"); }
            catch (OutputIOException ex) when (ex.Problem == OutputProblem.Protocol && ex.Skipped.Count == 3) { }
            check(keys.Reads == before + 5 && keys.Requests.Count == 4 && keys.Closed, "busy color response is bounded to five reads and one write");
        }
        using (var duplicate = Connect([one, one + "2"], _ => throw new Exception("ambiguous device opened")))
            check(duplicate.Skipped.Single().Cause == SkipCause.DuplicateModel && duplicate.Devices.Count == 0,
                "duplicate Chroma interfaces are rejected before opening");
        var changed = new Port(keyboard) { Shape = Valid with { Feature = 90 } };
        using var wrongCollection = Connect([one], _ => changed);
        check(changed.Closed && changed.Requests.Count == 0, "descriptor is rechecked on the live handle before firmware access");
        string text = AdapterReport.WithInterfaces("", UsbInterface.Inspect(paths, _ => Valid, default));
        check(text.Contains("1532:0241") && text.Contains("特征 91") && !text.Contains("MI_01") &&
            !text.Contains("fixture-private") && !text.Contains("1532:FFFF"), "Chroma report drops input collections and instance paths");
    }
}
