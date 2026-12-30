package com.sender.app

import android.content.ContentValues
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import android.webkit.MimeTypeMap
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.BindException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketException
import java.net.SocketTimeoutException
import java.util.Locale
import java.util.concurrent.TimeoutException

data class LocalFile(val name: String, val size: Long, val file: File)

object TransferManager {
    @Volatile private var activeServer: ServerSocket? = null
    @Volatile private var activeSocket: Socket? = null
    @Volatile var stallDetected = false

    /** 连续 25 秒无收发进展时主动关闭底层 socket，防止 Wi-Fi Direct 链路停滞令双端永久挂起。 */
    private class StallGuard(private val onStall: () -> Unit) : AutoCloseable {
        @Volatile private var stopped = false
        private val lastTick = java.util.concurrent.atomic.AtomicLong(System.currentTimeMillis())
        private val worker = Thread {
            while (!stopped) {
                try { Thread.sleep(3000) } catch (_: InterruptedException) { break }
                if (stopped) break
                if (System.currentTimeMillis() - lastTick.get() > 25000) {
                    DbgLog.log("传输停滞超过 25 秒，主动断开连接")
                    stallDetected = true
                    stopped = true
                    onStall()
                    break
                }
            }
        }.apply { isDaemon = true; start() }

        fun touch() { lastTick.set(System.currentTimeMillis()) }
        override fun close() { stopped = true; try { worker.interrupt() } catch (_: Exception) { } }
    }

    /** 将多个 DFile 帧合并成一次 socket 写入（线路帧格式不变），减少 Wi-Fi Direct 小包数量。 */
    private class FrameBatchWriter(private val out: OutputStream) {
        private val buf = ByteArrayOutputStream(16 * 1024)
        fun write(frame: ByteArray) {
            buf.write(frame)
            if (buf.size() >= 16 * 1024) flush()
        }
        fun flush() {
            if (buf.size() == 0) return
            out.write(buf.toByteArray())
            out.flush()
            buf.reset()
        }
    }

    /** 取消会话时立即关闭底层 socket，避免 accept/read/write 阻塞到 45 秒超时。 */
    fun closeAllConnections() {
        try { activeSocket?.close() } catch (_: Exception) { }
        activeSocket = null
        closeActiveServer()
    }

    /** 提前在手机 Wi-Fi Direct IP 上开放 TCP 服务，并把实际监听端口通过 wifi 消息告知电脑。 */
    fun openServer(localGoIp: String, preferredPort: Int = Protocol.TCP_PORT): ServerSocket {
        closeActiveServer()
        val addr = InetAddress.getByName(localGoIp)
        val server = try {
            ServerSocket().apply {
                reuseAddress = true
                bind(InetSocketAddress(addr, preferredPort), 4)
            }
        } catch (e: BindException) {
            DbgLog.log("端口 $preferredPort 被占用，改用系统分配空闲端口: ${e.message}")
            ServerSocket().apply {
                reuseAddress = true
                bind(InetSocketAddress(addr, 0), 4)
            }
        }
        server.soTimeout = 60000
        activeServer = server
        DbgLog.log("手机 TCP 服务已监听 ${localGoIp}:${server.localPort}")
        return server
    }

    fun closeActiveServer() {
        try { activeServer?.close() } catch (_: Exception) { }
        activeServer = null
    }

    /** 新版 p2c：电脑作为 TCP 客户端连入手机开放的服务端口，连上后先收 ready 行再推送文件。 */
    fun receiveReadyAndSendFiles(
        server: ServerSocket, files: List<LocalFile>,
        onProgress: (Double) -> Unit, cancelled: () -> Boolean, sid: String = ""
    ): Int {
        val socket = try {
            server.accept()
        } catch (e: SocketTimeoutException) {
            throw TimeoutException("等待电脑连接超时")
        }
        activeSocket = socket
        try {
            socket.use {
                it.soTimeout = 45000
                it.tcpNoDelay = true
                val input = it.getInputStream()
                val out = it.getOutputStream()
                val readyLine = Protocol.readLineExact(input) ?: throw IOException("电脑连接后提前断开")
                if (!org.json.JSONObject(readyLine).optString("t").equals("ready")) {
                    throw IOException("传输握手帧异常: $readyLine")
                }
                return sendFilesStream(input, out, files, onProgress, cancelled, sid)
            }
        } finally { if (activeSocket === socket) activeSocket = null }
    }

