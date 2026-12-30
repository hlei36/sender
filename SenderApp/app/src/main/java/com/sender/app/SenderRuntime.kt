package com.sender.app

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import org.json.JSONObject
import java.io.InputStream
import java.io.OutputStream
import java.lang.ref.WeakReference
import java.net.SocketTimeoutException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

object SenderRuntime {
    interface Ui {
        fun onPeers(peers: List<BlePeer>)
        fun onStatus(text: String, progress: Double? = null)
        fun onIncoming(senderName: String, count: Int, totalBytes: Long, accept: () -> Unit, reject: () -> Unit)
        fun hideIncoming()
        fun onFinished(message: String, ok: Boolean)
        fun onTaskCleared() {}
    }

    private val main = Handler(Looper.getMainLooper())
    private var uiRef: WeakReference<Ui>? = null
    var ble: BleManager? = null
        private set
    private var wifi: WifiDirectManager? = null

    var pendingFiles: List<LocalFile> = emptyList()
    @Volatile var busy = false
        private set
    @Volatile private var cancelled = false

    private var activeLink: BleLink? = null
    private var activeWifi: Protocol.WifiInfo? = null
    private var outgoingAccepted = false
    private val knownNames = HashMap<String, String>()

    @Volatile private var activeSid: String = ""
    @Volatile private var localErrorReported = false
    @Volatile var phase: String = "idle"
        private set
    @Volatile var activeOutAddress: String = ""
        private set
    @Volatile var activeDirection: String = ""
        private set
    @Volatile var sendProgress: Double = 0.0
        private set
    private var pendingServer: java.net.ServerSocket? = null
    private val wifiCleanupGen = AtomicInteger(0)
    private var heartbeatContext: Context? = null
    private var heartbeatFailCount = 0
    private var lastFailedPcAddress: String? = null
    private var heartbeatConnecting = false
    @Volatile private var remoteProgress = -1.0
    private var remoteProgressAt = 0L
    private var lastBleProgressSent = -1.0
    private var lastBleProgressSentAt = 0L

    /** 双端统一按实际已传输字节 / 总字节计算进度，不以 BLE 进度回报钳制，避免进度条卡住或不一致。 */
    private fun effectiveProgress(local: Double): Double = local.coerceIn(0.0, 1.0)

    /** 进度不再通过 BLE 发送，避免高频进度消息挤占 BLE 控制链路。 */
    private fun sendBleProgress(link: BleLink, sid: String, dir: String, p: Double) { }

    /** 手机定时主动连入电脑 GATT 服务并发送 hello：
     *  即使手机 BLE 广播被系统暂停或电脑未收到广播，电脑端也能持续看到手机。 */
    private val heartbeatRunnable = object : Runnable {
        override fun run() {
            try { maintainPcLink() } catch (e: Exception) { DbgLog.log("heartbeat error: ${e.message}") }
            main.postDelayed(this, 8000)
        }
    }

    fun bind(ui: Ui) {
        uiRef = WeakReference(ui)
        ui.onPeers(ble?.recentPeers() ?: emptyList())
        if (ble != null) ui.onStatus("蓝牙已就绪，正在搜索附近电脑…")
    }

    fun unbind(ui: Ui) {
        if (uiRef?.get() === ui) uiRef = null
    }

    private fun ui(block: Ui.() -> Unit) {
        val target = uiRef?.get() ?: return
        main.post { target.block() }
    }

    /** 进度消息合并：主线程只保留最新一条，避免高频率回调把 UI 队列排满造成进度条滞后或卡住。 */
    private var pendingProgressRunnable: Runnable? = null

    private fun status(text: String, progress: Double? = null) {
        pendingProgressRunnable?.let { main.removeCallbacks(it) }
        pendingProgressRunnable = null
        if (progress == null) {
            ui { onStatus(text, null) }
            return
        }
        val r = Runnable {
            pendingProgressRunnable = null
            val target = uiRef?.get() ?: return@Runnable
            target.onStatus(text, progress)
        }
        pendingProgressRunnable = r
        main.post(r)
    }

    private fun hasBlePermissions(context: Context): Boolean {
        if (Build.VERSION.SDK_INT < 31) return true
        return listOf(
            Manifest.permission.BLUETOOTH_SCAN,
            Manifest.permission.BLUETOOTH_CONNECT,
            Manifest.permission.BLUETOOTH_ADVERTISE
        ).all { context.checkSelfPermission(it) == PackageManager.PERMISSION_GRANTED }
    }

