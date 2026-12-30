@file:Suppress("DEPRECATION")
package com.sender.app

import android.annotation.SuppressLint
import android.bluetooth.BluetoothAdapter
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothGatt
import android.bluetooth.BluetoothGattCallback
import android.bluetooth.BluetoothGattCharacteristic
import android.bluetooth.BluetoothGattDescriptor
import android.bluetooth.BluetoothGattServer
import android.bluetooth.BluetoothGattServerCallback
import android.bluetooth.BluetoothGattService
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothProfile
import android.bluetooth.le.AdvertiseCallback
import android.bluetooth.le.AdvertiseData
import android.bluetooth.le.AdvertiseSettings
import android.bluetooth.le.ScanCallback
import android.bluetooth.le.ScanFilter
import android.bluetooth.le.ScanResult
import android.bluetooth.le.ScanSettings
import android.content.Context
import android.os.Build
import android.os.ParcelUuid
import org.json.JSONObject
import java.util.ArrayDeque

data class BlePeer(
    val address: String,
    val name: String,
    val rssi: Int,
    val id: String = "",
    val seenAt: Long = System.currentTimeMillis()
)

/** 一条 BLE 逻辑连接：出站 = 手机 GATT Client，入站 = 手机 GATT Server。 */
abstract class BleLink(
    val address: String,
    val isOutbound: Boolean,
    private val onMessage: (BleLink, JSONObject) -> Unit,
    private val onClosed: (BleLink) -> Unit
) {
    private val framer = Protocol.BleFramer { bytes ->
        try { onMessage(this, JSONObject(String(bytes, Charsets.UTF_8))) }
        catch (e: Exception) { android.util.Log.w("SenderBle", "JSON parse error", e) }
    }
    private var msgId = 0

    @Synchronized
    fun sendJson(json: JSONObject) {
        val payload = json.toString().toByteArray(Charsets.UTF_8)
        msgId = (msgId + 1) and 0xFFFF
        for (pkt in Protocol.splitBleMessage(payload, msgId)) sendPacket(pkt)
    }

    private val closedFlag = java.util.concurrent.atomic.AtomicBoolean(false)
    fun feed(packet: ByteArray) = framer.feed(packet)
    fun isClosed(): Boolean = closedFlag.get()
    fun notifyClosed() { if (closedFlag.compareAndSet(false, true)) onClosed(this) }
    protected abstract fun sendPacket(packet: ByteArray)
}

