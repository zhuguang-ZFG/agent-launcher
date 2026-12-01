using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentLauncher.Core;

// 画面管道的线上格式：4 字节小端长度 + UTF-8 JSON。长度不在 1..524288 之间时调用方直接断开，不解析正文。
// 快照里的格子数组用「行程 + 打包格子」的 base64 承载：普通 16 色格子 4 字节（码点 21 位、宽度 2 位、
// 加粗 1 位、前景 4 位、背景 4 位）；含 256 色/真彩色/富样式的格子以宽度逃逸值 3 附带紧凑扩展字节。
public static class TerminalWire
{
    public const int MaxPayload = 524288;
    public const string SnapshotKind = "snapshot";
    public const string InputKind = "input";
    public const string ResizeKind = "resize";
    public const string ReadKind = "read";
    public const string ReadbackKind = "readback";
    public const int MaxCells = TerminalScreen.MaxColumns * TerminalScreen.MaxRows;

    public static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter(), new TerminalCellArrayConverter() }
    };

    private sealed record SnapshotFrame(string Kind, TerminalSnapshot Snapshot);
    private sealed record InputFrame(string Kind, string Base64);
    private sealed record ResizeFrame(string Kind, int Columns, int Rows);
    private sealed record ReadFrame(string Kind, TerminalReadRequest Request);
    private sealed record ReadbackFrame(string Kind, TerminalReadback Readback);

    public static byte[] EncodeRead(TerminalReadRequest request) => JsonSerializer.SerializeToUtf8Bytes(new ReadFrame(ReadKind, request), Json);
    public static byte[] EncodeReadback(TerminalReadback readback) => JsonSerializer.SerializeToUtf8Bytes(new ReadbackFrame(ReadbackKind, readback), Json);

    public static byte[] EncodeSnapshot(TerminalSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new SnapshotFrame(SnapshotKind, snapshot), Json);
        if (payload.Length > MaxPayload) throw new InvalidOperationException("快照超过帧上限，未发送。");
        return payload;
    }

    public static byte[] EncodeInput(ReadOnlySpan<byte> bytes) =>
        JsonSerializer.SerializeToUtf8Bytes(new InputFrame(InputKind, Convert.ToBase64String(bytes)), Json);

    // 尺寸变化在 UI 侧合并，Worker 收到后只做一次 ResizePseudoConsole。
    public static byte[] EncodeResize(int columns, int rows) =>
        JsonSerializer.SerializeToUtf8Bytes(new ResizeFrame(ResizeKind, columns, rows), Json);

    public static TerminalMessage? Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length is < 1 or > MaxPayload) return null;
        try
        {
            using var document = JsonDocument.Parse(payload.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Kind", out var kind) || kind.ValueKind != JsonValueKind.String) return null;
            switch (kind.GetString())
            {
                case ReadKind:
                    var request = root.TryGetProperty("Request", out var requestValue) ? requestValue.Deserialize<TerminalReadRequest>(Json) : null;
                    return request is { IsWellFormed: true } ? new TerminalMessage(ReadKind, null, null, Request: request) : null;
                case ReadbackKind:
                    var readback = root.TryGetProperty("Readback", out var readbackValue) ? readbackValue.Deserialize<TerminalReadback>(Json) : null;
                    return readback is { IsWellFormed: true } ? new TerminalMessage(ReadbackKind, null, null, Readback: readback) : null;
                case SnapshotKind:
                    var snapshot = root.TryGetProperty("Snapshot", out var value) ? value.Deserialize<TerminalSnapshot>(Json) : null;
                    return snapshot is null ? null : new TerminalMessage(SnapshotKind, snapshot, null);
                case InputKind:
                    if (!root.TryGetProperty("Base64", out var encoded) || encoded.ValueKind != JsonValueKind.String) return null;
                    var bytes = Convert.FromBase64String(encoded.GetString() ?? "");
                    return new TerminalMessage(InputKind, null, bytes);
                case ResizeKind:
                    if (!root.TryGetProperty("Columns", out var columns) || !root.TryGetProperty("Rows", out var rows)) return null;
                    if (columns.ValueKind != JsonValueKind.Number || rows.ValueKind != JsonValueKind.Number) return null;
                    if (!columns.TryGetInt32(out var columnCount) || !rows.TryGetInt32(out var rowCount)) return null;
                    return new TerminalMessage(ResizeKind, null, null, columnCount, rowCount);
                default:
                    return null;
            }
        }
        catch (Exception error) when (error is JsonException or FormatException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // 4 字节小端长度前缀。payload 为空或超过上限时拒绝发送。
    public static byte[] Frame(ReadOnlySpan<byte> payload)
    {
        if (payload.Length is < 1 or > MaxPayload) throw new ArgumentOutOfRangeException(nameof(payload), "帧长度超出协议边界。");
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
        payload.CopyTo(frame.AsSpan(4));
        return frame;
    }

    public static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken cancellation)
    {
        var header = new byte[4];
        if (!await ReadExactlyAsync(stream, header, cancellation)) return null;
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > MaxPayload) return null;
        var payload = new byte[length];
        return await ReadExactlyAsync(stream, payload, cancellation) ? payload : null;
    }

    private static async Task<bool> ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellation)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer[read..], cancellation);
            if (count == 0) return false;
            read += count;
        }
        return true;
    }
}

