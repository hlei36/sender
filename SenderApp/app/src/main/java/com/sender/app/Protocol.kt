package com.sender.app

import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.UUID

object Protocol {
    val SERVICE_UUID: UUID = UUID.fromString("7A4E5C30-9D8F-4E2A-B6C1-2F3A4B5C6D7E")
    val CTRL_UUID: UUID = UUID.fromString("7A4E5C31-9D8F-4E2A-B6C1-2F3A4B5C6D7E")
    val NAME_UUID: UUID = UUID.fromString("7A4E5C32-9D8F-4E2A-B6C1-2F3A4B5C6D7E")
    val CCCD_UUID: UUID = UUID.fromString("00002902-0000-1000-8000-00805F9B34FB")

    const val TCP_PORT = 7788
    const val BLE_CHUNK_PAYLOAD = 14

    data class FileItem(val n: String, val s: Long)
    /** port = 0 表示对方未显式给出端口（旧版兼容，默认 7788）。 */
    data class WifiInfo(val ssid: String, val pass: String, val ip: String, val port: Int = 0)

    fun obj(block: JSONObject.() -> Unit): JSONObject = JSONObject().apply(block)

    fun filesFrom(json: JSONObject): List<FileItem> {
        val arr = json.optJSONArray("files") ?: return emptyList()
        val result = mutableListOf<FileItem>()
        for (i in 0 until arr.length()) {
            val o = arr.optJSONObject(i) ?: continue
            result.add(FileItem(o.optString("n", "未命名文件"), o.optLong("s", 0)))
        }
        return result
    }

    fun wifiFrom(json: JSONObject): WifiInfo? {
        val w = json.optJSONObject("wifi") ?: json
        val ssid = w.optString("ssid", "")
        val ip = w.optString("ip", "")
        if (ssid.isEmpty() || ip.isEmpty()) return null
        val rawPort = w.optInt("port", 0)
        val port = if (rawPort in 1..65535) rawPort else 0
        return WifiInfo(ssid, w.optString("pass", ""), ip, port)
    }

    /** 切成 ≤20 字节的 BLE 分片，与 Windows 端格式完全一致。 */
    fun splitBleMessage(payload: ByteArray, msgId: Int): List<ByteArray> {
        val packets = mutableListOf<ByteArray>()
        var offset = 0
        while (offset < payload.size) {
            val len = minOf(BLE_CHUNK_PAYLOAD, payload.size - offset)
            val buf = ByteBuffer.allocate(6 + len).order(ByteOrder.LITTLE_ENDIAN)
            buf.putShort(msgId.toShort())
            buf.putShort(payload.size.toShort())
            buf.putShort(offset.toShort())
            buf.put(payload, offset, len)
            packets.add(buf.array())
            offset += len
        }
        return packets
    }

    class BleFramer(private val onComplete: (ByteArray) -> Unit) {
        private data class Entry(val data: ByteArray, val covered: BooleanArray, var coveredCount: Int)
        private val pending = HashMap<Int, Entry>()

        @Synchronized
        fun feed(packet: ByteArray) {
            if (packet.size < 6) return
            val buf = ByteBuffer.wrap(packet).order(ByteOrder.LITTLE_ENDIAN)
            val id = buf.short.toInt() and 0xFFFF
            val total = buf.short.toInt() and 0xFFFF
            val offset = buf.short.toInt() and 0xFFFF
            val data = ByteArray(packet.size - 6)
            System.arraycopy(packet, 6, data, 0, data.size)
            if (total == 0 || total > 16384 || offset + data.size > total) return

            var entry = pending[id]
            if (entry == null || entry.data.size != total) {
                entry = Entry(ByteArray(total), BooleanArray(total), 0)
                pending[id] = entry
            }
            System.arraycopy(data, 0, entry.data, offset, data.size)
            var added = 0
            for (i in offset until offset + data.size) {
                if (!entry.covered[i]) { entry.covered[i] = true; added++ }
            }
            entry.coveredCount += added
            if (entry.coveredCount >= total) {
                pending.remove(id)
                onComplete(entry.data)
            }
        }

        @Synchronized
        fun reset() = pending.clear()
    }

    fun readLineExact(input: InputStream): String? {
        val out = ByteArrayOutputStream()
        while (true) {
            val b = input.read()
            if (b < 0) return if (out.size() == 0) null else String(out.toByteArray(), Charsets.UTF_8)
            if (b == '\n'.code) return String(out.toByteArray(), Charsets.UTF_8)
            if (b != '\r'.code) out.write(b)
            if (out.size() > 8192) throw java.io.IOException("控制行过长")
        }
    }

    fun writeLineExact(output: OutputStream, line: String) {
        output.write((line + "\n").toByteArray(Charsets.UTF_8))
        output.flush()
    }

    fun writeJsonLine(output: OutputStream, json: JSONObject) = writeLineExact(output, json.toString())

    fun readFully(input: InputStream, buffer: ByteArray, count: Int) {
        var read = 0
        while (read < count) {
            val n = input.read(buffer, read, count - read)
            if (n < 0) throw java.io.IOException("连接提前关闭")
            read += n
        }
    }
}

/** 手机端本地诊断日志（保存到应用内部目录 files/sender-android.log）。 */
object DbgLog {
    private val lock = Any()
    private val file: java.io.File?
        get() = try {
            java.io.File(com.sender.app.SenderApp.instance.filesDir, "sender-android.log")
        } catch (_: Exception) { null }

    fun log(msg: String) {
        try {
            synchronized(lock) {
                val f = file ?: return
                if (f.exists() && f.length() > 2 * 1024 * 1024) f.writeText("")
                f.appendText("[${java.text.SimpleDateFormat("MM-dd HH:mm:ss.SSS", java.util.Locale.US).format(java.util.Date())}] $msg\n")
            }
        } catch (_: Exception) { }
    }
}
