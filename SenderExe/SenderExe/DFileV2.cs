using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace SenderExe;

/// <summary>
/// sender 自研 v2 文件通道：基于 Sender v1 的帧约定，加上 DFile 帧头与 AES-128-GCM 逐块加密。
/// 会话密钥由 BLE 协商的 sid 派生，不在线路上传输密钥；旧版无 proto 字段时自动回退 v1 明文流。
/// 传输热路径使用 FrameWriter/FrameReader 复用 AesGcm 与缓冲区，避免每帧重复导入密钥与分配数组。
/// </summary>
internal static class DFileV2
{
    public const string ProtoName = "dfile";
    public const int ContentChunk = 1422;
    public const byte KindData = 4;
    public const byte KindDoneAck = 7;

    // 数据帧最大长度：8(帧头) + 6(fileId+seq) + (8+1422)(密文) + 16(tag) + 12(nonce)
    public const int MaxPayload = 6 + 8 + ContentChunk + 16 + 12;
    public const int MaxFrameLength = 8 + MaxPayload;

    internal static readonly byte[] Aad = Encoding.ASCII.GetBytes(new string('A', 64));

    public static byte[] DeriveKey(string sid)
    {
        if (string.IsNullOrWhiteSpace(sid)) throw new ArgumentException("sid 不能为空", nameof(sid));
        return SHA256.HashData(Encoding.UTF8.GetBytes(sid))[..16];
    }

    /// <summary>8 字节大端帧头 [kind][flags][session][transaction][size]。</summary>
    public readonly record struct Header(byte Kind, byte Flags, ushort Session, ushort Transaction, ushort Size)
    {
        public static bool TryRead(ReadOnlySpan<byte> d, out Header h)
        {
            h = default;
            if (d.Length < 8 || d[0] < 1 || d[0] > 31) return false;
            h = new Header(d[0], d[1],
                BinaryPrimitives.ReadUInt16BigEndian(d.Slice(2, 2)),
                BinaryPrimitives.ReadUInt16BigEndian(d.Slice(4, 2)),
                BinaryPrimitives.ReadUInt16BigEndian(d.Slice(6, 2)));
            return true;
        }
    }

    /// <summary>
    /// 会话级帧编码器：复用 AES-128-GCM 实例、明文/密文/nonce 与输出帧缓冲。
    /// 注意返回的 Buffer 在下次调用时会被覆盖，调用方必须在下一次编码前写出或拷贝内容。
    /// </summary>
    internal sealed class FrameWriter : IDisposable
    {
        private readonly AesGcm _gcm;
        private readonly byte[] _nonce = new byte[12];
        private readonly byte[] _plain = new byte[8 + ContentChunk];
        private readonly byte[] _cipher = new byte[8 + ContentChunk];
        private readonly byte[] _tag = new byte[16];
        private readonly byte[] _frame = new byte[MaxFrameLength];

        public FrameWriter(byte[] key)
        {
            if (key == null || key.Length != 16) throw new ArgumentException("AES-128 密钥长度必须为 16 字节", nameof(key));
            _gcm = new AesGcm(key, 16);
        }

        public byte[] Buffer => _frame;

