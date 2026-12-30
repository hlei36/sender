using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace SenderExe;

/// <summary>
/// sender 自研 v2 文件通道：基于 Sender v1 的帧约定，加上 DFile 帧头与 AES-128-GCM 逐块加密。
/// 会话密钥由 BLE 协商的 sid 派生，不在线路上传输密钥；旧版无 proto 字段时自动回退 v1 明文流。
/// </summary>
internal static class DFileV2
{
    public const string ProtoName = "dfile";
    public const int ContentChunk = 1422;
    public const byte KindData = 4;
    public const byte KindDoneAck = 7;

    private static readonly byte[] Aad = Encoding.ASCII.GetBytes(new string('A', 64));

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

    public static byte[] BuildDataFrame(ushort fileId, uint seq, ushort transaction,
        ReadOnlySpan<byte> content, ReadOnlySpan<byte> key)
    {
        if (content.Length == 0 || content.Length > ContentChunk)
            throw new ArgumentException("数据块长度非法", nameof(content));
        var plain = new byte[8 + content.Length];
        BinaryPrimitives.WriteUInt16BigEndian(plain.AsSpan(0), fileId);
        BinaryPrimitives.WriteUInt32BigEndian(plain.AsSpan(2), seq);
        BinaryPrimitives.WriteUInt16BigEndian(plain.AsSpan(6), transaction);
        content.CopyTo(plain.AsSpan(8));

        var nonce = new byte[12];
        RandomNumberGenerator.Fill(nonce);
        var ct = new byte[plain.Length];
        var tag = new byte[16];
        using (var gcm = new AesGcm(key, 16))
            gcm.Encrypt(nonce, plain, ct, tag, Aad);

        var payload = new byte[6 + ct.Length + tag.Length + 12];
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(0), fileId);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(2), seq);
        ct.CopyTo(payload.AsSpan(6));
        tag.CopyTo(payload.AsSpan(6 + ct.Length));
        nonce.CopyTo(payload.AsSpan(6 + ct.Length + tag.Length));
        return Packet(KindData, seq == 0 ? (byte)0 : (byte)1, 0, transaction, payload);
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
        => Packet(KindDoneAck, 0, 0, transaction, Array.Empty<byte>());

    private static byte[] Packet(byte kind, byte flags, ushort session, ushort transaction, byte[] payload)
    {
        var packet = new byte[8 + payload.Length];
        packet[0] = kind;
        packet[1] = flags;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), session);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4, 2), transaction);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6, 2), (ushort)payload.Length);
        payload.CopyTo(packet, 8);
        return packet;
    }

    public static async Task<(Header Header, byte[] Payload)?> ReadFrameAsync(
        Stream stream, CancellationToken ct = default)
    {
        var head = new byte[8];
        if (!await ReadExactOrEofAsync(stream, head, ct)) return null;
        if (!Header.TryRead(head, out var fh)) throw new InvalidDataException("DFile 帧头非法");
        var payload = new byte[(int)fh.Size];
        if (!await ReadExactOrEofAsync(stream, payload, ct)) throw new EndOfStreamException("DFile 载荷截断");
        return (fh, payload);
    }

    public static async Task WriteFrameAsync(Stream stream, byte[] frame, CancellationToken ct = default)
    {
        await stream.WriteAsync(frame, ct);
        await stream.FlushAsync(ct);
    }

    private static async Task<bool> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int got = 0;
        while (got < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(got), ct);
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