public sealed record TerminalMessage(string Kind, TerminalSnapshot? Snapshot, byte[]? Input, int? Columns = null, int? Rows = null,
    TerminalReadRequest? Request = null, TerminalReadback? Readback = null);

public sealed class TerminalCellArrayConverter : JsonConverter<TerminalCell[]>
{
    public override TerminalCell[] Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String) throw new JsonException("格子数组必须是 base64 字符串。");
        var text = reader.GetString() ?? "";
        byte[] payload;
        try { payload = Convert.FromBase64String(text); }
        catch (FormatException) { throw new JsonException("格子数组不是合法 base64。"); }
        var cells = new List<TerminalCell>(Math.Min(TerminalWire.MaxCells, payload.Length));
        var offset = 0;
        while (offset < payload.Length)
        {
            var count = ReadVarint(payload, ref offset);
            if (count < 1 || cells.Count + count > TerminalWire.MaxCells) throw new JsonException("格子行程超出边界。");
            if (offset + 4 > payload.Length) throw new JsonException("格子行程被截断。");
            var packed = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(offset, 4));
            offset += 4;
            var cell = Unpack(packed, payload, ref offset);
            for (var i = 0; i < count; i++) cells.Add(cell);
        }
        return [.. cells];
    }

    public override void Write(Utf8JsonWriter writer, TerminalCell[] value, JsonSerializerOptions options)
    {
        var buffer = new List<byte>(Math.Max(8, value.Length * 4));
        var index = 0;
        while (index < value.Length)
        {
            var current = value[index];
            var run = 1;
            while (index + run < value.Length && value[index + run] == current) run++;
            WriteVarint(buffer, run);
            WriteCell(buffer, current);
            index += run;
        }
        writer.WriteStringValue(Convert.ToBase64String(buffer.ToArray()));
    }

    private static void WriteCell(List<byte> buffer, TerminalCell cell)
    {
        var extended = cell.ForegroundColor != 0 || cell.BackgroundColor != 0 || cell.Style != 0;
        var widthTag = extended ? 3u : (uint)(cell.Width & 0x3);
        var packed = (uint)(cell.Codepoint & 0x1FFFFF) |
            (widthTag << 21) |
            (cell.Bold ? 1u << 23 : 0u) |
            ((uint)(cell.Foreground & 0xF) << 24) |
            ((uint)(cell.Background & 0xF) << 28);
        buffer.Add((byte)packed);
        buffer.Add((byte)(packed >> 8));
        buffer.Add((byte)(packed >> 16));
        buffer.Add((byte)(packed >> 24));
        if (!extended) return;
        var fgKind = (int)((cell.ForegroundColor >> 24) & 0x3);
        var bgKind = (int)((cell.BackgroundColor >> 24) & 0x3);
        var hasStyle = (cell.Style & TerminalStyle.Mask) != 0;
        buffer.Add((byte)((cell.Width & 0x3) | (fgKind << 2) | (bgKind << 4) | (hasStyle ? 0x40 : 0)));
        if (hasStyle) buffer.Add((byte)(cell.Style & TerminalStyle.Mask));
        WriteColor(buffer, fgKind, cell.ForegroundColor);
        WriteColor(buffer, bgKind, cell.BackgroundColor);
    }

    private static void WriteColor(List<byte> buffer, int kind, uint color)
    {
        if (kind == 1) buffer.Add((byte)color);
        else if (kind == 2)
        {
            buffer.Add((byte)(color >> 16));
            buffer.Add((byte)(color >> 8));
            buffer.Add((byte)color);
        }
    }

    private static TerminalCell Unpack(uint packed, byte[] payload, ref int offset)
    {
        var codepoint = (int)(packed & 0x1FFFFF);
        var width = (int)((packed >> 21) & 0x3);
        var bold = (packed & (1u << 23)) != 0;
        var fg = (byte)((packed >> 24) & 0xF);
        var bg = (byte)((packed >> 28) & 0xF);
        if (width != 3) return new TerminalCell(codepoint, width, fg, bg, bold);
        if (offset >= payload.Length) throw new JsonException("扩展格子头被截断。");
        var header = payload[offset++];
        if ((header & 0x80) != 0) throw new JsonException("扩展格子保留位无效。");
        var realWidth = header & 0x3;
        if (realWidth > 2) throw new JsonException("扩展格子宽度无效。");
        var fgKind = (header >> 2) & 0x3;
        var bgKind = (header >> 4) & 0x3;
        if (fgKind > 2 || bgKind > 2) throw new JsonException("扩展颜色类型无效。");
        byte style = 0;
        if ((header & 0x40) != 0)
        {
            if (offset >= payload.Length) throw new JsonException("扩展样式被截断。");
            style = payload[offset++];
            if ((style & ~TerminalStyle.Mask) != 0) throw new JsonException("扩展样式位无效。");
        }
        var fgColor = ReadColor(fgKind, payload, ref offset);
        var bgColor = ReadColor(bgKind, payload, ref offset);
        return new TerminalCell(codepoint, realWidth, fg, bg, bold, fgColor, bgColor, style);
    }

    private static uint ReadColor(int kind, byte[] payload, ref int offset)
    {
        if (kind == 0) return 0;
        if (kind == 1)
        {
            if (offset >= payload.Length) throw new JsonException("256色索引被截断。");
            return TerminalColor.FromIndex256(payload[offset++]);
        }
        if (offset + 3 > payload.Length) throw new JsonException("真彩色字节被截断。");
        var color = TerminalColor.FromRgb(payload[offset], payload[offset + 1], payload[offset + 2]);
        offset += 3;
        return color;
    }

    private static void WriteVarint(List<byte> buffer, int value)
    {
        var remainder = (uint)value;
        while (remainder >= 0x80)
        {
            buffer.Add((byte)(remainder | 0x80));
            remainder >>= 7;
        }
        buffer.Add((byte)remainder);
    }

    private static int ReadVarint(byte[] payload, ref int offset)
    {
        var value = 0;
        var shift = 0;
        while (true)
        {
            if (offset >= payload.Length || shift > 21) throw new JsonException("格子行程不是合法变长整数。");
            var current = payload[offset++];
            value |= (current & 0x7F) << shift;
            if ((current & 0x80) == 0) return value;
            shift += 7;
        }
    }
}
