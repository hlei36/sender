using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace SenderExe;

internal static class Protocol
{
    public static readonly Guid ServiceUuid = Guid.Parse("7A4E5C30-9D8F-4E2A-B6C1-2F3A4B5C6D7E");
    public static readonly Guid CtrlUuid = Guid.Parse("7A4E5C31-9D8F-4E2A-B6C1-2F3A4B5C6D7E");
    public static readonly Guid NameUuid = Guid.Parse("7A4E5C32-9D8F-4E2A-B6C1-2F3A4B5C6D7E");
    public static readonly Guid CccdUuid = Guid.Parse("00002902-0000-1000-8000-00805F9B34FB");

    public const int TcpPort = 7788;
    public const int IpcPort = 28600; // 避开 Windows 保留端口 7751-7850
    public const int BleChunkPayload = 14; // 23(ATT MTU) - 3(opcode) - 6(header) = 14

    public const string AdvNamePrefix = "SDR-";
    public static string LocalName { get; set; } = AdvNamePrefix + Environment.MachineName;

    /// <summary>本机持久化 8 位唯一编码，跨重启/蓝牙 MAC 轮换保持不变，供双方发现去重。</summary>
    public static string LocalDeviceId { get; } = LoadOrCreateDeviceId();

    private static string LoadOrCreateDeviceId()
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sender");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "device_id.txt");
            if (File.Exists(path))
            {
                string saved = File.ReadAllText(path).Trim().ToUpperInvariant();
                if (saved.Length == 8 && saved.All(Uri.IsHexDigit)) return saved;
            }
            string id = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            File.WriteAllText(path, id);
            return id;
        }
        catch { return Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(); }
    }

    public static byte[] EncodeJson(object obj)
        => JsonSerializer.SerializeToUtf8Bytes(obj, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    public static JsonDocument ParseJson(byte[] utf8) => JsonDocument.Parse(utf8);

    public static string GetString(JsonElement root, string prop, string fallback = "")
        => root.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;

    public static int GetInt(JsonElement root, string prop, int fallback = 0)
        => root.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : fallback;

    public static long GetLong(JsonElement root, string prop, long fallback = 0)
        => root.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : fallback;

    public static bool GetBool(JsonElement root, string prop, bool fallback = false)
        => root.TryGetProperty(prop, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : fallback;

    public static double GetDouble(JsonElement root, string prop, double fallback = 0)
        => root.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : fallback;

    public static List<FileItem> GetFiles(JsonElement root)
    {
        var list = new List<FileItem>();
        if (root.TryGetProperty("files", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                long size = item.TryGetProperty("s", out var sv) && sv.ValueKind == JsonValueKind.Number && sv.TryGetInt64(out var l) ? l : 0;
                list.Add(new FileItem(GetString(item, "n", "未命名文件"), size));
            }
        }
        return list;
    }

    /// <summary>兼容平铺格式 {"t":"wifi","ssid":...} 与嵌套格式 {"wifi":{"ssid":...}}。Port=0 表示旧版未显式指定端口。</summary>
    public static WifiInfo? GetWifi(JsonElement root)
    {
        JsonElement w = root;
        if (root.TryGetProperty("wifi", out var nested) && nested.ValueKind == JsonValueKind.Object)
            w = nested;
        string ssid = GetString(w, "ssid");
        string pass = GetString(w, "pass");
        string ip = GetString(w, "ip");
        int port = GetInt(w, "port", 0);
        if (port < 1 || port > 65535) port = 0;
        if (string.IsNullOrWhiteSpace(ssid) || string.IsNullOrWhiteSpace(ip)) return null;
        return new WifiInfo(ssid, pass, ip, port);
    }

    /// <summary>将整条消息切成 20 字节以内的 BLE 分片。</summary>
    public static List<byte[]> SplitBleMessage(byte[] payload, ushort msgId)
    {
        var packets = new List<byte[]>();
        if (payload.Length == 0) return packets;
        int offset = 0;
        while (offset < payload.Length)
        {
            int len = Math.Min(BleChunkPayload, payload.Length - offset);
            var pkt = new byte[6 + len];
            BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(0, 2), msgId);
            BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(2, 2), (ushort)payload.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(4, 2), (ushort)offset);
            Buffer.BlockCopy(payload, offset, pkt, 6, len);
            packets.Add(pkt);
            offset += len;
        }
        return packets;
    }

    /// <summary>按 msgId 重组 BLE 分片；收齐一条完整消息时回调。</summary>
    public sealed class BleFramer
    {
        private sealed class Entry(byte[] buf, bool[] covered, long createdAt)
        {
            public byte[] Buf = buf;
            public bool[] Covered = covered;
            public int CoveredCount;
            public long CreatedAt = createdAt;
        }

        private const int MaxPending = 16;
        private const long StaleMs = 5000;
        private readonly Dictionary<ushort, Entry> _pending = new();
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        public event Action<byte[]>? MessageComplete;

        public void Feed(ReadOnlySpan<byte> packet)
        {
            if (packet.Length < 6) return;
            ushort id = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(0, 2));
            ushort total = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(2, 2));
            ushort offset = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(4, 2));
            var data = packet.Slice(6);
            if (total == 0 || total > 16384 || offset + data.Length > total) return;

            long now = _clock.ElapsedMilliseconds;
            // 丢弃长时间未收齐或超出数量上限的残留分片，避免丢失尾包后缓冲无限增长
            if (_pending.Count > 0)
            {
                foreach (var key in _pending.Where(kv => now - kv.Value.CreatedAt > StaleMs).Select(kv => kv.Key).ToList())
                    _pending.Remove(key);
            }
            if (!_pending.TryGetValue(id, out var entry) || entry.Buf.Length != total)
            {
                if (entry == null && _pending.Count >= MaxPending)
                {
                    var oldest = _pending.OrderBy(kv => kv.Value.CreatedAt).First().Key;
                    _pending.Remove(oldest);
                }
                entry = new Entry(new byte[total], new bool[total], now);
                _pending[id] = entry;
            }
            data.CopyTo(entry.Buf.AsSpan(offset));
            int added = 0;
            for (int i = offset; i < offset + data.Length; i++)
            {
                if (!entry.Covered[i]) { entry.Covered[i] = true; added++; }
            }
            entry.CoveredCount += added;
            if (entry.CoveredCount >= total)
            {
                _pending.Remove(id);
                MessageComplete?.Invoke(entry.Buf);
            }
        }

        public void Reset() => _pending.Clear();
    }

    /// <summary>逐字节读取以 \n 结尾的 JSON 行并按 UTF-8 解码（避免预读破坏后续二进制数据，也避免中文文件名乱码）。</summary>
    public static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        var one = new byte[1];
        while (true)
        {
            int n = await stream.ReadAsync(one.AsMemory(0, 1), ct);
            if (n == 0) return ms.Length == 0 ? null : DecodeUtf8(ms.ToArray());
            if (one[0] == (byte)'\n') return DecodeUtf8(ms.ToArray());
            if (one[0] != (byte)'\r') ms.WriteByte(one[0]);
            if (ms.Length > 65536) throw new InvalidDataException("控制行过长");
        }
    }

    private static string DecodeUtf8(byte[] bytes)
    {
        string s = Encoding.UTF8.GetString(bytes);
        return s.Length > 0 && s[0] == '﻿' ? s[1..] : s;
    }

    public static async Task WriteLineAsync(Stream stream, string line, CancellationToken ct = default)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    public static async Task WriteJsonAsync(Stream stream, object obj, CancellationToken ct = default)
        => await WriteLineAsync(stream, Encoding.UTF8.GetString(EncodeJson(obj)), ct);

    public static async Task ReadExactlyAsync(Stream stream, byte[] buffer, int count, CancellationToken ct = default)
    {
        int read = 0;
        while (read < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read, count - read), ct);
            if (n == 0) throw new EndOfStreamException("连接提前关闭");
            read += n;
        }
    }
}

public sealed record FileItem(string Name, long Size);
public sealed record WifiInfo(string Ssid, string Pass, string Ip, int Port = 0);

/// <summary>本地诊断日志（写入 %LOCALAPPDATA%\Sender\sender-pc.log），便于定位跨端失败根因。</summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sender", "sender-pc.log");

    public static void Info(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                var fi = new FileInfo(LogPath);
                if (fi.Exists && fi.Length > 2 * 1024 * 1024)
                {
                    string all = File.ReadAllText(LogPath);
                    File.WriteAllText(LogPath, all.Substring(all.Length / 2));
                }
                File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