    @Synchronized
    fun ensureStarted(context: Context) {
        if (!hasBlePermissions(context)) {
            status("等待授予附近设备/蓝牙权限…")
            return
        }
        if (ble != null) {
            ble?.ensureHealthy()
            return
        }
        wifi = WifiDirectManager(context.applicationContext)
        // 原生 Wi-Fi Direct 前提：手机需持续处于 P2P 可发现状态（但不成组），
        // 由 Windows 通过 WiFiDirectDevice 发起标准 P2P GO 协商，而不是手机先建热点。
        Thread { runCatching { wifi?.discoverPeersSafe() } }.start()
        val manager = BleManager(
            context.applicationContext,
            onPeer = { ui { onPeers(ble?.recentPeers() ?: emptyList()) } },
            onMessage = { link, json -> handleMessage(link, json) },
            onLinkReady = { link -> handleLinkReady(link) },
            onLinkClosed = { link ->
                if (activeLink === link) {
                    activeLink = null
                    // 蓝牙连接释放后主动重启广播，避免部分机型连接后不再对外广播
                    Thread { runCatching { ble?.restartAdvertising() } }.start()
                }
            },
            onError = { msg -> status(msg) }
        )
        ble = manager
        try {
            manager.start()
            heartbeatContext = context.applicationContext
            main.removeCallbacks(heartbeatRunnable)
            main.postDelayed(heartbeatRunnable, 3000)
            status("蓝牙已就绪，正在搜索附近电脑…")
        } catch (e: Exception) {
            // 启动中途失败时必须释放已打开的 GattServer / 扫描 / 广播，防止句柄累积导致后续无法广播
            runCatching { manager.stop() }
            ble = null
            DbgLog.log("ensureStarted error: ${e.stackTraceToString()}")
            status("蓝牙启动失败：${e.message}（请在授予权限后重试）")
        }
    }

    fun ensureHealthy() = ble?.ensureHealthy()

    fun deviceName(): String = ble?.deviceName() ?: "手机"

    fun refreshPeers() = ui { onPeers(ble?.recentPeers() ?: emptyList()) }

    private fun handleLinkReady(link: BleLink) {
        activeLink = link
        if (link.isOutbound) {
            Thread {
                try {
                    link.sendJson(Protocol.obj {
                        put("t", "hello"); put("name", deviceName()); put("id", SenderApp.instance.deviceId); put("role", "phone")
                    })
                } catch (e: Exception) { DbgLog.log("hello send failed: ${e.message}") }
            }.start()
        }
    }