class BleManager(
    private val context: Context,
    private val onPeer: (BlePeer) -> Unit,
    private val onMessage: (BleLink, JSONObject) -> Unit,
    private val onLinkReady: (BleLink) -> Unit,
    private val onLinkClosed: (BleLink) -> Unit,
    private val onError: (String) -> Unit = {}
) {
    private val btManager = context.getSystemService(Context.BLUETOOTH_SERVICE) as BluetoothManager
    private val adapter: BluetoothAdapter? = btManager.adapter
    private var scanner = adapter?.bluetoothLeScanner
    private var advertiser = adapter?.bluetoothLeAdvertiser

    private var gattServer: BluetoothGattServer? = null
    private var ctrlCharacteristic: BluetoothGattCharacteristic? = null
    private var clientGatt: BluetoothGatt? = null
    private var clientCtrl: BluetoothGattCharacteristic? = null

    private val inboundLinks = HashMap<String, InboundLink>()
    private var outboundLink: OutboundLink? = null
    private val peers = HashMap<String, BlePeer>()
    @Volatile private var started = false
    @Volatile private var advertising = false
    @Volatile private var scanning = false
    @Volatile private var lastAdvSuccessAt = 0L
    @Volatile private var lastAdvTryAt = 0L
    @Volatile private var lastScanTryAt = 0L
    @Volatile private var scanFailCount = 0
    @Volatile var totalScanCount = 0
        private set

    companion object {
        private val LinkHandler = android.os.Handler(android.os.Looper.getMainLooper())
    }

    /** 广播看门狗：部分手机在建立 BLE 连接或开启 Wi-Fi Direct 后会静默暂停广播，
     *  但回调状态仍停留在已成功。定期重启广播，确保电脑端始终能发现手机。 */
    private val advHealthRunnable = object : Runnable {
        override fun run() {
            if (!started) return
            try {
                val now = System.currentTimeMillis()
                if (adapter?.isEnabled != true) {
                    advertising = false
                    scanning = false
                } else {
                    if (!advertising) startAdvertising(force = true)
                    else if (now - lastAdvSuccessAt > 25000L) restartAdvertising()
                    if (!scanning) startScanning(force = true)
                }
            } catch (e: Exception) {
                DbgLog.log("advHealth error: ${e.message}")
            }
            LinkHandler.postDelayed(this, 5000)
        }
    }

    @SuppressLint("MissingPermission")
    fun deviceName(): String {
        val name = try {
            android.provider.Settings.Global.getString(context.contentResolver, "device_name")
        } catch (_: Exception) { null }
        return name?.takeIf { it.isNotBlank() } ?: (adapter?.name ?: Build.MODEL)
    }

    @SuppressLint("MissingPermission")
    fun start() {
        if (started) return
        if (adapter == null || !adapter.isEnabled) throw IllegalStateException("请先开启手机蓝牙")
        scanner = adapter.bluetoothLeScanner
        advertiser = adapter.bluetoothLeAdvertiser
        started = true
        setupGattServer()
        runCatching { startAdvertising(force = true) }
            .onFailure { DbgLog.log("startAdvertising error: ${it.message}") }
        runCatching { startScanning(force = true) }
            .onFailure { DbgLog.log("startScanning error: ${it.message}") }
        LinkHandler.removeCallbacks(advHealthRunnable)
        LinkHandler.postDelayed(advHealthRunnable, 5000)
    }

    /** 强制重启 BLE 广播，用于传输结束、蓝牙连接断开或广播异常后恢复被电脑发现的能力。 */
    @Synchronized
    fun restartAdvertising() {
        if (!started) return
        try { advertiser?.stopAdvertising(advertiseCallback) } catch (_: Exception) { }
        advertising = false
        lastAdvSuccessAt = 0L
        lastAdvTryAt = 0L
        startAdvertising(force = true)
    }

    @SuppressLint("MissingPermission")
    private fun setupGattServer() {
        val server = btManager.openGattServer(context, serverCallback)
        gattServer = server

        val ctrl = BluetoothGattCharacteristic(
            Protocol.CTRL_UUID,
            BluetoothGattCharacteristic.PROPERTY_READ or
                BluetoothGattCharacteristic.PROPERTY_WRITE or
                BluetoothGattCharacteristic.PROPERTY_NOTIFY,
            BluetoothGattCharacteristic.PERMISSION_READ or BluetoothGattCharacteristic.PERMISSION_WRITE
        )
        ctrl.addDescriptor(
            BluetoothGattDescriptor(
                Protocol.CCCD_UUID,
                BluetoothGattDescriptor.PERMISSION_READ or BluetoothGattDescriptor.PERMISSION_WRITE
            )
        )
        val nameChar = BluetoothGattCharacteristic(
            Protocol.NAME_UUID,
            BluetoothGattCharacteristic.PROPERTY_READ,
            BluetoothGattCharacteristic.PERMISSION_READ
        )
        nameChar.value = deviceName().toByteArray(Charsets.UTF_8)

        val service = BluetoothGattService(Protocol.SERVICE_UUID, BluetoothGattService.SERVICE_TYPE_PRIMARY)
        service.addCharacteristic(ctrl)
        service.addCharacteristic(nameChar)
        ctrlCharacteristic = ctrl
        server.addService(service)
    }

    private val advertiseCallback = object : AdvertiseCallback() {
        override fun onStartSuccess(settingsInEffect: AdvertiseSettings?) {
            advertising = true
            lastAdvSuccessAt = System.currentTimeMillis()
        }
        override fun onStartFailure(errorCode: Int) {
            advertising = false
            lastAdvSuccessAt = 0L
            android.util.Log.e("SenderBle", "Advertise failed: $errorCode")
            DbgLog.log("Advertise failed: $errorCode")
            // 错误码 2=TOO_MANY_ADVERTISERS / 1=DATA_TOO_LARGE / 3=ALREADY_STARTED / 4=INTERNAL_ERROR
            if (errorCode == 3) {
                advertising = true
            } else if (errorCode == 1 || errorCode == 2) {
                // 广播不是发现电脑的必要条件（另有 BLE 心跳保活），只记录日志不覆盖界面状态
                DbgLog.log("BLE 广播资源不足，改由 BLE 心跳保活维持电脑端可见（error=$errorCode）")
            }
        }
    }

    @SuppressLint("MissingPermission")
    private fun startAdvertising(force: Boolean = false) {
        val now = System.currentTimeMillis()
        if (!force && (advertising || now - lastAdvTryAt < 5000)) return
        lastAdvTryAt = now
        // 用 128 位 Service Data 同时携带服务 UUID 与 8 字节持久化设备 ID（总长 29B ≤ 31B）。
        // 这样即使 Android 重启后 BLE 随机 MAC 变化，电脑端也能按设备 ID 去重，不会显示成两台手机。
        val idBytes = SenderApp.instance.deviceId.toByteArray(Charsets.US_ASCII)
        val adv = AdvertiseData.Builder()
            .addServiceData(ParcelUuid(Protocol.SERVICE_UUID), idBytes)
            .setIncludeDeviceName(false)
            .build()
        val scanResp = AdvertiseData.Builder()
            .setIncludeDeviceName(true)
            .build()
        val settings = AdvertiseSettings.Builder()
            .setAdvertiseMode(AdvertiseSettings.ADVERTISE_MODE_LOW_LATENCY)
            .setConnectable(true)
            .setTimeout(0)
            .setTxPowerLevel(AdvertiseSettings.ADVERTISE_TX_POWER_HIGH)
            .build()
        val ad = advertiser ?: throw IllegalStateException("本机不支持 BLE 广播")
        ad.startAdvertising(settings, adv, scanResp, advertiseCallback)
    }

    // 服务 UUID 的 16 字节 BLE 小端格式（用于原始广播字节兜底匹配，避免各 ROM 对 0x21 段解析差异）
    private val serviceUuidLe: ByteArray by lazy {
        val s = Protocol.SERVICE_UUID.toString().replace("-", "")
        val be = ByteArray(16) { i -> s.substring(i * 2, i * 2 + 2).toInt(16).toByte() }
        byteArrayOf(
            be[3], be[2], be[1], be[0],
            be[5], be[4],
            be[7], be[6],
            be[8], be[9], be[10], be[11], be[12], be[13], be[14], be[15]
        )
    }

    private fun ByteArray.containsSubarray(needle: ByteArray): Boolean {
        if (size < needle.size) return false
        for (i in 0..(size - needle.size)) {
            var ok = true
            for (j in needle.indices) if (this[i + j] != needle[j]) { ok = false; break }
            if (ok) return true
        }
        return false
    }

    @SuppressLint("MissingPermission")
    private fun startScanning(force: Boolean = false) {
        val now = System.currentTimeMillis()
        if (!force && (scanning || now - lastScanTryAt < 5000)) return
        lastScanTryAt = now
        // 不使用系统 ScanFilter：不同厂商对 0x21(Service Data) 的过滤实现不一致，手动匹配更稳。
        val settings = ScanSettings.Builder()
            .setScanMode(ScanSettings.SCAN_MODE_LOW_LATENCY)
            .setCallbackType(ScanSettings.CALLBACK_TYPE_ALL_MATCHES)
            .build()
        val sc = scanner ?: throw IllegalStateException("本机不支持 BLE 扫描")
        try {
            sc.startScan(null, settings, scanCallback)
            scanning = true
        } catch (e: Exception) {
            scanning = false
            DbgLog.log("startScan exception: ${e.message}")
        }
    }

    /** 定期健康检查：扫描或广播意外掉线时自动恢复，避免互相列表突然变空。 */
    @SuppressLint("MissingPermission")
    fun ensureHealthy() {
        if (!started) return
        try {
            if (adapter?.isEnabled != true) { scanning = false; advertising = false; return }
            scanner = adapter.bluetoothLeScanner
            advertiser = adapter.bluetoothLeAdvertiser
            if (!advertising) startAdvertising()
            if (!scanning) startScanning()
        } catch (e: Exception) {
            DbgLog.log("ensureHealthy error: ${e.message}")
        }
    }

    private val scanCallback = object : ScanCallback() {
        @SuppressLint("MissingPermission")
        @Synchronized
        override fun onScanResult(callbackType: Int, result: ScanResult) {
            scanFailCount = 0
            totalScanCount++
            val record = result.scanRecord
            val targetUuid = ParcelUuid(Protocol.SERVICE_UUID)
            val raw = record?.bytes
            val advName = record?.deviceName?.takeIf { it.isNotBlank() }
            val matched = record?.serviceUuids?.contains(targetUuid) == true ||
                record?.serviceData?.containsKey(targetUuid) == true ||
                (raw != null && raw.containsSubarray(serviceUuidLe)) ||
                (advName?.startsWith("SDR-", ignoreCase = true) == true)
            if (!matched) return
            val dev = result.device
            val prev = peers[dev.address]
            val fallback = "电脑-" + dev.address.replace(":", "").takeLast(4)
            val cachedName = try { dev.name } catch (_: SecurityException) { null }
            // 优先用本次广播 LocalName；若当前是 ADV_IND（无名字）则保留已缓存的真实名字，避免闪退成代号
            val cleanAdvName = advName?.removePrefix("SDR-")?.takeIf { it.isNotBlank() }
            val keepPrev = prev?.name?.takeIf { it.isNotBlank() && it != prev.address && !it.startsWith("电脑-") }
            val name = cleanAdvName ?: cachedName?.takeIf { !it.isNullOrBlank() } ?: keepPrev ?: fallback
            val parsedId = parseAdvDeviceId(record)
            val id = parsedId ?: prev?.id.orEmpty()
            val identity = peerIdentity(BlePeer(dev.address, name, result.rssi, id))
            // 同一台电脑 BLE 随机 MAC 轮换后只保留最新地址，避免发现成两台设备
            if (parsedId != null || cleanAdvName != null) {
                peers.filter { (addr, p) -> addr != dev.address && peerIdentity(p) == identity }
                    .map { it.key }.forEach { peers.remove(it) }
            }
            val peer = BlePeer(dev.address, name, result.rssi, id)
            if (prev == null || prev.name != peer.name || prev.id != peer.id ||
                kotlin.math.abs(prev.rssi - peer.rssi) >= 3 || System.currentTimeMillis() - prev.seenAt > 1500) {
                peers[dev.address] = peer
                onPeer(peer)
            } else {
                peers[dev.address] = peer.copy(seenAt = System.currentTimeMillis())
            }
        }

        override fun onScanFailed(errorCode: Int) {
            scanning = false
            scanFailCount++
            android.util.Log.e("SenderBle", "Scan failed: $errorCode (count=$scanFailCount)")
            DbgLog.log("Scan failed: $errorCode")
            if (errorCode == 1) {
                // SCAN_FAILED_ALREADY_STARTED：系统其实已在扫描中，视为正常
                scanning = true
                return
            }
            // 短暂失败后自动重试；连续失败多次才提示用户（避免偶发内部错误覆盖传输状态）
            LinkHandler.postDelayed({
                if (started && !scanning) runCatching { startScanning(force = true) }
            }, 3000)
            if (scanFailCount >= 6) {
                scanFailCount = 0
                onError("手机蓝牙扫描持续失败（错误码 $errorCode），请开关一次蓝牙后重进软件")
            }
        }
    }

    /** 从广播 Service Data 中提取对端持久化 8 位唯一编码（若对端支持）。 */
    private fun parseAdvDeviceId(record: android.bluetooth.le.ScanRecord?): String? {
        if (record == null) return null
        val uuid = ParcelUuid(Protocol.SERVICE_UUID)
        val data = record.serviceData?.get(uuid)
        if (data != null && data.size >= 8) {
            val text = String(data, 0, minOf(8, data.size), Charsets.US_ASCII)
            if (text.length == 8 && text.all { it.isDigit() || it in 'A'..'F' || it in 'a'..'f' })
                return text.uppercase()
        }
        val raw = record.bytes ?: return null
        for (i in 0..(raw.size - 26)) {
            if (raw[i] != 0x21.toByte() || raw[i + 1] != 25.toByte()) continue
            if (!raw.copyOfRange(i + 2, i + 18).contentEquals(serviceUuidLe)) continue
            val text = String(raw, i + 18, 8, Charsets.US_ASCII)
            if (text.all { it.isDigit() || it in 'A'..'F' || it in 'a'..'f' }) return text.uppercase()
        }
        return null
    }

    /** 发现去重键：唯一编码 > 真实设备名 > MAC。 */
    private fun peerIdentity(p: BlePeer): String = when {
        p.id.isNotBlank() -> "P:${p.id.uppercase()}"
        p.name.isNotBlank() && !p.name.startsWith("电脑-") && p.name != p.address -> "N:${p.name.uppercase()}"
        else -> "A:${p.address}"
    }

    /** 收到 hello / hello_ack / start 握手后用对端真实名称与唯一编码升级并去重。 */
    @Synchronized
    fun updatePeerInfo(address: String, name: String, id: String = "") {
        if (name.isBlank() && id.isBlank()) return
        val prev = peers[address]
        val cleanId = id.trim().uppercase().takeIf { it.isNotBlank() } ?: prev?.id.orEmpty()
        val cleanName = name.removePrefix("SDR-").trim().ifBlank { prev?.name ?: address }
        val identity = peerIdentity(BlePeer(address, cleanName, prev?.rssi ?: -55, cleanId))
        peers.filter { (addr, p) -> addr != address && peerIdentity(p) == identity }
            .map { it.key }.forEach { peers.remove(it) }
        val updated = BlePeer(address, cleanName, prev?.rssi ?: -55, cleanId)
        peers[address] = updated
        onPeer(updated)
    }

    fun updatePeerName(address: String, name: String) = updatePeerInfo(address, name)

    /** 最近发现的电脑列表（超过 20 秒未收到的自动视为离线，避免短暂信道竞争导致图标闪没）。 */
    @Synchronized
    fun recentPeers(): List<BlePeer> {
        val now = System.currentTimeMillis()
        return peers.values.filter { now - it.seenAt < 20000 }.sortedByDescending { it.rssi }
    }

    /** 电脑 BLE 随机 MAC 轮换或进程重启后清空过期扫描缓存并强制重新扫描。 */
    @Synchronized
    fun forceRescan() {
        peers.clear()
        runCatching { startScanning(force = true) }
    }

    private val serverCallback = object : BluetoothGattServerCallback() {
        @SuppressLint("MissingPermission")
        override fun onConnectionStateChange(device: BluetoothDevice, status: Int, newState: Int) {
            if (newState == BluetoothProfile.STATE_DISCONNECTED) {
                inboundLinks.remove(device.address)?.notifyClosed()
            }
        }

        @SuppressLint("MissingPermission")
        override fun onCharacteristicWriteRequest(
            device: BluetoothDevice, requestId: Int, characteristic: BluetoothGattCharacteristic,
            preparedWrite: Boolean, responseNeeded: Boolean, offset: Int, value: ByteArray
        ) {
            if (responseNeeded) gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, 0, null)
            if (characteristic.uuid == Protocol.CTRL_UUID) {
                getOrCreateInboundLink(device).feed(value)
            }
        }

        @SuppressLint("MissingPermission")
        override fun onCharacteristicReadRequest(
            device: BluetoothDevice, requestId: Int, offset: Int, characteristic: BluetoothGattCharacteristic
        ) {
            val payload = deviceName().toByteArray(Charsets.UTF_8)
            val slice = if (offset < payload.size) payload.copyOfRange(offset, payload.size) else ByteArray(0)
            gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, 0, slice)
        }

        @SuppressLint("MissingPermission")
        override fun onDescriptorWriteRequest(
            device: BluetoothDevice, requestId: Int, descriptor: BluetoothGattDescriptor,
            preparedWrite: Boolean, responseNeeded: Boolean, offset: Int, value: ByteArray
        ) {
            if (responseNeeded) gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, 0, null)
        }
    }

    @SuppressLint("MissingPermission")
    private fun getOrCreateInboundLink(device: BluetoothDevice): InboundLink {
        return synchronized(inboundLinks) {
            inboundLinks[device.address] ?: InboundLink(device, onMessage, onLinkClosed).also {
                inboundLinks[device.address] = it
                onLinkReady(it)
            }
        }
    }

    private inner class InboundLink(
        private val device: BluetoothDevice,
        msgHandler: (BleLink, JSONObject) -> Unit,
        closedHandler: (BleLink) -> Unit
    ) : BleLink(device.address, false, msgHandler, closedHandler) {
        @SuppressLint("MissingPermission")
        override fun sendPacket(packet: ByteArray) {
            val ch = ctrlCharacteristic ?: return
            var ok = false
            for (attempt in 0 until 3) {
                ok = if (Build.VERSION.SDK_INT >= 33) {
                    gattServer?.notifyCharacteristicChanged(device, ch, false, packet) == BluetoothGatt.GATT_SUCCESS
                } else {
                    @Suppress("DEPRECATION")
                    ch.value = packet
                    @Suppress("DEPRECATION")
                    gattServer?.notifyCharacteristicChanged(device, ch, false) == true
                }
                if (ok) break
                // 通知拥塞时短暂等待重试，避免直接丢包导致整条 JSON 分片永远拼不完整
                Thread.sleep(30)
            }
            if (!ok) android.util.Log.w("SenderBle", "notify failed for ${device.address}")
            Thread.sleep(12)
        }
    }

    private val pendingConnects = HashMap<String, java.util.concurrent.CountDownLatch>()

    /** 手机作为 GATT Client 主动连接电脑。连接成功后通过回调给出出站链路。 */
    @SuppressLint("MissingPermission")
    fun connectTo(address: String, onReady: (BleLink?) -> Unit) {
        val device = try { adapter?.getRemoteDevice(address) } catch (_: Exception) { null }
        if (device == null) { onReady(null); return }

        // 同一目标已有出站连接时直接复用，避免重复 connectGatt 造成回调串线和 GATT 句柄泄漏
        val existing = outboundLink
        if (existing != null && existing.address == address && !existing.isClosed()) {
            onReady(existing)
            return
        }

        // 同一地址已有 connectGatt 正在进行时，复用同一次连接结果，绝不再发第二个并行 GATT 连接
        val myPending = java.util.concurrent.CountDownLatch(1)
        val otherPending = synchronized(this) {
            val p = pendingConnects[address]
            if (p == null) pendingConnects[address] = myPending
            p
        }
        if (otherPending != null) {
            Thread {
                otherPending.await(10, java.util.concurrent.TimeUnit.SECONDS)
                val link = outboundLink?.takeIf { it.address == address && !it.isClosed() }
                onReady(link)
            }.start()
            return
        }
        try {
            connectToInternal(address, device, onReady)
        } finally {
            synchronized(this) { if (pendingConnects[address] === myPending) pendingConnects.remove(address) }
            myPending.countDown()
        }
    }

    @SuppressLint("MissingPermission")
    private fun connectToInternal(address: String, device: android.bluetooth.BluetoothDevice, onReady: (BleLink?) -> Unit) {
        // 切换目标地址前彻底释放旧 GATT 客户端，避免多个并行连接导致 Windows 返回 GATT_ERR_UNLIKELY
        val prevLink = outboundLink
        val prevGatt = clientGatt
        outboundLink = null
        clientGatt = null
        if (prevLink != null && prevLink.address != address) prevLink.notifyClosed()
        if (prevGatt != null && prevLink?.address != address) {
            try { prevGatt.disconnect(); prevGatt.close() } catch (_: Exception) { }
        }

        val readySignaled = java.util.concurrent.atomic.AtomicBoolean(false)
        var myLink: OutboundLink? = null
        var gattRef: BluetoothGatt? = null
        fun signalReady(link: BleLink?) {
            if (readySignaled.compareAndSet(false, true)) onReady(link)
        }

        val callback = object : BluetoothGattCallback() {
            @SuppressLint("MissingPermission")
            override fun onConnectionStateChange(g: BluetoothGatt, status: Int, newState: Int) {
                if (newState == BluetoothProfile.STATE_CONNECTED) {
                    clientGatt = g
                    try { g.discoverServices() } catch (_: Exception) { signalReady(null) }
                } else if (newState == BluetoothProfile.STATE_DISCONNECTED) {
                    myLink?.notifyClosed()
                    if (outboundLink === myLink) outboundLink = null
                    if (clientGatt === g) clientGatt = null
                    if (gattRef === g) gattRef = null
                    signalReady(null)
                    try { g.close() } catch (_: Exception) { }
                }
            }

            @SuppressLint("MissingPermission")
            override fun onServicesDiscovered(g: BluetoothGatt, status: Int) {
                if (status != BluetoothGatt.GATT_SUCCESS) {
                    signalReady(null)
                    try { g.disconnect(); g.close() } catch (_: Exception) { }
                    return
                }
                val svc = g.getService(Protocol.SERVICE_UUID)
                val ctrl = svc?.getCharacteristic(Protocol.CTRL_UUID)
                if (ctrl == null) {
                    signalReady(null)
                    try { g.disconnect(); g.close() } catch (_: Exception) { }
                    return
                }
                clientCtrl = ctrl
                try { g.setCharacteristicNotification(ctrl, true) } catch (_: Exception) { }
                val link = OutboundLink(address, g, ctrl, onMessage, onLinkClosed) { dead ->
                    DbgLog.log("connectTo $address BLE 写入连续失败，关闭链路并重连")
                    myLink = null
                    if (outboundLink === dead) outboundLink = null
                    dead.notifyClosed()
                    try { g.disconnect(); g.close() } catch (_: Exception) { }
                }
                myLink = link
                outboundLink = link
                val cccd = ctrl.getDescriptor(Protocol.CCCD_UUID)
                if (cccd != null) {
                    try {
                        if (Build.VERSION.SDK_INT >= 33) {
                            g.writeDescriptor(cccd, BluetoothGattDescriptor.ENABLE_NOTIFICATION_VALUE)
                        } else {
                            @Suppress("DEPRECATION")
                            cccd.value = BluetoothGattDescriptor.ENABLE_NOTIFICATION_VALUE
                            @Suppress("DEPRECATION")
                            g.writeDescriptor(cccd)
                        }
                    } catch (_: Exception) { }
                    // 必须等 CCCD 订阅被电脑确认后才能视为链路就绪，否则电脑端 Notify 会报"无订阅"
                    LinkHandler.postDelayed({
                        if (readySignaled.get()) return@postDelayed
                        DbgLog.log("connectTo $address CCCD 订阅超时，关闭链路")
                        myLink?.notifyClosed()
                        if (outboundLink === link) outboundLink = null
                        signalReady(null)
                        try { g.disconnect(); g.close() } catch (_: Exception) { }
                    }, 4000)
                } else {
                    DbgLog.log("connectTo $address 缺少 CCCD 描述符")
                    signalReady(null)
                    try { g.disconnect(); g.close() } catch (_: Exception) { }
                }
            }

            override fun onDescriptorWrite(g: BluetoothGatt, descriptor: BluetoothGattDescriptor, status: Int) {
                if (descriptor.uuid == Protocol.CCCD_UUID) {
                    val link = myLink
                    if (status == BluetoothGatt.GATT_SUCCESS && link != null) {
                        signalReady(link)
                    } else {
                        DbgLog.log("connectTo $address CCCD 订阅失败 status=$status")
                        link?.notifyClosed()
                        if (outboundLink === link) outboundLink = null
                        signalReady(null)
                        try { g.disconnect(); g.close() } catch (_: Exception) { }
                    }
                }
            }

            @SuppressLint("MissingPermission")
            override fun onCharacteristicChanged(
                g: BluetoothGatt, characteristic: BluetoothGattCharacteristic, value: ByteArray
            ) {
                if (characteristic.uuid == Protocol.CTRL_UUID) myLink?.feed(value)
            }

            @SuppressLint("MissingPermission")
            @Suppress("DEPRECATION", "OVERRIDE_DEPRECATION")
            override fun onCharacteristicChanged(g: BluetoothGatt, characteristic: BluetoothGattCharacteristic) {
                if (characteristic.uuid == Protocol.CTRL_UUID) myLink?.feed(characteristic.value)
            }

            @SuppressLint("MissingPermission")
            override fun onCharacteristicWrite(g: BluetoothGatt, characteristic: BluetoothGattCharacteristic, status: Int) {
                myLink?.onWriteFinished(status == BluetoothGatt.GATT_SUCCESS)
            }
        }

        val gatt = try {
            device.connectGatt(context, false, callback, BluetoothDevice.TRANSPORT_LE)
        } catch (e: Exception) {
            DbgLog.log("connectGatt exception: ${e.message}")
            null
        }
        if (gatt == null) { onReady(null); return }
        gattRef = gatt
        // 15 秒未完成服务发现则彻底关闭 GATT，防止超时后句柄残留耗尽手机蓝牙连接数
        LinkHandler.postDelayed({
            if (!readySignaled.get()) {
                DbgLog.log("connectTo $address timeout, closing leaked GATT")
                signalReady(null)
                try { gatt.disconnect(); gatt.close() } catch (_: Exception) { }
            }
        }, 8000)
    }

    fun activeOutboundLink(): BleLink? = outboundLink?.takeIf { !it.isClosed() }

    private inner class OutboundLink(
        address: String,
        private val gatt: BluetoothGatt,
        private val ctrl: BluetoothGattCharacteristic,
        msgHandler: (BleLink, JSONObject) -> Unit,
        closedHandler: (BleLink) -> Unit,
        private val onFatalWrite: (BleLink) -> Unit
    ) : BleLink(address, true, msgHandler, closedHandler) {
        private val queue = ArrayDeque<ByteArray>()
        private var writing = false
        private var currentPkt: ByteArray? = null
        private var retryLeft = 0

        @Synchronized
        override fun sendPacket(packet: ByteArray) {
            queue.addLast(packet)
            pump()
        }

        @SuppressLint("MissingPermission")
        @Synchronized
        fun onWriteFinished(success: Boolean) {
            writing = false
            if (!success && currentPkt != null) {
                if (retryLeft > 0) {
                    retryLeft--
                    LinkHandler.postDelayed({ pump() }, 100)
                    return
                }
                // 连续写入失败（例如 Windows 返回 GATT_ERR_UNLIKELY）：链路已失效，必须彻底断开重建
                currentPkt = null
                queue.clear()
                onFatalWrite(this)
                return
            }
            currentPkt = null
            pump()
        }

        @SuppressLint("MissingPermission")
        @Synchronized
        private fun pump() {
            if (writing) return
            if (currentPkt == null) {
                if (queue.isEmpty()) return
                currentPkt = queue.removeFirst()
                retryLeft = 3
            }
            val pkt = currentPkt ?: return
            writing = true
            val ok = try {
                if (Build.VERSION.SDK_INT >= 33) {
                    gatt.writeCharacteristic(ctrl, pkt, BluetoothGattCharacteristic.WRITE_TYPE_DEFAULT) == BluetoothGatt.GATT_SUCCESS
                } else {
                    @Suppress("DEPRECATION")
                    ctrl.value = pkt
                    @Suppress("DEPRECATION")
                    gatt.writeCharacteristic(ctrl)
                }
            } catch (_: Exception) { false }
            if (!ok) {
                writing = false
                if (retryLeft > 0) {
                    retryLeft--
                    LinkHandler.postDelayed({ pump() }, 60)
                } else {
                    currentPkt = null
                }
            }
        }
    }

    fun stop() {
        started = false
        LinkHandler.removeCallbacks(advHealthRunnable)
        try { if (scanning) scanner?.stopScan(scanCallback) } catch (_: Exception) { }
        try { advertiser?.stopAdvertising(advertiseCallback) } catch (_: Exception) { }
        try { gattServer?.close() } catch (_: Exception) { }
        try { clientGatt?.close() } catch (_: Exception) { }
    }
}