    /** 发送方：绑定本机 Wi-Fi Direct IP，连接电脑 TCP 端口推送文件（兼容旧电脑端 wifi_ready 模式）。 */
    fun sendFiles(
        localGoIp: String, remoteIp: String, files: List<LocalFile>,
        onProgress: (Double) -> Unit, cancelled: () -> Boolean, sid: String = ""
    ): Int {
        if (files.isEmpty()) throw IOException("没有可发送的文件")
        val socket = Socket()
        activeSocket = socket
        try {
            socket.use {
                socket.bind(InetSocketAddress(InetAddress.getByName(localGoIp), 0))
                socket.tcpNoDelay = true
                socket.connect(InetSocketAddress(InetAddress.getByName(remoteIp), Protocol.TCP_PORT), 15000)
                socket.soTimeout = 45000
                return sendFilesStream(socket.getInputStream(), socket.getOutputStream(), files, onProgress, cancelled, sid)
            }
        } finally { if (activeSocket === socket) activeSocket = null }
    }

    /** 标准文件发送帧流程：begin -> go -> (file + bytes)* -> done -> ok。 */
    fun sendFilesStream(
        input: InputStream, out: OutputStream, files: List<LocalFile>,
        onProgress: (Double) -> Unit, cancelled: () -> Boolean, sid: String = ""
    ): Int {
        if (files.isEmpty()) throw IOException("没有可发送的文件")
        stallDetected = false
        StallGuard { closeAllConnections() }.use { guard ->
            val total = files.sumOf { it.size }
            val dfile = sid.isNotBlank()
            val key = if (dfile) DFileCodec.deriveKey(sid) else null
            Protocol.writeJsonLine(out, Protocol.obj {
                put("t", "begin"); put("count", files.size)
                if (dfile) put("proto", DFileCodecProto)
            })
            guard.touch()
            val go = Protocol.readLineExact(input) ?: throw IOException("对方未确认接收（连接已关闭）")
            guard.touch()
            if (!go.contains("\"go\"")) throw IOException("对方拒绝接收")

            var sent = 0L
            // DFile v2 每 1422 字节一帧，14MB 照片会产生约 1 万次回调。
            // 按时间/百分比节流上报进度，避免主线程消息队列被进度回调淹没导致进度条严重滞后。
            var lastProgressAt = 0L
            var lastProgressP = -1.0
            fun reportProgress(force: Boolean = false) {
                if (total <= 0) return
                val now = System.currentTimeMillis()
                val p = (sent.toDouble() / total).coerceAtMost(0.999)
                if (force || now - lastProgressAt >= 100 || p - lastProgressP >= 0.005) {
                    lastProgressAt = now
                    lastProgressP = p
                    onProgress(p)
                }
            }
            val buffer = ByteArray(if (dfile) DFileCodec.CONTENT_CHUNK else 64 * 1024)
            val writer = FrameBatchWriter(out)
            var fileId = 0
            DbgLog.log("手机开始发送 ${files.size} 个文件 共 $total 字节 dfile=$dfile")
            for (f in files) {
                if (cancelled()) throw IOException("已取消发送")
                fileId++
                Protocol.writeJsonLine(out, Protocol.obj {
                    put("t", "file"); put("n", f.name); put("s", f.size)
                })
                guard.touch()
                FileInputStream(f.file).use { fs ->
                    var left = f.size
                    var seq = 0u
                    while (left > 0) {
                        if (cancelled()) throw IOException("已取消发送")
                        val n = fs.read(buffer, 0, minOf(buffer.size.toLong(), left).toInt())
                        if (n <= 0) throw IOException("读取本地文件失败: ${f.name}")
                        if (dfile) {
                            writer.write(DFileCodec.buildDataFrame(
                                fileId.toUShort(), seq++, fileId.toUShort(),
                                buffer.copyOfRange(0, n), key!!))
                        } else {
                            out.write(buffer, 0, n)
                        }
                        guard.touch()
                        left -= n
                        sent += n
                        reportProgress()
                    }
                }
                if (dfile) writer.write(DFileCodec.buildDoneFrame(fileId.toUShort()))
                writer.flush()
                guard.touch()
                reportProgress(true)
                DbgLog.log("手机已写完文件 $fileId/${files.size} ${f.name} (${f.size} 字节) 累计=$sent")
            }
            Protocol.writeJsonLine(out, Protocol.obj { put("t", "done") })
            out.flush()
            guard.touch()
            DbgLog.log("手机已发送 done，等待对方 ok")
            val ok = Protocol.readLineExact(input) ?: throw IOException("对方未确认接收完成（连接断开）")
            guard.touch()
            if (!ok.contains("\"ok\"") || ok.contains("\"ok\":false")) throw IOException("对方未确认接收完成")
            onProgress(1.0)
            DbgLog.log("手机收到 ok，发送流程完成")
            return files.size
        }
    }

