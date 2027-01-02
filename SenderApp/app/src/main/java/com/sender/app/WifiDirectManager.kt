package com.sender.app

import android.content.Context
import android.net.wifi.p2p.WifiP2pConfig
import android.net.wifi.p2p.WifiP2pDevice
import android.net.wifi.p2p.WifiP2pInfo
import android.net.wifi.p2p.WifiP2pManager
import android.os.Handler
import android.os.Looper
import java.net.NetworkInterface
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference

/**
 * 标准 Wi-Fi Direct P2P Client：
 * Windows 常驻发布原生 WFD GO 广告，本端通过 discoverPeers 发现后以 P2P 协商接入，
 * 不创建手机热点、不使用「电脑连手机 Wi-Fi 热点」的兼容模式。
 */
class WifiDirectManager(private val context: Context) {
    private val manager = context.getSystemService(Context.WIFI_P2P_SERVICE) as? WifiP2pManager
    private val channel = manager?.initialize(context, Looper.getMainLooper(), null)

    val isAvailable: Boolean get() = manager != null && channel != null

    /** 发现并连接 Windows 原生 Wi-Fi Direct GO 组，返回本端在 P2P 组内的 IPv4。 */
    @Synchronized
    fun connectToPc(peerName: String = "", waitExistingMs: Long = 0): Protocol.WifiInfo {
        val m = manager ?: throw IllegalStateException("设备不支持 Wi-Fi Direct")
        val c = channel ?: throw IllegalStateException("Wi-Fi Direct 通道初始化失败")

        // 电脑发出 wfd_invite 后，Android 常已因持久组自动重连而处于该 P2P 组中，
        // 电脑侧也已 Accept 并开始 TCP 握手。此时必须直接复用现有组；
        // 若无条件 removeGroup() 会把刚建立的组拆掉，导致电脑端首轮会话失败、双方握手错位。
        tryReuseExistingGroup(m, c, waitExistingMs)?.let { return it }

        // 清理可能残留的旧 P2P 组，避免连续发送时 connect 返回 BUSY
        removeGroup()
        discoverPeersSafe()

        val clean = normalize(peerName)
        DbgLog.log("connectToPc: peerName='$peerName' clean='$clean'")
        var target: WifiP2pDevice? = null
        val deadline = System.currentTimeMillis() + 15000
        var lastDiscover = 0L
        while (System.currentTimeMillis() < deadline && target == null) {
            val peers = requestPeers(m, c)
            val list = peers?.deviceList?.orEmpty().orEmpty()
            if (list.isNotEmpty()) {
                DbgLog.log("Wi-Fi Direct 候选: " + list.joinToString(" | ") { "${it.deviceName}/${it.deviceAddress}" })
                target = list.firstOrNull { normalize(it.deviceName).contains(clean) && clean.isNotEmpty() }
                    ?: list.firstOrNull { normalize(clean).contains(normalize(it.deviceName)) && normalize(it.deviceName).isNotEmpty() }
                    // 名字对不上时的兜底：Windows 电脑在 P2P 里显示为裸主机名（如 DESKTOP-xxx），
                    // 而打印机等外设几乎都带 DIRECT- 前缀；优先选非 DIRECT- 的设备
                    ?: list.firstOrNull { !normalize(it.deviceName).startsWith("direct") }
                    ?: list.takeIf { it.size == 1 }?.firstOrNull()
            }
            if (target == null) {
                val now = System.currentTimeMillis()
                if (now - lastDiscover > 4000) { discoverPeersSafe(); lastDiscover = now }
                Thread.sleep(400)
            }
        }
        val dev = target ?: throw IllegalStateException("未发现电脑的原生 Wi-Fi Direct 设备，请确认电脑端 sender 已启动")

        val config = WifiP2pConfig().apply {
            deviceAddress = dev.deviceAddress
            groupOwnerIntent = 0 // 0 = 尽量不做 GO，由 Windows 担任 Group Owner
        }
        val done = CountDownLatch(1)
        val error = AtomicReference<String?>(null)
        Handler(Looper.getMainLooper()).post {
            m.connect(c, config, object : WifiP2pManager.ActionListener {
                override fun onSuccess() { DbgLog.log("Wi-Fi Direct 已发起 P2P 连接 ${dev.deviceName}"); done.countDown() }
                override fun onFailure(reason: Int) {
                    error.set("Wi-Fi Direct P2P 连接失败 (reason=$reason)")
                    done.countDown()
                }
            })
        }
        if (!done.await(15, TimeUnit.SECONDS)) throw IllegalStateException("Wi-Fi Direct P2P 连接超时")
        error.get()?.let { throw IllegalStateException(it) }

        // 等待 P2P 组建立并获取 GO IP（Windows 地址）
        var goIp: String? = null
        val ipDeadline = System.currentTimeMillis() + 15000
        while (System.currentTimeMillis() < ipDeadline) {
            val info = requestConnectionInfo(m, c)
            if (info != null && info.groupOwnerAddress != null) {
                goIp = info.groupOwnerAddress.hostAddress
                DbgLog.log("Wi-Fi Direct P2P 组已建立: isGroupOwner=${info.isGroupOwner} GO=$goIp")
                break
            }
            Thread.sleep(300)
        }
        if (goIp == null) throw IllegalStateException("Wi-Fi Direct P2P 组未建立，无法获取电脑地址")

        // 读取本端在 P2P 组内的 IPv4（与 GO 同网段且不是 GO 本身）
        var myIp: String? = null
        val myDeadline = System.currentTimeMillis() + 8000
        while (System.currentTimeMillis() < myDeadline) {
            myIp = findLocalP2pIpv4(goIp)
            if (myIp != null) break
            Thread.sleep(300)
        }
        if (myIp == null) throw IllegalStateException("未获取到本机 Wi-Fi Direct P2P 地址")
        DbgLog.log("Wi-Fi Direct 本机 P2P IP=$myIp GO=$goIp")
        return Protocol.WifiInfo(dev.deviceName ?: "WFD", "", myIp)
    }

