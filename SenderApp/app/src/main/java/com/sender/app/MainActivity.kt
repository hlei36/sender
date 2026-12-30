package com.sender.app

import android.Manifest
import android.app.Activity
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.res.ColorStateList
import android.database.Cursor
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.provider.OpenableColumns
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.HorizontalScrollView
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast
import java.io.File
import java.io.FileOutputStream
import kotlin.math.min

class MainActivity : Activity(), SenderRuntime.Ui {
    private lateinit var statusText: TextView
    private lateinit var progressBar: ProgressBar
    private lateinit var deviceContainer: LinearLayout
    private lateinit var incomingPanel: LinearLayout
    private lateinit var incomingText: TextView
    private lateinit var fileInfoText: TextView
    private lateinit var btnAccept: Button
    private lateinit var btnReject: Button
    private var lastPeers: List<BlePeer> = emptyList()
    private var pendingTargetPeer: BlePeer? = null
    private val circleViews = ArrayList<CirclePcView>()
    private val sendingLabels = ArrayList<TextView>()

    companion object {
        private const val REQUEST_PICK_FILES = 2001
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        SenderApp.ensureInstance(this)
        buildUi()
        SenderRuntime.bind(this)
        SenderRuntime.ensureStarted(this)
        handleShareIntent(intent)
        requestPermissionsIfNeeded()
    }

    private val uiHandler = Handler(Looper.getMainLooper())
    private val refreshRunnable = object : Runnable {
        override fun run() {
            if (::deviceContainer.isInitialized) {
                refreshDeviceList(SenderRuntime.ble?.recentPeers() ?: emptyList())
                SenderRuntime.ensureHealthy()
            }
            uiHandler.postDelayed(this, 3000)
        }
    }

    override fun onResume() {
        super.onResume()
        SenderRuntime.ensureStarted(this)
        SenderRuntime.ensureHealthy()
        uiHandler.removeCallbacks(refreshRunnable)
        uiHandler.postDelayed(refreshRunnable, 2000)
    }

    override fun onPause() {
        uiHandler.removeCallbacks(refreshRunnable)
        super.onPause()
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleShareIntent(intent)
    }

    override fun onDestroy() {
        SenderRuntime.unbind(this)
        super.onDestroy()
    }

    private fun dp(v: Int): Int = (v * resources.displayMetrics.density).toInt()

    private fun buildUi() {
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setBackgroundColor(Color.WHITE)
        }

