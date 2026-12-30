package com.sender.app

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.Intent
import android.os.Build
import android.os.IBinder

/** 低优先级常驻通知，保持 BLE 广播/扫描在后台可用；无弹窗、无提示音。 */
class SenderService : Service() {
    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        SenderApp.ensureInstance(this)
        val channelId = "sender_bg"
        if (Build.VERSION.SDK_INT >= 26) {
            val ch = NotificationChannel(channelId, "sender 后台连接", NotificationManager.IMPORTANCE_MIN)
            ch.setShowBadge(false)
            getSystemService(NotificationManager::class.java).createNotificationChannel(ch)
        }
        val notification: Notification = if (Build.VERSION.SDK_INT >= 26) {
            Notification.Builder(this, channelId)
                .setContentTitle("sender")
                .setContentText("蓝牙发现服务运行中")
                .setSmallIcon(android.R.drawable.stat_sys_data_bluetooth)
                .setOngoing(true)
                .build()
        } else {
            @Suppress("DEPRECATION")
            Notification.Builder(this)
                .setContentTitle("sender")
                .setContentText("蓝牙发现服务运行中")
                .setSmallIcon(android.R.drawable.stat_sys_data_bluetooth)
                .setOngoing(true)
                .build()
        }
        startForeground(1001, notification)
        SenderRuntime.ensureStarted(this)
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        SenderRuntime.ensureStarted(this)
        return START_STICKY
    }
}