        public int WriteDataFrame(ushort fileId, uint seq, ushort transaction, ReadOnlySpan<byte> content)
        {
            if (content.Length == 0 || content.Length > ContentChunk)
                throw new ArgumentException("数据块长度非法", nameof(content));
            int plainLen = 8 + content.Length;
            BinaryPrimitives.WriteUInt16BigEndian(_plain.AsSpan(0), fileId);
            BinaryPrimitives.WriteUInt32BigEndian(_plain.AsSpan(2), seq);
            BinaryPrimitives.WriteUInt16BigEndian(_plain.AsSpan(6), transaction);
            content.CopyTo(_plain.AsSpan(8, content.Length));

            RandomNumberGenerator.Fill(_nonce);
            _gcm.Encrypt(_nonce, _plain.AsSpan(0, plainLen), _cipher.AsSpan(0, plainLen), _tag, Aad);

            // 帧头 8 字节
            _frame[0] = KindData;
            _frame[1] = seq == 0 ? (byte)0 : (byte)1;
            BinaryPrimitives.WriteUInt16BigEndian(_frame.AsSpan(2, 2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(_frame.AsSpan(4, 2), transaction);
            int payloadLen = 6 + plainLen + _tag.Length + _nonce.Length;
            BinaryPrimitives.WriteUInt16BigEndian(_frame.AsSpan(6, 2), (ushort)payloadLen);
            // 载荷：fileId(2) seq(4) 密文 标签 nonce
            BinaryPrimitives.WriteUInt16BigEndian(_frame.AsSpan(8, 2), fileId);
            BinaryPrimitives.WriteUInt32BigEndian(_frame.AsSpan(10, 4), seq);
            _cipher.AsSpan(0, plainLen).CopyTo(_frame.AsSpan(14));
            _tag.CopyTo(_frame.AsSpan(14 + plainLen));
            _nonce.CopyTo(_frame.AsSpan(14 + plainLen + _tag.Length));
            return 8 + payloadLen;
        }

        public int WriteDoneFrame(ushort transaction)
        {
            _frame[0] = KindDoneAck;
            _frame[1] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(_frame.AsSpan(2, 2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(_frame.AsSpan(4, 2), transaction);
            BinaryPrimitives.WriteUInt16BigEndian(_frame.AsSpan(6, 2), 0);
            return 8;
        }

        public void Dispose() => _gcm.Dispose();
    }

    /// <summary>会话级帧解码器：复用 AES-128-GCM 实例、载荷与明文缓冲，避免每帧分配。</summary>
    internal sealed class FrameReader : IDisposable
    {
        private readonly AesGcm _gcm;
        private readonly byte[] _head = new byte[8];
        private readonly byte[] _payload = new byte[MaxPayload];
        private readonly byte[] _plain = new byte[8 + ContentChunk];
        private int _contentLength;

        public FrameReader(byte[] key)
        {
            if (key == null || key.Length != 16) throw new ArgumentException("AES-128 密钥长度必须为 16 字节", nameof(key));
            _gcm = new AesGcm(key, 16);
        }

        public Header Header { get; private set; }
        public int PayloadLength { get; private set; }
        public byte[] Payload => _payload;
        public int ContentLength => _contentLength;
        /// <summary>最近一次 DecryptData 的明文字节（仅在下次 DecryptData 前有效）。</summary>
        public ReadOnlyMemory<byte> Content => _plain.AsMemory(8, Math.Max(0, _contentLength));

        public async Task<bool> ReadFrameAsync(Stream stream, CancellationToken ct = default)
        {
            if (!await ReadExactOrEofAsync(stream, _head, ct)) return false;
            if (!Header.TryRead(_head, out var h)) throw new InvalidDataException("DFile 帧头非法");
            if (h.Size > _payload.Length) throw new InvalidDataException("DFile 载荷过长");
            if (h.Size > 0 && !await ReadExactOrEofAsync(stream, _payload.AsMemory(0, h.Size), ct))
                throw new EndOfStreamException("DFile 载荷截断");
            Header = h;
            PayloadLength = h.Size;
            return true;
        }

        /// <summary>解密当前 DATA 帧并校验内层/外层 fileId、seq 一致，返回明文字节数（存入 Content）。</summary>
        public int DecryptData(ushort expectedFileId, uint expectedSeq)
        {
            if (PayloadLength < 6 + 16 + 12) throw new FormatException("数据块过短");
            var payload = _payload.AsSpan(0, PayloadLength);
            ushort fileId = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(0, 2));
            uint seq = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(2, 4));
            int split = PayloadLength - 12;
            var nonce = payload.Slice(split, 12);
            var sealedData = payload.Slice(6, split - 6);
            int ctLen = sealedData.Length - 16;
            if (ctLen < 8 || ctLen > _plain.Length) throw new FormatException("数据块密文长度非法");
            var ct = sealedData[..ctLen];
            var tag = sealedData[ctLen..];
            _gcm.Decrypt(nonce, ct, tag, _plain.AsSpan(0, ctLen), Aad);
            ushort innerId = BinaryPrimitives.ReadUInt16BigEndian(_plain.AsSpan(0, 2));
            uint innerSeq = BinaryPrimitives.ReadUInt32BigEndian(_plain.AsSpan(2, 4));
            if (innerId != fileId || innerSeq != seq) throw new FormatException("数据块头不匹配");
            if (fileId != expectedFileId || seq != expectedSeq) throw new InvalidDataException("DFile 帧序号或文件序号不匹配");
            _contentLength = ctLen - 8;
            return _contentLength;
        }

        public void Dispose() => _gcm.Dispose();
    }

    // ---- 以下静态方法保留给离线自检与旧调用方，内部一次性分配，不用于传输热路径 ----

    public static byte[] BuildDataFrame(ushort fileId, uint seq, ushort transaction,
        ReadOnlySpan<byte> content, ReadOnlySpan<byte> key)
    {
        using var writer = new FrameWriter(key.ToArray());
        int len = writer.WriteDataFrame(fileId, seq, transaction, content);
        return writer.Buffer.AsSpan(0, len).ToArray();
    }

    public static (ushort FileId, uint Seq, byte[] Content) ParseDataFrame(
        ReadOnlySpan<byte> payload, ReadOnlySpan<byte> key)
    {
        if (payload.Length < 6 + 16 + 12) throw new FormatException("数据块过短");
        var fileId = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(0, 2));
        var seq = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(2, 4));
        var split = payload.Length - 12;
        var nonce = payload.Slice(split, 12);
        var sealedData = payload.Slice(6, split - 6);
        var ct = sealedData[..^16];
        var tag = sealedData[^16..];
        var plain = new byte[ct.Length];
        using (var gcm = new AesGcm(key, 16))
            gcm.Decrypt(nonce, ct, tag, plain, Aad);
        if (plain.Length < 8) throw new FormatException("数据块明文过短");
        var innerId = BinaryPrimitives.ReadUInt16BigEndian(plain.AsSpan(0, 2));
        var innerSeq = BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(2, 4));
        if (innerId != fileId || innerSeq != seq) throw new FormatException("数据块头不匹配");
        return (fileId, seq, plain[8..]);
    }

    public static byte[] BuildDoneFrame(ushort transaction)
    {
        var packet = new byte[8];
        packet[0] = KindDoneAck;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4, 2), transaction);
        return packet;
    }

    private static async Task<bool> ReadExactOrEofAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int got = 0;
        while (got < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.Slice(got), ct);
            if (n <= 0)
            {
                if (got == 0) return false;
                throw new EndOfStreamException("流提前结束");
            }
            got += n;
        }
        return true;
    }
}
