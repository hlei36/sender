package com.sender.app

import android.app.Application
import android.content.Context

class SenderApp : Application() {
    companion object {
        lateinit var instance: SenderApp
            private set

        /** 防御性补齐：即使某些定制系统未先执行 Application.onCreate，也能保证 instance 已就绪。 */
        fun ensureInstance(context: Context): SenderApp {
            if (!::instance.isInitialized) {
                instance = context.applicationContext as? SenderApp
                    ?: throw IllegalStateException("Application 未注册为 SenderApp，请检查 AndroidManifest")
            }
            return instance
        }
    }

    /** 持久化设备身份：Android 重启 BLE 广播会使用新的随机 MAC，电脑端靠这个 ID 去重，避免识别成两台手机。 */
    val deviceId: String by lazy {
        val prefs = getSharedPreferences("sender_identity", Context.MODE_PRIVATE)
        var id = prefs.getString("device_id", null)
        if (id.isNullOrBlank()) {
            id = java.util.UUID.randomUUID().toString().replace("-", "").take(8).uppercase()
            prefs.edit().putString("device_id", id).apply()
        }
        id
    }

    override fun onCreate() {
        super.onCreate()
        instance = this
        SenderRuntime.ensureStarted(applicationContext)
    }
}