    /**
     * 若本机已处于（或正在自动重连到）某个由电脑担任 GO 的 P2P 组中，直接复用并返回本机 P2P IP。
     * waitMs > 0 时会在该时间窗内主动 discoverPeers 促进系统持久组自动重连并轮询结果，
     * 用于电脑发出 wfd_invite 后的接入（此时拆组重连会让电脑端已开始的 TCP 握手全部作废）。
     */
    private fun tryReuseExistingGroup(m: WifiP2pManager, c: WifiP2pManager.Channel, waitMs: Long): Protocol.WifiInfo? {
        val waitUntil = System.currentTimeMillis() + waitMs.coerceAtLeast(0)
        var lastDiscover = 0L
        while (true) {
            val info = requestConnectionInfo(m, c)
            if (info != null && info.groupFormed && !info.isGroupOwner) {
                val goIp = info.groupOwnerAddress?.hostAddress
                if (!goIp.isNullOrBlank()) {
                    // 自动重连刚完成时本机 P2P 网卡可能还在分配地址，给几秒等待
                    val deadline = System.currentTimeMillis() + 5000
                    while (System.currentTimeMillis() < deadline) {
                        val myIp = findLocalP2pIpv4(goIp)
                        if (myIp != null) {
                            DbgLog.log("Wi-Fi Direct 复用已存在的 P2P 组: GO=$goIp 本机=$myIp")
                            return Protocol.WifiInfo("WFD", "", myIp)
                        }
                        Thread.sleep(200)
                    }
                    return null
                }
            }
            val now = System.currentTimeMillis()
            if (waitMs > 0 && now - lastDiscover > 2000) {
                // 主动触发系统对持久组的自动重连
                discoverPeersSafe()
                lastDiscover = now
            }
            if (now >= waitUntil) return null
            Thread.sleep(300)
        }
    }

    @Suppress("DEPRECATION")
    fun discoverPeersSafe() {
        val m = manager ?: return
        val c = channel ?: return
        try {
            Handler(Looper.getMainLooper()).post {
                try {
                    m.discoverPeers(c, object : WifiP2pManager.ActionListener {
                        override fun onSuccess() {
                            DbgLog.log("Wi-Fi Direct discoverPeers started")
                            Handler(Looper.getMainLooper()).postDelayed({
                                try {
                                    m.requestPeers(c) { peers ->
                                        val list = peers?.deviceList?.map { "${it.deviceName}/${it.deviceAddress}" } ?: emptyList()
                                        DbgLog.log("Wi-Fi Direct peers(${list.size}): ${list.joinToString(" | ")}")
                                    }
                                } catch (e: Exception) { DbgLog.log("requestPeers error: ${e.message}") }
                            }, 2500)
                        }
                        override fun onFailure(reason: Int) { DbgLog.log("Wi-Fi Direct discoverPeers failed: $reason") }
                    })
                } catch (e: Exception) { DbgLog.log("discoverPeers error: ${e.message}") }
            }
        } catch (_: Exception) { }
    }

    @Synchronized
    fun removeGroup() {
        val m = manager ?: return
        val c = channel ?: return
        val done = CountDownLatch(1)
        Handler(Looper.getMainLooper()).post {
            m.removeGroup(c, object : WifiP2pManager.ActionListener {
                override fun onSuccess() = done.countDown()
                override fun onFailure(reason: Int) = done.countDown()
            })
        }
        done.await(3, TimeUnit.SECONDS)
    }

    private fun requestPeers(m: WifiP2pManager, c: WifiP2pManager.Channel): android.net.wifi.p2p.WifiP2pDeviceList? =
        atomicRun { latch, ref -> m.requestPeers(c) { ref.set(it); latch.countDown() } }

    private fun requestConnectionInfo(m: WifiP2pManager, c: WifiP2pManager.Channel): WifiP2pInfo? =
        atomicRun { latch, ref -> m.requestConnectionInfo(c) { ref.set(it); latch.countDown() } }

    private fun <T> atomicRun(block: (CountDownLatch, AtomicReference<T?>) -> Unit): T? {
        val latch = CountDownLatch(1)
        val ref = AtomicReference<T?>(null)
        Handler(Looper.getMainLooper()).post { block(latch, ref) }
        return if (latch.await(2, TimeUnit.SECONDS)) ref.get() else null
    }

    private fun normalize(s: String?): String =
        (s ?: "").filter { it.isLetterOrDigit() }.lowercase()

    private fun findLocalP2pIpv4(goIp: String): String? {
        val parts = goIp.split('.')
        if (parts.size != 4) return null
        val prefix = parts.take(3).joinToString(".")
        try {
            for (ni in NetworkInterface.getNetworkInterfaces()) {
                if (!ni.isUp) continue
                for (addr in ni.inetAddresses) {
                    if (!addr.isLoopbackAddress && addr.hostAddress?.startsWith(prefix + ".") == true
                        && addr.hostAddress != goIp && addr is java.net.Inet4Address) {
                        return addr.hostAddress
                    }
                }
            }
        } catch (_: Exception) { }
        return null
    }
}