    private fun handleMessage(link: BleLink, json: JSONObject) {
        try {
            when (json.optString("t")) {
                "hello", "hello_ack" -> {
                    val rawName = json.optString("name", "")
                    val name = if (rawName.startsWith("SDR-")) rawName.removePrefix("SDR-") else rawName
                    val peerId = json.optString("id", "")
                    if (name.isNotEmpty() || peerId.isNotEmpty()) {
                        if (name.isNotEmpty()) knownNames[link.address] = name
                        ble?.updatePeerInfo(link.address, name, peerId)
                        if (link.isOutbound && peerId.isNotEmpty()) rememberPc(link.address, peerId)
                        refreshPeers()
                    }
                    if (json.optString("t") == "hello") {
                        Thread {
                            try {
                                link.sendJson(Protocol.obj {
                                    put("t", "hello_ack"); put("name", deviceName()); put("id", SenderApp.instance.deviceId)
                                })
                            } catch (_: Exception) { }
                        }.start()
                    }
                }

                // 电脑 -> 手机：收到原生 Wi-Fi Direct 邀请，主动以 P2P Client 接入电脑 GO
                "wfd_invite" -> {
                    if (busy) return
                    val sid = json.optString("sid", "")
                    val senderName = json.optString("name", "").removePrefix("SDR-").ifBlank { knownNames[link.address] ?: "电脑" }
                    ble?.updatePeerInfo(link.address, senderName, json.optString("id", ""))
                    cancelPendingWifiCleanup()
                    closePendingServer()
                    busy = true
                    cancelled = false
                    localErrorReported = false
                    outgoingAccepted = false
                    phase = "connecting"
                    activeSid = sid
                    activeDirection = "c2p"
                    activeOutAddress = ""
                    sendProgress = 0.0
                    activeLink = link
                    Thread { acceptC2pViaP2p(sid) }.start()
                }

                // 电脑 -> 手机：收到发送请求，弹出确认界面
                "start" -> {
                    if (json.optString("dir") != "c2p") return
                    val sid = json.optString("sid", "")
                    if (busy) {
                        Thread {
                            runCatching {
                                link.sendJson(Protocol.obj {
                                    put("t", "decision"); put("id", SenderApp.instance.deviceId); put("ok", false); put("sid", sid)
                                })
                            }
                        }.start()
                        return
                    }
                    val files = Protocol.filesFrom(json)
                    if (files.isEmpty()) return
                    cancelPendingWifiCleanup()
                    closePendingServer()
                    busy = true
                    cancelled = false
                    localErrorReported = false
                    outgoingAccepted = false
                    phase = "prompt"
                    activeSid = sid
                    activeDirection = "c2p"
                    activeOutAddress = ""
                    sendProgress = 0.0
                    activeLink = link
                    val senderName = json.optString("name", "").removePrefix("SDR-").ifBlank { knownNames[link.address] ?: "电脑" }
                    ble?.updatePeerInfo(link.address, senderName, json.optString("id", ""))
                    val total = files.sumOf { it.s }
                    val count = files.size
                    val mySid = activeSid
                    ui {
                        hideIncoming()
                        onIncoming(senderName, count, total,
                            accept = {
                                if (busy && activeSid == mySid && phase == "prompt") {
                                    Thread { acceptIncoming(link, count, total) }.start()
                                }
                            },
                            reject = {
                                if (activeSid != mySid) return@onIncoming
                                Thread {
                                    runCatching { link.sendJson(Protocol.obj { put("t", "decision"); put("id", SenderApp.instance.deviceId); put("ok", false); put("sid", mySid) }) }
                                }.start()
                                status("已拒绝「$senderName」的 $count 个文件")
                                phase = "idle"
                                busy = false
                                ui { hideIncoming() }
                                resetTaskState()
                            })
                    }
                    // 75 秒未确认自动恢复，避免界面关闭后 busy 永久卡死
                    main.postDelayed({
                        if (busy && activeSid == mySid && phase == "prompt") {
                            phase = "idle"
                            busy = false
                            Thread {
                                runCatching { link.sendJson(Protocol.obj { put("t", "decision"); put("id", SenderApp.instance.deviceId); put("ok", false); put("sid", mySid) }) }
                            }.start()
                            status("等待确认超时，已自动取消")
                            ui { hideIncoming() }
                            resetTaskState()
                        }
                    }, 75000)
                }

                // 手机 -> 电脑：电脑的接受/拒绝回复
                "decision" -> {
                    val sid = json.optString("sid", "")
                    if (sid.isNotEmpty() && sid != activeSid) return
                    val ok = json.optBoolean("ok", false)
                    if (!ok) {
                        phase = "idle"
                        busy = false
                        closePendingServer()
                        scheduleWifiCleanup()
                        status("电脑端已拒绝接收")
                        resetTaskState()
                        return
                    }
                    if (!busy) return
                    outgoingAccepted = true
                    phase = "transferring"
                    val tcpClient = json.optBoolean("tcp_client", false)
                    val w = activeWifi
                    val mySid = activeSid
                    if (tcpClient && w != null) {
                        status("电脑已接受，等待电脑连接 Wi-Fi Direct…")
                        Thread { sendViaOpenServer(link, mySid) }.start()
                    } else {
                        status("电脑已接受，正在等待连接…")
                    }
                }

                // 旧版电脑主动监听时回报的电脑 P2P IP（新版电脑直接 tcp_client 连接手机开放端口）
                "wifi_ready" -> {
                    val sid = json.optString("sid", "")
                    if (sid.isNotEmpty() && sid != activeSid) return
                    val ip = json.optString("ip", "")
                    val w = activeWifi
                    if (!outgoingAccepted || w == null || ip.isEmpty() || phase == "sending_legacy") return
                    phase = "sending_legacy"
                    val files = pendingFiles
                    val mySid = activeSid
                    Thread {
                        try {
                            status("正在发送 ${files.size} 个文件到电脑…")
                            val n = TransferManager.sendFiles(w.ip, ip, files,
                                onProgress = { p ->
                                    val eff = effectiveProgress(p).coerceAtLeast(sendProgress)
                                    sendProgress = eff
                                    status("发送中 ${(eff * 100).toInt()}%", eff)
                                },
                                cancelled = { cancelled }, sid = mySid)
                            localErrorReported = true
                            runCatching {
                                link.sendJson(Protocol.obj { put("t", "result"); put("id", SenderApp.instance.deviceId); put("ok", true); put("sid", mySid); put("msg", "已发送 $n 个文件") })
                            }
                            ui { onFinished("已发送 $n 个文件到电脑", true) }
                        } catch (e: Exception) {
                            localErrorReported = true
                            val friendly = friendlyError(e)
                            runCatching {
                                link.sendJson(Protocol.obj { put("t", "result"); put("id", SenderApp.instance.deviceId); put("ok", false); put("sid", mySid); put("msg", friendly) })
                            }
                            ui { onFinished("发送失败：$friendly", false) }
                        } finally {
                            phase = "idle"
                            busy = false
                            scheduleWifiCleanup()
                        }
                    }.start()
                }

                "progress" -> {
                    val sid = json.optString("sid", "")
                    if (sid.isNotEmpty() && sid != activeSid) return
                    val dir = json.optString("dir", "")
                    // 手机发给电脑时，电脑（接收方）回报 p；电脑发给手机时无需处理自己发出的回报
                    if (dir == "p2c" && activeDirection == "p2c" && busy) {
                        val p = json.optDouble("p", -1.0).coerceIn(0.0, 1.0)
                        remoteProgress = p
                        remoteProgressAt = System.currentTimeMillis()
                        if (p >= 1.0) {
                            sendProgress = 1.0
                            status("发送中 100%", 1.0)
                        } else {
                            val eff = effectiveProgress(sendProgress)
                            sendProgress = eff
                            status("发送中 ${(eff * 100).toInt()}%", eff)
                        }
                    }
                }

                "result" -> {
                    val sid = json.optString("sid", "")
                    if (sid.isNotEmpty() && sid != activeSid) {
                        DbgLog.log("忽略非当前会话的 result sid=$sid")
                        return
                    }
                    val ok = json.optBoolean("ok", false)
                    val msg = json.optString("msg", if (ok) "传输完成" else "传输失败")
                    DbgLog.log("收到电脑 result ok=$ok msg=$msg busy=$busy localErr=$localErrorReported")
                    if (ok) {
                        if (!localErrorReported) {
                            localErrorReported = true
                            ui { onFinished(msg, true) }
                            resetTaskState()
                        }
                    } else {
                        // 手机本地已经报错并提示过真实原因时，绝不覆盖为电脑端继发产生的 socket 报错
                        if (localErrorReported) return
                        localErrorReported = true
                        cancelled = true
                        phase = "idle"
                        busy = false
                        TransferManager.closeAllConnections()
                        scheduleWifiCleanup()
                        ui { onFinished("电脑端中断：$msg", false) }
                        resetTaskState()
                    }
                }

                "cancel" -> {
                    cancelled = true
                    phase = "idle"
                    busy = false
                    TransferManager.closeAllConnections()
                    scheduleWifiCleanup()
                    ui { onFinished("对方已取消本次传输", false) }
                    resetTaskState()
                }
            }
        } catch (e: Exception) {
            DbgLog.log("handleMessage exception: ${e.stackTraceToString()}")
        }
    }