    private const val DFileCodecProto = "dfile"

    /** 在已提前开放并指定好监听端口的 ServerSocket 上接收电脑发来的文件。 */
    fun receiveFilesOnServer(
        server: ServerSocket,
        expectedCount: Int, expectedBytes: Long,
        onProgress: (Double) -> Unit, cancelled: () -> Boolean, sid: String = ""
    ): List<String> {
        try {
            val socket = try {
                server.accept()
            } catch (e: SocketTimeoutException) {
                throw TimeoutException("等待电脑连接超时")
            } catch (e: SocketException) {
                throw IOException("TCP 监听已关闭：" + (e.message ?: ""))
            }
            DbgLog.log("手机已接受电脑 TCP 连接: ${socket.remoteSocketAddress}")
            activeSocket = socket
            try {
                return socket.use {
                    it.soTimeout = 45000
                    it.tcpNoDelay = true
                    receiveOnStream(it.getInputStream(), it.getOutputStream(), expectedCount, expectedBytes, onProgress, cancelled, sid)
                }
            } finally { if (activeSocket === socket) activeSocket = null }
        } finally {
            try { server.close() } catch (_: Exception) { }
            if (activeServer === server) activeServer = null
        }
    }

    // 兼容旧接口：在默认端口监听接收
    fun receiveFiles(
        localGoIp: String, expectedCount: Int, expectedBytes: Long,
        onProgress: (Double) -> Unit, cancelled: () -> Boolean, sid: String = ""
    ): List<String> {
        val server = openServer(localGoIp)
        return receiveFilesOnServer(server, expectedCount, expectedBytes, onProgress, cancelled, sid)
    }

    /** 在已接入的 P2P TCP 连接上接收文件（原生 Wi-Fi Direct 控制通道）。 */
    fun receiveOnConnectedStream(
        input: InputStream, out: OutputStream,
        expectedCount: Int, expectedBytes: Long,
        onProgress: (Double) -> Unit, cancelled: () -> Boolean, sid: String = ""
    ): List<String> = receiveOnStream(input, out, expectedCount, expectedBytes, onProgress, cancelled, sid)

    private fun receiveOnStream(
        input: InputStream, out: OutputStream,
        expectedCount: Int, expectedBytes: Long,
        onProgress: (Double) -> Unit, cancelled: () -> Boolean, sid: String = ""
    ): List<String> {
        stallDetected = false
        StallGuard { closeAllConnections() }.use { guard ->
            val beginLine = Protocol.readLineExact(input) ?: throw IOException("连接已断开（未收到开始帧）")
            guard.touch()
            val begin = org.json.JSONObject(beginLine)
            val count = begin.optInt("count", expectedCount)
            val dfile = begin.optString("proto") == DFileCodecProto && sid.isNotBlank()
            val key = if (dfile) DFileCodec.deriveKey(sid) else null
            Protocol.writeJsonLine(out, Protocol.obj { put("t", "go") })
            guard.touch()

            var received = 0L
            var lastProgressAt = 0L
            fun reportRecv() {
                if (expectedBytes <= 0) return
                val now = System.currentTimeMillis()
                if (now - lastProgressAt >= 100) {
                    lastProgressAt = now
                    onProgress((received.toDouble() / expectedBytes).coerceAtMost(0.999))
                }
            }
            val buffer = ByteArray(if (dfile) DFileCodec.CONTENT_CHUNK else 64 * 1024)
            val saved = mutableListOf<String>()
            for (i in 0 until count) {
                if (cancelled()) throw IOException("已取消接收")
                val headerLine = Protocol.readLineExact(input) ?: throw IOException("接收文件头时连接断开")
                guard.touch()
                val header = org.json.JSONObject(headerLine)
                if (header.optString("t") != "file") throw IOException("协议错误：期望 file 帧")
                val rawName = header.optString("n", "file")
                val size = header.optLong("s", 0)
                if (size < 0 || size > 50L * 1024 * 1024 * 1024) throw IOException("文件大小异常: $rawName")

                val name = uniqueName(safeName(rawName))
                val displayPath = try {
                    if (dfile) {
                        saveToDownloadsDFile(name, size, input, key!!, (i + 1).toUShort()) { written ->
                            received += written
                            guard.touch()
                            reportRecv()
                        }
                    } else {
                        saveToDownloads(name, size, input, buffer) { written ->
                            received += written
                            guard.touch()
                            reportRecv()
                        }
                    }
                } catch (e: Exception) {
                    DbgLog.log("保存文件失败 name=$name size=$size: ${e.message}")
                    throw IOException("保存文件「$name」失败：${e.message ?: e.javaClass.simpleName}")
                }
                saved.add(displayPath)
            }
            val doneLine = Protocol.readLineExact(input) ?: throw IOException("等待结束帧时连接断开")
            guard.touch()
            if (org.json.JSONObject(doneLine).optString("t") != "done") throw IOException("协议错误：期望 done 帧")
            Protocol.writeJsonLine(out, Protocol.obj { put("t", "ok") })
            out.flush()
            onProgress(1.0)
            return saved
        }
    }