        val blue = Color.parseColor("#1876D2")
        val header = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setBackgroundColor(blue)
            setPadding(dp(18), dp(16), dp(18), dp(14))
        }
        header.addView(TextView(this).apply {
            text = "sender"
            textSize = 20f
            setTextColor(Color.WHITE)
            typeface = android.graphics.Typeface.DEFAULT_BOLD
        })
        header.addView(TextView(this).apply {
            text = "蓝牙发现 · Wi-Fi Direct 直连传输"
            textSize = 12f
            setTextColor(Color.parseColor("#E1F0FF"))
            setPadding(0, dp(3), 0, 0)
        })
        root.addView(header)

        fileInfoText = TextView(this).apply {
            textSize = 13f
            setTextColor(Color.parseColor("#283440"))
            setPadding(dp(18), dp(12), dp(18), dp(4))
        }
        root.addView(fileInfoText)

        statusText = TextView(this).apply {
            text = "正在初始化蓝牙…"
            textSize = 12f
            setTextColor(Color.parseColor("#667785"))
            setPadding(dp(18), dp(2), dp(18), dp(10))
        }
        root.addView(statusText)

        progressBar = ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal).apply {
            max = 100
            visibility = View.GONE
            progressTintList = ColorStateList.valueOf(blue)
        }
        root.addView(progressBar, LinearLayout.LayoutParams.MATCH_PARENT, dp(8))

        // 电脑 -> 手机 接收确认面板
        incomingPanel = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setBackgroundColor(Color.parseColor("#F2F7FD"))
            setPadding(dp(16), dp(12), dp(16), dp(12))
            visibility = View.GONE
        }
        incomingText = TextView(this).apply {
            textSize = 14f
            setTextColor(Color.parseColor("#1E2D3D"))
        }
        val btnRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setPadding(0, dp(12), 0, 0)
        }
        btnAccept = Button(this).apply {
            text = "接收"
            setBackgroundColor(blue)
            setTextColor(Color.WHITE)
        }
        btnReject = Button(this).apply {
            text = "拒绝"
            setBackgroundColor(Color.parseColor("#E5E9EE"))
            setTextColor(Color.parseColor("#3B4552"))
        }
        btnRow.addView(btnAccept, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        btnRow.addView(btnReject, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        incomingPanel.addView(incomingText)
        incomingPanel.addView(btnRow)
        root.addView(incomingPanel)

        val section = TextView(this).apply {
            text = "附近可用电脑（点击图标选文件发送，发送中再点取消）"
            textSize = 13f
            setTextColor(Color.parseColor("#445566"))
            setPadding(dp(18), dp(14), dp(18), dp(4))
        }
        root.addView(section)

        deviceContainer = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(10), dp(4), dp(10), dp(16))
        }
        val scroll = ScrollView(this).apply { addView(deviceContainer) }
        root.addView(scroll, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f))

        setContentView(root)
        refreshDeviceList(emptyList())
    }

    private fun requestPermissionsIfNeeded() {
        val needed = requiredPermissions().filter {
            checkSelfPermission(it) != PackageManager.PERMISSION_GRANTED
        }
        if (needed.isNotEmpty()) {
            requestPermissions(needed.toTypedArray(), 1001)
        } else {
            startBgService()
        }
    }

    private fun requiredPermissions(): List<String> {
        val perms = mutableListOf<String>()
        if (Build.VERSION.SDK_INT >= 31) {
            perms += listOf(
                Manifest.permission.BLUETOOTH_SCAN,
                Manifest.permission.BLUETOOTH_CONNECT,
                Manifest.permission.BLUETOOTH_ADVERTISE
            )
            // 部分国产 ROM 即使声明 neverForLocation 仍要求定位权限才返回 BLE 扫描结果，31/32 一并申请
            if (Build.VERSION.SDK_INT <= 32) {
                perms += listOf(Manifest.permission.ACCESS_FINE_LOCATION, Manifest.permission.ACCESS_COARSE_LOCATION)
            }
            if (Build.VERSION.SDK_INT >= 33) {
                perms += listOf(Manifest.permission.NEARBY_WIFI_DEVICES, Manifest.permission.POST_NOTIFICATIONS)
            }
        } else {
            perms += listOf(Manifest.permission.ACCESS_FINE_LOCATION, Manifest.permission.ACCESS_COARSE_LOCATION)
            if (Build.VERSION.SDK_INT <= 28) perms += Manifest.permission.WRITE_EXTERNAL_STORAGE
        }
        return perms
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode != 1001) return
        if (grantResults.isNotEmpty() && grantResults.all { it == PackageManager.PERMISSION_GRANTED }) {
            startBgService()
            SenderRuntime.ensureStarted(this)
            refreshDeviceList(SenderRuntime.ble?.recentPeers() ?: emptyList())
        } else {
            Toast.makeText(this, "需要授予附近设备/蓝牙权限才能发现和传输文件", Toast.LENGTH_LONG).show()
            onStatus("权限未授予，无法使用蓝牙发现")
        }
    }

    private fun startBgService() {
        val intent = Intent(this, SenderService::class.java)
        if (Build.VERSION.SDK_INT >= 26) startForegroundService(intent) else startService(intent)
    }

    private fun handleShareIntent(intent: Intent) {
        val action = intent.action
        if (action != Intent.ACTION_SEND && action != Intent.ACTION_SEND_MULTIPLE) return
        @Suppress("DEPRECATION")
        val uris: List<Uri> = when (action) {
            Intent.ACTION_SEND -> listOfNotNull(intent.getParcelableExtra(Intent.EXTRA_STREAM) as? Uri)
            else -> (intent.getParcelableArrayListExtra<Uri>(Intent.EXTRA_STREAM) ?: emptyList())
        }
        if (uris.isEmpty()) return
        val files = prepareFilesFromUris(uris)
        SenderRuntime.pendingFiles = files
        if (files.isNotEmpty()) {
            val total = files.sumOf { it.size }
            fileInfoText.text = "待发送 ${files.size} 个文件 · ${formatBytes(total)}（点击电脑图标开始发送）"
        } else {
            fileInfoText.text = "无法读取分享的文件，请重试"
        }
    }

    /** 点击附近电脑图标：已通过系统分享选好文件则直接开始发送，否则弹出文件选择器。 */
    private fun pickFilesForPeer(peer: BlePeer) {
        if (SenderRuntime.busy) {
            Toast.makeText(this, "当前已有传输任务进行中", Toast.LENGTH_SHORT).show()
            return
        }
        // 从其他 App 分享文件进入 sender 时，待发送文件已就绪，点电脑图标应直接发起发送
        if (SenderRuntime.pendingFiles.isNotEmpty()) {
            SenderRuntime.sendToPc(peer)
            return
        }
        pendingTargetPeer = peer
        val picker = Intent(Intent.ACTION_OPEN_DOCUMENT).apply {
            type = "*/*"
            addCategory(Intent.CATEGORY_OPENABLE)
            putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true)
        }
        try {
            startActivityForResult(picker, REQUEST_PICK_FILES)
        } catch (e: Exception) {
            pendingTargetPeer = null
            Toast.makeText(this, "无法打开文件选择器：${e.message}", Toast.LENGTH_LONG).show()
        }
    }

    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode != REQUEST_PICK_FILES) return
        val peer = pendingTargetPeer
        pendingTargetPeer = null
        if (peer == null) return
        if (resultCode != Activity.RESULT_OK || data == null) {
            statusText.text = "已取消选择文件"
            return
        }
        val uris = mutableListOf<Uri>()
        data.clipData?.let { clip ->
            for (i in 0 until clip.itemCount) clip.getItemAt(i)?.uri?.let { uris.add(it) }
        }
        if (uris.isEmpty()) data.data?.let { uris.add(it) }
        val files = prepareFilesFromUris(uris)
        if (files.isEmpty()) {
            Toast.makeText(this, "无法读取所选文件，请重试", Toast.LENGTH_LONG).show()
            return
        }
        SenderRuntime.pendingFiles = files
        val total = files.sumOf { it.size }
        fileInfoText.text = "待发送 ${files.size} 个文件 · ${formatBytes(total)}"
        SenderRuntime.sendToPc(peer)
    }

    /** 把系统分享或文件选择器返回的 Uri 复制到应用缓存，统一封装为待发送文件列表。 */
    private fun prepareFilesFromUris(uris: List<Uri>): List<LocalFile> {
        val outDir = File(cacheDir, "sender_out").apply { mkdirs() }
        outDir.listFiles()?.forEach { it.delete() }
        val files = mutableListOf<LocalFile>()
        for (uri in uris) {
            try {
                val name = queryDisplayName(uri) ?: ("file_" + System.currentTimeMillis())
                val safe = File(name.replace('\\', '/').substringAfterLast('/'))
                    .name.replace(Regex("[\\u0000-\\u001f/\\\\:*?\"<>|]"), "_")
                var target = File(outDir, safe.ifBlank { "file" })
                var i = 1
                while (target.exists()) {
                    val stem = safe.substringBeforeLast('.')
                    val ext = if (safe.contains('.')) "." + safe.substringAfterLast('.') else ""
                    target = File(outDir, "$stem ($i)$ext")
                    i++
                }
                contentResolver.openInputStream(uri)?.use { input ->
                    FileOutputStream(target).use { out -> input.copyTo(out, 64 * 1024) }
                } ?: continue
                files.add(LocalFile(target.name, target.length(), target))
            } catch (e: Exception) {
                android.util.Log.w("SenderMain", "copy uri failed", e)
            }
        }
        return files
    }

    private fun queryDisplayName(uri: Uri): String? {
        if (uri.scheme != "content") return uri.lastPathSegment
        var cursor: Cursor? = null
        return try {
            cursor = contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)
            if (cursor != null && cursor.moveToFirst()) cursor.getString(cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)) else null
        } catch (_: Exception) { null } finally { cursor?.close() }
    }

    // ==================== SenderRuntime.Ui ====================
    override fun onPeers(peers: List<BlePeer>) {
        lastPeers = peers.filter { it.name.isNotBlank() }
        refreshDeviceList(lastPeers)
    }

    override fun onStatus(text: String, progress: Double?) {
        statusText.text = text
        if (progress == null) {
            progressBar.visibility = View.GONE
            if (::deviceContainer.isInitialized) refreshDeviceList(lastPeers)
            return
        }
        // 进度更新只做局部刷新，避免每次回调都销毁重建整个设备列表（曾导致主线程积压、进度条严重滞后）
        progressBar.visibility = View.VISIBLE
        progressBar.progress = (progress * 100).toInt().coerceIn(0, 100)
        if (::deviceContainer.isInitialized) updateSendingTileProgress()
    }

    private fun updateSendingTileProgress() {
        val p = SenderRuntime.sendProgress
        val pct = (p * 100).toInt()
        for (c in circleViews) {
            if (c.active && !c.waiting) {
                c.ratio = p
                c.invalidate()
            }
        }
        for (t in sendingLabels) {
            if (t.text.startsWith("发送中")) t.text = "发送中 $pct% · 再点取消"
        }
    }

    override fun onIncoming(senderName: String, count: Int, totalBytes: Long, accept: () -> Unit, reject: () -> Unit) {
        incomingText.text = "「$senderName」发送来 $count 个文件（${formatBytes(totalBytes)}），是否接收？"
        incomingPanel.visibility = View.VISIBLE
        btnAccept.setOnClickListener { accept() }
        btnReject.setOnClickListener { reject() }
    }

    override fun hideIncoming() {
        incomingPanel.visibility = View.GONE
    }

    override fun onFinished(message: String, ok: Boolean) {
        Toast.makeText(this, message, Toast.LENGTH_LONG).show()
        statusText.text = message
        // 成功完成时让进度条走到 100% 并停留到 1.5 秒后复位，避免视觉上「进度条直接停了」
        if (ok) {
            progressBar.visibility = View.VISIBLE
            progressBar.progress = 100
            // 传输已结束，图标恢复初始态；顶部进度条保持 100% 直至 onTaskCleared 复位
            if (::deviceContainer.isInitialized) refreshDeviceList(lastPeers)
        } else {
            onStatus(message, null)
        }
    }

    private val resetUiRunnable = Runnable { resetUiToIdle() }

    override fun onTaskCleared() {
        uiHandler.removeCallbacks(resetUiRunnable)
        uiHandler.postDelayed(resetUiRunnable, 1500)
    }

    /** 清空本次任务的文件提示、进度条与确认面板，恢复初始界面。 */
    private fun resetUiToIdle() {
        if (SenderRuntime.busy) return
        fileInfoText.text = ""
        progressBar.visibility = View.GONE
        incomingPanel.visibility = View.GONE
        statusText.text = "蓝牙已就绪，正在搜索附近电脑…"
        refreshDeviceList(SenderRuntime.ble?.recentPeers() ?: emptyList())
    }

    private fun refreshDeviceList(peers: List<BlePeer>) {
        deviceContainer.removeAllViews()
        circleViews.clear()
        sendingLabels.clear()
        if (peers.isEmpty()) {
            val scanned = SenderRuntime.ble?.totalScanCount ?: 0
            deviceContainer.addView(TextView(this).apply {
                text = if (scanned == 0)
                    "暂无附近电脑。请确保电脑端 sender 已启动并开启蓝牙，并已授予本应用附近设备权限。"
                else
                    "暂无附近电脑（已扫描 $scanned 条蓝牙广播）。请确保电脑端 sender 已启动且蓝牙开启；也可从系统分享菜单发送文件给电脑。"
                textSize = 12f
                setTextColor(Color.GRAY)
                setPadding(dp(18), dp(20), dp(18), dp(20))
            })
            return
        }
        val row = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        for (peer in peers) {
            val sending = SenderRuntime.isSendingTo(peer)
            val waiting = SenderRuntime.isWaitingForAccept(peer)
            val tile = LinearLayout(this).apply {
                orientation = LinearLayout.VERTICAL
                gravity = Gravity.CENTER_HORIZONTAL
                setPadding(dp(8), dp(8), dp(8), dp(8))
                isClickable = true
                setOnClickListener {
                    if (SenderRuntime.isSendingTo(peer)) SenderRuntime.cancelCurrentTransfer(peer)
                    else pickFilesForPeer(peer)
                }
            }
            val circle = CirclePcView(this).apply {
                active = sending
                this.waiting = waiting
                ratio = if (waiting) 0.0 else SenderRuntime.sendProgress
            }
            circleViews.add(circle)
            tile.addView(circle)
            tile.addView(TextView(this).apply {
                text = peer.name
                textSize = 11f
                setTextColor(Color.parseColor("#283440"))
                gravity = Gravity.CENTER
                maxLines = 2
                setPadding(0, dp(4), 0, 0)
            })
            if (peer.id.isNotBlank()) {
                tile.addView(TextView(this).apply {
                    text = "ID: ${peer.id}"
                    textSize = 8.5f
                    setTextColor(Color.GRAY)
                    gravity = Gravity.CENTER
                    setPadding(0, dp(1), 0, 0)
                })
            }
            if (sending) {
                val label = TextView(this).apply {
                    text = if (waiting) "待接收 · 再点取消" else "发送中 ${(SenderRuntime.sendProgress * 100).toInt()}% · 再点取消"
                    textSize = 9f
                    setTextColor(if (waiting) Color.parseColor("#D97706") else Color.parseColor("#1876D2"))
                    gravity = Gravity.CENTER
                    setPadding(0, dp(2), 0, 0)
                }
                sendingLabels.add(label)
                tile.addView(label)
            }
            row.addView(tile, LinearLayout.LayoutParams(dp(116), ViewGroup.LayoutParams.WRAP_CONTENT))
            if (row.childCount == 3) {
                val hscroll = HorizontalScrollView(this)
                hscroll.addView(row)
                deviceContainer.addView(hscroll)
                row.removeAllViews()
            }
        }
        if (row.childCount > 0) {
            val hscroll = HorizontalScrollView(this)
            hscroll.addView(row)
            deviceContainer.addView(hscroll)
        }
    }

    private class CirclePcView(context: Context) : View(context) {
        private val circlePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply { color = Color.parseColor("#1876D2") }
        private val linePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
            color = Color.WHITE; style = Paint.Style.STROKE; strokeWidth = 3f
        }
        private val trackPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
            color = Color.parseColor("#D7E7F7"); style = Paint.Style.STROKE; strokeWidth = 5f
        }
        private val arcPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
            color = Color.parseColor("#1876D2"); style = Paint.Style.STROKE; strokeWidth = 5f
            strokeCap = Paint.Cap.ROUND
        }
        private val size = (78 * context.resources.displayMetrics.density).toInt()

        var active = false
        var waiting = false
        var ratio = 0.0

        override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) =
            setMeasuredDimension(size, size)

        override fun onDraw(canvas: Canvas) {
            val cx = width / 2f
            val cy = height / 2f
            val r = min(width, height) / 2f - 2f
            canvas.drawCircle(cx, cy, r, circlePaint)
            val w = width * 0.38f
            val h = height * 0.28f
            val x = cx - w / 2
            val y = cy - h / 2 - height * 0.04f
            canvas.drawRect(x, y, x + w, y + h, linePaint)
            canvas.drawLine(cx, y + h, cx, y + h + height * 0.07f, linePaint)
            canvas.drawLine(cx - w * 0.28f, y + h + height * 0.07f, cx + w * 0.28f, y + h + height * 0.07f, linePaint)

            if (active) {
                val ringRect = android.graphics.RectF(4f, 4f, width - 4f, height - 4f)
                canvas.drawArc(ringRect, 0f, 360f, false, trackPaint)
                // 等待电脑接收时进度条停在起始位置；开始传输后按真实百分比推进
                arcPaint.color = if (waiting) Color.parseColor("#F59E0B") else Color.parseColor("#1876D2")
                val sweep = if (waiting) 20f else (ratio.coerceIn(0.0, 1.0) * 360.0).toFloat()
                canvas.drawArc(ringRect, -90f, sweep, false, arcPaint)
            }
        }
    }

    private fun formatBytes(bytes: Long): String = when {
        bytes < 1024 -> "$bytes B"
        bytes < 1024 * 1024 -> "%.1f KB".format(bytes / 1024.0)
        bytes < 1024L * 1024 * 1024 -> "%.1f MB".format(bytes / (1024.0 * 1024))
        else -> "%.2f GB".format(bytes / (1024.0 * 1024 * 1024))
    }
}