    /** 电脑 -> 手机：以原生 Wi-Fi Direct P2P Client 接入电脑，随后走 TCP 控制通道。 */
    private fun acceptC2pViaP2p(sid: String) {
        try {
            ui { hideIncoming(); onStatus("正在通过原生 Wi-Fi Direct 接入电脑…") }
            val w = wifi?.connectToPc("") ?: throw IllegalStateException("Wi-Fi Direct 不可用")
            activeWifi = w
            val server = TransferManager.openServer(w.ip)
            pendingServer = server
            val client = server.accept()
            pendingServer = null
            val input = client.getInputStream()
            val out = client.getOutputStream()
            val helloLine = Protocol.readLineExact(input) ?: throw IllegalStateException("电脑未发送就绪信号")
            DbgLog.log("c2p hello=$helloLine")
            Protocol.writeJsonLine(out, Protocol.obj { put("t", "ready"); put("dir", "c2p"); put("sid", sid) })
            val startLine = Protocol.readLineExact(input) ?: throw IllegalStateException("未收到电脑文件列表")
            DbgLog.log("c2p startLine=$startLine")
            val start = JSONObject(startLine)
            val files = Protocol.filesFrom(start)
            if (files.isEmpty()) throw IllegalStateException("电脑发送的文件列表为空")
            val total = files.sumOf { it.s }
            val senderName = start.optString("name", "电脑").removePrefix("SDR-")
            phase = "prompt"
            ui {
                hideIncoming()
                onIncoming(senderName, files.size, total,
                    accept = { Thread { acceptC2pTcpStream(input, out, files.size, total, sid) }.start() },
                    reject = {
                        Thread {
                            runCatching {
                                Protocol.writeJsonLine(out, Protocol.obj { put("t", "decision"); put("ok", false); put("sid", sid) })
                            }
                        }.start()
                        status("已拒绝「$senderName」的 ${files.size} 个文件")
                        phase = "idle"
                        busy = false
                        ui { hideIncoming() }
                        scheduleWifiCleanup()
                        resetTaskState()
                    })
            }
        } catch (e: Exception) {
            DbgLog.log("acceptC2pViaP2p error: ${e.stackTraceToString()}")
            localErrorReported = true
            phase = "idle"
            busy = false
            closePendingServer()
            scheduleWifiCleanup()
            ui { onFinished("接收失败：${friendlyError(e)}", false); hideIncoming() }
            resetTaskState()
        }
    }

