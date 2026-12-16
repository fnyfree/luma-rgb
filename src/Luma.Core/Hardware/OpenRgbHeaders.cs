using System.Buffers.Binary;

namespace Luma.Core.Hardware;

/// <summary>A change proposed against a specific, previously displayed connector.</summary>
public readonly record struct HeaderLength(int Zone, int Number, int Before, int After);

// The SDK 6 descriptor must match every zone in order, even the fixed zones
// (Number = 0) that are never offered as resize targets.
internal readonly record struct SdkZoneSpec(string Name, int Number, int Maximum)
{
    internal bool Matches(string name, uint type, uint minimum, uint maximum, uint actual, uint flags)
    {
        if (Name != name || maximum != Maximum) return false;
        if (Number == 0) return type == 0 && flags == 0 && minimum == maximum && actual == maximum;
        const uint linearFlags = 62, configuredSize = 1 << 12;
        return Number is >= 1 and <= 4 && type == 1 && minimum == 0 && actual <= maximum &&
            actual <= 240 && (flags & ~configuredSize) == linearFlags &&
            (actual == 0 || (flags & configuredSize) != 0);
    }
}

public sealed partial class OpenRgbOutput
{
    // For presenting the conservative scan default even if PnP is unavailable.
    // A model name alone never enables header editing or a device write.
    public static bool HasCommonMsiLayout(string board) =>
        MsiHeaders.CommonModel(board, 4) || MsiHeaders.CommonModel(board, 5);

    // A one-shot connection may receive a ConfigureZone notification before its ACK.
    // A normal lighting connection must always be invalidated by that notification.
    private volatile Endpoint? _resizeTarget;

    // All-zero boards can be configured but cannot receive a frame or
    // count as a connected light. Keep them out of the output path entirely.
    private readonly List<Endpoint> _inactiveBoards = [];

    public static bool MatchesHeaders(LightDevice board, HeaderLength[] lengths)
    {
        if (board.Category != DeviceClass.Motherboard || board.Headers.Length is < 1 or > 4 ||
            board.Headers.Length != lengths.Length) return false;
        for (int i = 0; i < lengths.Length; i++)
        {
            var header = board.Headers[i];
            var length = lengths[i];
            if (header.Zone != length.Zone || header.Number != length.Number || header.Count != length.Before ||
                length.After is < 0 or > 240 || length.After > header.Maximum) return false;
        }
        return true;
    }

    /// <summary>
    /// Only requested from the connector dialog. ResizeZone saves the OpenRGB software layout.
    /// Disconnect the regular owner before calling. Never resize at discovery or profile import.
    /// </summary>
    public static async Task SetHeaderLengthsAsync(int port, string deviceId, HeaderLength[] lengths,
        CancellationToken cancellation, string? localBoard = null)
    {
        if (lengths.Length is < 1 or > 4 || string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("请选择需要设置的 ARGB 接口。");
        var pending = lengths.ToArray();
        int? fixedCount = null;
        while (true)
        {
            using var client = await ConnectAsync(port, cancellation, localBoard: localBoard).ConfigureAwait(false);
            var board = client._endpoints.FirstOrDefault(e => e.Info.Id == deviceId)
                ?? client._inactiveBoards.FirstOrDefault(e => e.Info.Id == deviceId);
            if (client.Version != 6 || board == null || !MatchesHeaders(board.Info, pending))
                throw new IOException("主板或接口长度已变动，请刷新后重新设置。");
            int other = board.Info.LedCount - board.Info.Headers.Sum(h => h.Count);
            if (fixedCount.HasValue && fixedCount != other)
                throw new IOException("主板其他灯区已变动，请检查当前设备。");
            fixedCount = other;
            int next = Array.FindIndex(pending, item => item.Before != item.After);
            if (next < 0) return;

            var change = pending[next];
            var payload = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(payload, change.Zone);
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4), change.After);
            client._resizeTarget = board;
            if (!client.IsAvailable) throw new IOException("主板连接已更改，请稍后重试。");
            client.BeginRequest(1);
            await client.SendAsync(board.Index, 1000, payload, cancellation).ConfigureAwait(false);
            await client.AckAsync(board.Index, 1000, cancellation).ConfigureAwait(false);
            // An ACK alone doesn't prove this board applied the size. Read back the full
            // connector list on a new connection before writing another zone or reporting success.
            pending[next] = change with { Before = change.After };
        }
    }
}
