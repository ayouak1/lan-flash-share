package com.lanflash.share

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.Intent
import android.net.Uri
import android.os.Binder
import android.os.Build
import android.os.IBinder

class ShareService : Service() {
    inner class LocalBinder : Binder() {
        fun getService(): ShareService = this@ShareService
    }

    private val binder = LocalBinder()
    lateinit var server: HttpFileServer
        private set
    lateinit var discovery: UdpDiscovery
        private set

    private var listener: ((List<RemoteFileItem>) -> Unit)? = null
    private var lastRemoteItems: List<RemoteFileItem> = emptyList()

    override fun onCreate() {
        super.onCreate()
        createNotificationChannel()
        startForeground(1001, buildNotification("正在局域网匿名监听与分享..."))

        server = HttpFileServer(applicationContext)
        server.start(Protocol.DEFAULT_HTTP_PORT)

        discovery = UdpDiscovery(applicationContext, server) { items ->
            lastRemoteItems = items
            listener?.invoke(items)
        }
        discovery.start()
    }

    override fun onBind(intent: Intent?): IBinder = binder

    override fun onDestroy() {
        discovery.stop()
        server.stop()
        super.onDestroy()
    }

    fun setRemoteListener(cb: ((List<RemoteFileItem>) -> Unit)?) {
        listener = cb
        cb?.invoke(lastRemoteItems)
    }

    fun addSharedUris(uris: List<Uri>) {
        server.addUris(uris)
        discovery.broadcastNow()
    }

    fun removeSharedFile(fid: String) {
        server.removeByFid(fid)
        val (count, _) = server.getStats()
        if (count == 0) discovery.sendBye() else discovery.broadcastNow()
    }

    fun clearSharedFiles() {
        server.clear()
        discovery.sendBye()
    }

    private fun createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val ch = NotificationChannel(
                "lan_share_channel",
                "局域网极速快传",
                NotificationManager.IMPORTANCE_LOW
            )
            val nm = getSystemService(NotificationManager::class.java)
            nm?.createNotificationChannel(ch)
        }
    }

    private fun buildNotification(text: String): Notification {
        val builder = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            Notification.Builder(this, "lan_share_channel")
        } else {
            @Suppress("DEPRECATION")
            Notification.Builder(this)
        }
        return builder
            .setContentTitle("局域网极速快传")
            .setContentText(text)
            .setSmallIcon(android.R.drawable.stat_sys_upload_done)
            .setOngoing(true)
            .build()
    }
}