    private fun acceptC2pTcpStream(input: InputStream, out: OutputStream, count: Int, totalBytes: Long, sid: String) {
        phase = "transferring"
        try {
            ui { hideIncoming(); onStatus("正在接收 $count 个文件…") }
            Protocol.writeJsonLine(out, Protocol.obj { put("t", "decision"); put("ok", true); put("sid", sid) })
            val saved = TransferManager.receiveOnConnectedStream(input, out, count, totalBytes,
                onProgress = { p -> status("正在接收 ${(p * 100).toInt()}%", p) },
                cancelled = { cancelled }, sid = sid)
            localErrorReported = true
            runCatching {
                Protocol.writeJsonLine(out, Protocol.obj {
                    put("t", "result"); put("ok", true); put("sid", sid); put("msg", "已接收 ${saved.size} 个文件")
                })
            }
            ui { onFinished("已接收 ${saved.size} 个文件，保存至 Download/Sender", true) }
        } catch (e: Exception) {
            localErrorReported = true
            DbgLog.log("acceptC2pTcpStream error: ${e.stackTraceToString()}")
            val friendly = friendlyError(e)
            runCatching {
                Protocol.writeJsonLine(out, Protocol.obj { put("t", "result"); put("ok", false); put("sid", sid); put("msg", friendly) })
            }
            ui { onFinished("接收失败：$friendly", false) }
        } finally {
            phase = "idle"
            busy = false
            scheduleWifiCleanup()
            ui { hideIncoming() }
            resetTaskState()
        }
    }

    private fun acceptIncoming(link: BleLink, count: Int, totalBytes: Long) {
        phase = "transferring"
        val mySid = activeSid
        try {
            ui { hideIncoming(); onStatus("正在通过原生 Wi-Fi Direct 接入电脑…") }
            link.sendJson(Protocol.obj { put("t", "decision"); put("id", SenderApp.instance.deviceId); put("ok", true); put("sid", mySid) })
            val w = wifi?.connectToPc("") ?: throw IllegalStateException("Wi-Fi Direct 不可用")
            activeWifi = w
            val server = TransferManager.openServer(w.ip)
            pendingServer = server
            link.sendJson(Protocol.obj {
                put("t", "wifi"); put("id", SenderApp.instance.deviceId)
                put("sid", mySid)
                put("ssid", w.ssid); put("pass", w.pass); put("ip", w.ip); put("port", server.localPort)
                put("wifi", JSONObject()
                    .put("ssid", w.ssid).put("pass", w.pass).put("ip", w.ip).put("port", server.localPort))
            })
            DbgLog.log("c2p 已发送 wifi 参数 ssid=${w.ssid} ip=${w.ip} port=${server.localPort}")
            status("Wi-Fi Direct 已连接，等待电脑传输（端口 ${server.localPort}）…")
            val saved = TransferManager.receiveFilesOnServer(server, count, totalBytes,
                onProgress = { p ->
                    status("正在接收 ${(p * 100).toInt()}%", p)
                    sendBleProgress(link, mySid, "c2p", p)
                },
                cancelled = { cancelled }, sid = mySid)
            pendingServer = null
            localErrorReported = true
            runCatching {
                link.sendJson(Protocol.obj { put("t", "result"); put("id", SenderApp.instance.deviceId); put("ok", true); put("sid", mySid); put("msg", "已接收 ${saved.size} 个文件") })
            }
            ui { onFinished("已接收 ${saved.size} 个文件，保存至 Download/Sender", true) }
        } catch (e: Exception) {
            localErrorReported = true
            DbgLog.log("acceptIncoming error: ${e.stackTraceToString()}")
            closePendingServer()
            TransferManager.closeAllConnections()
            val friendly = friendlyError(e)
            runCatching {
                link.sendJson(Protocol.obj { put("t", "result"); put("id", SenderApp.instance.deviceId); put("ok", false); put("sid", mySid); put("msg", friendly) })
            }
            ui { onFinished("接收失败：$friendly", false) }
        } finally {
            phase = "idle"
            busy = false
            scheduleWifiCleanup()
            ui { hideIncoming() }
            resetTaskState()
        }
    }