    /** DFile v2 流式解码：逐帧 AEAD 校验后写入 MediaStore/Download/Sender。 */
    private fun saveToDownloadsDFile(
        name: String, size: Long, input: InputStream, key: ByteArray,
        fileId: UShort, onBytes: (Int) -> Unit
    ): String {
        val subDir = "${Environment.DIRECTORY_DOWNLOADS}/Sender"
        val output: OutputStream?
        val uri: android.net.Uri?
        if (Build.VERSION.SDK_INT >= 29) {
            val ext = name.substringAfterLast('.', "").lowercase(Locale.ROOT)
            val mime = MimeTypeMap.getSingleton().getMimeTypeFromExtension(ext) ?: "application/octet-stream"
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, name)
                put(MediaStore.Downloads.MIME_TYPE, mime)
                put(MediaStore.Downloads.RELATIVE_PATH, subDir)
                put(MediaStore.Downloads.IS_PENDING, 1)
            }
            val resolver = SenderApp.instance.contentResolver
            uri = try { resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values) }
                catch (e: Exception) { throw IOException("无法在系统下载目录创建记录：${e.message}") }
                ?: throw IOException("无法在下载目录创建文件记录")
            output = try { resolver.openOutputStream(uri) }
                catch (e: Exception) { resolver.delete(uri, null, null); throw e }
        } else {
            @Suppress("DEPRECATION")
            val dir = File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "Sender")
            if (!dir.exists() && !dir.mkdirs()) throw IOException("无法创建下载目录")
            uri = null
            output = try { FileOutputStream(File(dir, name)) }
            catch (e: Exception) { throw IOException("无法创建文件「$name」：${e.message}") }
        }
        try {
            output?.use { out ->
                var left = size
                var expectedSeq = 0u
                while (left > 0) {
                    val frame = DFileCodec.readFrame(input) ?: throw IOException("DFile 数据帧提前结束")
                    if (frame.first[0] != DFileCodec.KIND_DATA) throw IOException("协议错误：期望 DFile DATA 帧")
                    val (fid, seq, plain) = DFileCodec.parseDataFrame(frame.second, key)
                    if (fid != fileId || seq != expectedSeq) throw IOException("DFile 帧序号或文件序号不匹配")
                    expectedSeq++
                    if (plain.size > left) throw IOException("DFile 数据超出声明文件大小")
                    out.write(plain)
                    left -= plain.size
                    onBytes(plain.size)
                }
                val doneFrame = DFileCodec.readFrame(input) ?: throw IOException("DFile DONE 帧缺失")
                if (doneFrame.first[0] != DFileCodec.KIND_DONE_ACK) throw IOException("协议错误：期望 DFile DONE 帧")
                out.flush()
            }
            if (Build.VERSION.SDK_INT >= 29 && uri != null) {
                val values = ContentValues().apply { put(MediaStore.Downloads.IS_PENDING, 0) }
                try { SenderApp.instance.contentResolver.update(uri, values, null, null) } catch (_: Exception) { }
            }
        } catch (e: Exception) {
            if (Build.VERSION.SDK_INT >= 29 && uri != null) {
                try { SenderApp.instance.contentResolver.delete(uri, null, null) } catch (_: Exception) { }
            } else {
                @Suppress("DEPRECATION")
                try { File(File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "Sender"), name).delete() } catch (_: Exception) { }
            }
            throw e
        }
        return "Download/Sender/$name"
    }

    private fun saveToDownloads(
        name: String, size: Long, input: InputStream, buffer: ByteArray,
        onBytes: (Int) -> Unit
    ): String {
        val subDir = "${Environment.DIRECTORY_DOWNLOADS}/Sender"
        if (Build.VERSION.SDK_INT >= 29) {
            val ext = name.substringAfterLast('.', "").lowercase(Locale.ROOT)
            val mime = MimeTypeMap.getSingleton().getMimeTypeFromExtension(ext) ?: "application/octet-stream"
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, name)
                put(MediaStore.Downloads.MIME_TYPE, mime)
                put(MediaStore.Downloads.RELATIVE_PATH, subDir)
                put(MediaStore.Downloads.IS_PENDING, 1)
            }
            val resolver = SenderApp.instance.contentResolver
            val uri = try {
                resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
            } catch (e: Exception) {
                throw IOException("无法在系统下载目录创建记录：${e.message}")
            } ?: throw IOException("无法在下载目录创建文件记录")
            try {
                resolver.openOutputStream(uri)?.use { out ->
                    copyExact(input, out, size, buffer, onBytes)
                } ?: throw IOException("无法打开文件写入流")
                values.clear()
                values.put(MediaStore.Downloads.IS_PENDING, 0)
                try { resolver.update(uri, values, null, null) } catch (_: Exception) { }
            } catch (e: Exception) {
                try { resolver.delete(uri, null, null) } catch (_: Exception) { }
                throw e
            }
            return "Download/Sender/$name"
        } else {
            @Suppress("DEPRECATION")
            val dir = File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "Sender")
            if (!dir.exists() && !dir.mkdirs()) throw IOException("无法创建下载目录")
            val file = File(dir, name)
            try { FileOutputStream(file).use { out -> copyExact(input, out, size, buffer, onBytes) } }
            catch (e: Exception) { try { file.delete() } catch (_: Exception) { }; throw e }
            return file.absolutePath
        }
    }

    private fun copyExact(
        input: InputStream, out: OutputStream, size: Long,
        buffer: ByteArray, onBytes: (Int) -> Unit
    ) {
        var left = size
        while (left > 0) {
            val n = minOf(buffer.size.toLong(), left).toInt()
            Protocol.readFully(input, buffer, n)
            out.write(buffer, 0, n)
            left -= n
            onBytes(n)
        }
        out.flush()
    }

    private fun safeName(name: String): String {
        val base = File(name.replace('\\', '/')).name
            .replace(Regex("[\\u0000-\\u001f/\\\\:*?\"<>|]"), "_")
        return if (base.isBlank() || base == "." || base == "..") "file" else base
    }

    private fun uniqueName(name: String): String {
        val stem = name.substringBeforeLast('.')
        val ext = if (name.contains('.')) "." + name.substringAfterLast('.') else ""
        val existing = HashSet<String>()
        if (Build.VERSION.SDK_INT >= 29) {
            val resolver = SenderApp.instance.contentResolver
            resolver.query(
                MediaStore.Downloads.EXTERNAL_CONTENT_URI,
                arrayOf(MediaStore.Downloads.DISPLAY_NAME),
                "${MediaStore.Downloads.RELATIVE_PATH}=?",
                arrayOf("${Environment.DIRECTORY_DOWNLOADS}/Sender/"),
                null
            )?.use { c ->
                val idx = c.getColumnIndex(MediaStore.Downloads.DISPLAY_NAME)
                while (c.moveToNext()) existing.add(c.getString(idx))
            }
        } else {
            @Suppress("DEPRECATION")
            val dir = File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "Sender")
            dir.listFiles()?.forEach { existing.add(it.name) }
        }
        if (!existing.contains(name)) return name
        for (i in 1..999) {
            val candidate = "$stem ($i)$ext"
            if (!existing.contains(candidate)) return candidate
        }
        return "${stem}_${System.currentTimeMillis()}$ext"
    }
}
