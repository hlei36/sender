package com.sender.app

import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.MessageDigest
import java.security.SecureRandom
import javax.crypto.Cipher
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * Sender v2 文件帧：8 字节大端帧头与 AES-128-GCM 逐块加密。
 * 会话密钥由 BLE 协商的 sid 派生（SHA-256 前 16 字节），AAD 为 64 个 ASCII 'A'，
 * 与 Windows 端 DFileV2.cs 字节级对齐；旧版无 proto 字段时回退 v1 明文流。
 */
object DFileCodec {
    const val KIND_DATA: Byte = 4
    const val KIND_DONE_ACK: Byte = 7
    const val CONTENT_CHUNK = 1422
    private val AAD = "A".repeat(64).toByteArray(Charsets.US_ASCII)
    private val RNG = SecureRandom()

    fun deriveKey(sid: String): ByteArray =
        MessageDigest.getInstance("SHA-256").digest(sid.toByteArray(Charsets.UTF_8)).copyOfRange(0, 16)

    fun buildDataFrame(fileId: UShort, seq: UInt, tx: UShort, content: ByteArray, key: ByteArray): ByteArray {
        if (content.isEmpty() || content.size > CONTENT_CHUNK) throw IllegalArgumentException("数据块长度非法")
        val plain = ByteBuffer.allocate(8 + content.size).order(ByteOrder.BIG_ENDIAN)
            .putShort(fileId.toShort())
            .putInt(seq.toInt())
            .putShort(tx.toShort())
            .put(content)
            .array()
        val nonce = ByteArray(12).also { RNG.nextBytes(it) }
        val sealed = gcm(Cipher.ENCRYPT_MODE, key, nonce, plain)
        val payload = ByteBuffer.allocate(6 + sealed.size + 12).order(ByteOrder.BIG_ENDIAN)
            .putShort(fileId.toShort())
            .putInt(seq.toInt())
            .put(sealed)
            .put(nonce)
            .array()
        return packet(KIND_DATA, if (seq == 0.toUInt()) 0 else 1, 0.toUShort(), tx, payload)
    }

    fun parseDataFrame(payload: ByteArray, key: ByteArray): Triple<UShort, UInt, ByteArray> {
        if (payload.size < 6 + 16 + 12) throw IOException("DFile 数据块过短")
        val buf = ByteBuffer.wrap(payload).order(ByteOrder.BIG_ENDIAN)
        val fileId = buf.short.toUShort()
        val seq = buf.int.toUInt()
        val nonce = payload.copyOfRange(payload.size - 12, payload.size)
        val sealed = payload.copyOfRange(6, payload.size - 12)
        val plain = gcm(Cipher.DECRYPT_MODE, key, nonce, sealed)
        if (plain.size < 8) throw IOException("DFile 数据块明文过短")
        val inner = ByteBuffer.wrap(plain).order(ByteOrder.BIG_ENDIAN)
        val innerId = inner.short.toUShort()
        val innerSeq = inner.int.toUInt()
        if (innerId != fileId || innerSeq != seq) throw IOException("DFile 数据块头不匹配")
        return Triple(fileId, seq, plain.copyOfRange(8, plain.size))
    }

    fun buildDoneFrame(tx: UShort): ByteArray = packet(KIND_DONE_ACK, 0, 0.toUShort(), tx, ByteArray(0))

    private fun packet(kind: Byte, flags: Int, session: UShort, tx: UShort, payload: ByteArray): ByteArray {
        val out = ByteBuffer.allocate(8 + payload.size).order(ByteOrder.BIG_ENDIAN)
        out.put(kind)
        out.put(flags.toByte())
        out.putShort(session.toShort())
        out.putShort(tx.toShort())
        out.putShort(payload.size.toShort())
        out.put(payload)
        return out.array()
    }

    private fun gcm(mode: Int, key: ByteArray, nonce: ByteArray, input: ByteArray): ByteArray {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(mode, SecretKeySpec(key, "AES"), GCMParameterSpec(128, nonce))
        cipher.updateAAD(AAD)
        return cipher.doFinal(input)
    }

    /** 读取一帧 DFile：返回 8 字节帧头与载荷；连接正常结束时返回 null。 */
    fun readFrame(input: InputStream): Pair<ByteArray, ByteArray>? {
        val head = ByteArray(8)
        if (!readExact(input, head)) return null
        val size = ByteBuffer.wrap(head, 6, 2).order(ByteOrder.BIG_ENDIAN).short.toUShort().toInt()
        val payload = ByteArray(size)
        if (!readExact(input, payload)) throw IOException("DFile 载荷截断")
        return head to payload
    }

    fun writeFrame(out: OutputStream, frame: ByteArray) {
        out.write(frame)
        out.flush()
    }

    private fun readExact(input: InputStream, buf: ByteArray): Boolean {
        var got = 0
        while (got < buf.size) {
            val n = input.read(buf, got, buf.size - got)
            if (n < 0) {
                if (got == 0) return false
                throw IOException("流提前结束")
            }
            got += n
        }
        return true
    }
}