    /** 新版 p2c：手机保持 TCP 服务端角色，电脑以 tcp_client 身份连入后推送文件。 */
    private fun sendViaOpenServer(link: BleLink, sid: String) {
        try {
            val server = pendingServer ?: throw IllegalStateException("Wi-Fi Direct 传输端口未就绪")
            val files = pendingFiles
            if (files.isEmpty()) throw IllegalStateException("没有待发送的文件")
            status("电脑已接受，正在发送 ${files.size} 个文件…")
            val n = TransferManager.receiveReadyAndSendFiles(server, files,
                onProgress = { p ->
                    val eff = effectiveProgress(p).coerceAtLeast(sendProgress)
                    sendProgress = eff
                    status("发送中 ${(eff * 100).toInt()}%", eff)
                },
                cancelled = { cancelled }, sid = sid)
            pendingServer = null
            localErrorReported = true
            sendProgress = 1.0
            status("已发送 $n 个文件到电脑", 1.0)
            runCatching {
                link.sendJson(Protocol.obj { put("t", "result"); put("id", SenderApp.instance.deviceId); put("ok", true); put("sid", sid); put("msg", "已发送 $n 个文件") })
            }
            ui { onFinished("已发送 $n 个文件到电脑", true) }
        } catch (e: Exception) {
            localErrorReported = true
            DbgLog.log("sendViaOpenServer error: ${e.stackTraceToString()}")
            closePendingServer()
            TransferManager.closeAllConnections()
            val friendly = friendlyError(e)
            runCatching {
                link.sendJson(Protocol.obj { put("t", "result"); put("id", SenderApp.instance.deviceId); put("ok", false); put("sid", sid); put("msg", friendly) })
            }
            ui { onFinished("发送失败：$friendly", false) }
        } finally {
            phase = "idle"
            busy = false
            scheduleWifiCleanup()
            resetTaskState()
        }
    }

    /** 手机 -> 电脑：用户点击圆形电脑图标后调用。 */
    fun sendToPc(peer: BlePeer) {
        if (pendingFiles.isEmpty()) {
            status("请先选择要发送的文件")
            return
        }
        if (busy) { status("当前已有传输任务进行中"); return }
        cancelPendingWifiCleanup()
        closePendingServer()
        busy = true
        cancelled = false
        localErrorReported = false
        outgoingAccepted = false
        phase = "connecting"
        activeDirection = "p2c"
        activeOutAddress = peer.address
        rememberPc(peer.address, peer.id.ifBlank { null })
        sendProgress = 0.0
        activeSid = java.util.UUID.randomUUID().toString().replace("-", "").take(8)
        val mySid = activeSid

        Thread {
            try {
                // 原生 Wi-Fi Direct：手机作为 P2P Client 接入电脑 GO 组，
                // 组建立后控制与传输全部走 P2P TCP，不依赖 BLE 写入。
                status("正在通过原生 Wi-Fi Direct 接入电脑…")
                val w = wifi?.connectToPc("") ?: throw IllegalStateException("Wi-Fi Direct 不可用")
                activeWifi = w
                val server = TransferManager.openServer(w.ip)
                pendingServer = server
                phase = "prompt"
                status("正在等待电脑确认接收 ${pendingFiles.size} 个文件…")

                val client = server.accept()
                pendingServer = null
                val input = client.getInputStream()
                val out = client.getOutputStream()
                val hello = Protocol.readLineExact(input)
                if (hello == null || !hello.contains("\"hello\"")) throw IllegalStateException("电脑未发送就绪信号")
                DbgLog.log("TCP 控制通道已建立: $hello")

                val filesJson = org.json.JSONArray()
                for (f in pendingFiles) filesJson.put(JSONObject().put("n", f.name).put("s", f.size))
                val startMsg = Protocol.obj {
                    put("t", "start")
                    put("dir", "p2c")
                    put("sid", mySid)
                    put("name", deviceName())
                    put("id", SenderApp.instance.deviceId)
                    put("count", pendingFiles.size)
                    put("files", filesJson)
                    put("ip", w.ip)
                    put("port", server.localPort)
                }
                Protocol.writeJsonLine(out, startMsg)
                val decision = Protocol.readLineExact(input)
                    ?: throw IllegalStateException("等待电脑接收确认时连接断开")
                if (!decision.contains("\"ok\":true")) {
                    phase = "idle"
                    busy = false
                    scheduleWifiCleanup()
                    status("电脑端已拒绝接收")
                    resetTaskState()
                    return@Thread
                }
                val ready = Protocol.readLineExact(input)
                    ?: throw IllegalStateException("电脑未发送传输就绪信号")
                phase = "transferring"
                status("正在发送 ${pendingFiles.size} 个文件…")
                val n = TransferManager.sendFilesStream(input, out, pendingFiles,
                    onProgress = { p ->
                        val eff = effectiveProgress(p).coerceAtLeast(sendProgress)
                        sendProgress = eff
                        status("发送中 ${(eff * 100).toInt()}%", eff)
                    },
                    cancelled = { cancelled }, sid = mySid)
                DbgLog.log("TCP 发送完成 $n 个文件")
                sendProgress = 1.0
                status("已发送 $n 个文件到电脑", 1.0)
                runCatching {
                    Protocol.writeJsonLine(out, Protocol.obj {
                        put("t", "result"); put("id", SenderApp.instance.deviceId)
                        put("ok", true); put("sid", mySid); put("msg", "已发送 $n 个文件")
                    })
                }
                phase = "idle"
                busy = false
                scheduleWifiCleanup()
                ui { onFinished("已发送 $n 个文件到电脑", true) }
                resetTaskState()
            } catch (e: Exception) {
                DbgLog.log("sendToPc error: ${e.stackTraceToString()}")
                phase = "idle"
                busy = false
                closePendingServer()
                scheduleWifiCleanup()
                status("发起发送失败：${friendlyError(e)}")
                resetTaskState()
            }
        }.start()
    }

    private fun connectWait(manager: BleManager, address: String): BleLink? {
        val latch = CountDownLatch(1)
        val ref = java.util.concurrent.atomic.AtomicReference<BleLink?>(null)
        manager.connectTo(address) { link -> ref.set(link); latch.countDown() }
        val link = if (latch.await(10, TimeUnit.SECONDS)) ref.get() else null
        // 一建立 GATT 连接立刻上报真实名称与唯一编码，避免电脑端先按无名入站链路显示「设备-xxxx」
        if (link != null) {
            runCatching {
                link.sendJson(Protocol.obj {
                    put("t", "hello"); put("name", deviceName()); put("id", SenderApp.instance.deviceId); put("role", "phone")
                })
            }
        }
        return link
    }

    private fun rememberPc(address: String, id: String? = null) {
        val prefs = heartbeatContext?.getSharedPreferences("sender_pc", Context.MODE_PRIVATE) ?: return
        prefs.edit().putString("last_address", address).apply {
            if (!id.isNullOrBlank()) putString("last_id", id)
        }.apply()
    }

    private fun savedPcAddress(): String? =
        heartbeatContext?.getSharedPreferences("sender_pc", Context.MODE_PRIVATE)
            ?.getString("last_address", null)

    private fun savedPcId(): String? =
        heartbeatContext?.getSharedPreferences("sender_pc", Context.MODE_PRIVATE)
            ?.getString("last_id", null)

    /** 按唯一编码优先解析电脑当前 MAC，避免电脑 BLE 随机 MAC 轮换后连错或重复识别。 */
    private fun resolvePcAddress(discovered: List<BlePeer>): String? {
        val savedId = savedPcId()
        val byId = discovered.firstOrNull { !savedId.isNullOrBlank() && it.id.equals(savedId, ignoreCase = true) }
        if (byId != null) {
            rememberPc(byId.address, byId.id.ifBlank { savedId })
            return byId.address
        }
        val best = discovered.firstOrNull()
        if (best != null) {
            rememberPc(best.address, best.id.ifBlank { null })
            return best.address
        }
        return savedPcAddress()
    }

    /** 空闲时每 8 秒维持与电脑的 BLE 连接并发送 hello，电脑端据此持续刷新手机图标。 */
    private fun maintainPcLink() {
        val m = ble ?: return
        if (busy) return
        val discovered = m.recentPeers()
        val address = resolvePcAddress(discovered) ?: return
        val existing = m.activeOutboundLink()
        if (existing != null && existing.address == address) {
            Thread {
                runCatching {
                    existing.sendJson(Protocol.obj {
                        put("t", "hello"); put("name", deviceName()); put("id", SenderApp.instance.deviceId); put("role", "phone")
                    })
                }
            }.start()
            return
        }
        if (heartbeatConnecting) return
        heartbeatConnecting = true
        Thread {
            try {
                val link = connectWait(m, address)
                if (link != null) {
                    heartbeatFailCount = 0
                    lastFailedPcAddress = null
                    DbgLog.log("heartbeat 已连接电脑 $address")
                } else {
                    heartbeatFailCount++
                    DbgLog.log("heartbeat 暂未连上电脑 $address 连续失败=$heartbeatFailCount")
                    // 连续两次连不上说明电脑 BLE 随机 MAC 已轮换或电脑端刚重启，清掉过期地址并强制重扫
                    if (heartbeatFailCount >= 2) {
                        heartbeatFailCount = 0
                        if (address == lastFailedPcAddress || discovered.isEmpty()) {
                            heartbeatContext?.getSharedPreferences("sender_pc", Context.MODE_PRIVATE)
                                ?.edit()?.remove("last_address")?.apply()
                        }
                        lastFailedPcAddress = address
                        m.forceRescan()
                    }
                }
            } finally {
                heartbeatConnecting = false
            }
        }.start()
    }

    /** 当前是否正在向指定电脑发送（含等待对方确认阶段），用于图标上的状态显示与点击取消。 */
    fun isSendingTo(peer: BlePeer): Boolean =
        busy && activeDirection == "p2c" && activeOutAddress == peer.address

    fun isWaitingForAccept(peer: BlePeer): Boolean =
        isSendingTo(peer) && (phase == "connecting" || phase == "prompt")

    /** 再次点击同一电脑图标：终止当前发送，通知电脑取消，双端恢复初始状态。 */
    fun cancelCurrentTransfer(peer: BlePeer) {
        if (!isSendingTo(peer)) return
        val link = activeLink
        val mySid = activeSid
        cancelled = true
        phase = "idle"
        Thread {
            if (link != null && mySid.isNotEmpty()) {
                runCatching { link.sendJson(Protocol.obj { put("t", "cancel"); put("id", SenderApp.instance.deviceId); put("sid", mySid) }) }
                Thread.sleep(200)
            }
            closePendingServer()
            TransferManager.closeAllConnections()
            busy = false
            scheduleWifiCleanup()
            main.post {
                status("已取消发送")
                resetTaskState()
            }
        }.start()
    }

    /** 传输结束（成功/失败/拒绝/取消）：清空待发送任务并让界面恢复初始状态。 */
    private fun resetTaskState() {
        pendingFiles = emptyList()
        activeSid = ""
        activeWifi = null
        outgoingAccepted = false
        localErrorReported = false
        cancelled = false
        activeDirection = ""
        activeOutAddress = ""
        sendProgress = 0.0
        remoteProgress = -1.0
        remoteProgressAt = 0L
        lastBleProgressSent = -1.0
        lastBleProgressSentAt = 0L
        ui { onTaskCleared() }
    }

    private fun closePendingServer() {
        try { pendingServer?.close() } catch (_: Exception) { }
        pendingServer = null
        TransferManager.closeActiveServer()
    }

    private fun cancelPendingWifiCleanup() {
        wifiCleanupGen.incrementAndGet()
    }

    /** 延迟 8 秒再移除 Wi-Fi Direct 组，确保最后的 TCP ok 确认帧与关闭包已送达；期间新会话开始则自动作废本次清理。 */
    private fun scheduleWifiCleanup() {
        closePendingServer()
        TransferManager.closeAllConnections()
        val gen = wifiCleanupGen.incrementAndGet()
        Thread {
            try { Thread.sleep(8000) } catch (_: InterruptedException) { return@Thread }
            if (gen == wifiCleanupGen.get() && !busy) {
                try { wifi?.removeGroup() } catch (_: Exception) { }
                activeWifi = null
                // Wi-Fi Direct 组释放后恢复 BLE 广播，确保电脑端重新发现手机
                runCatching { ble?.restartAdvertising() }
            }
        }.start()
    }

    private fun friendlyError(e: Throwable): String {
        if (TransferManager.stallDetected) return "传输中断：Wi‑Fi Direct 长时间无响应，已自动取消"
        if (e is SocketTimeoutException) return "网络响应超时"
        val m = e.message ?: return e.javaClass.simpleName
        return when {
            m.contains("Broken pipe", ignoreCase = true) -> "连接断开（对方已提前关闭连接）"
            m.contains("Connection reset", ignoreCase = true) || m.contains("ECONNRESET", ignoreCase = true) ->
                "对方强制断开了连接（可能对方端报错或 Wi-Fi Direct 断开）"
            m.contains("ETIMEDOUT", ignoreCase = true) || m.contains("timed out", ignoreCase = true) -> "连接或网络响应超时"
            m.contains("ECONNREFUSED", ignoreCase = true) || m.contains("Connection refused", ignoreCase = true) ->
                "对方端口未开放或已关闭（连接被拒绝）"
            else -> m
        }
    }
}
