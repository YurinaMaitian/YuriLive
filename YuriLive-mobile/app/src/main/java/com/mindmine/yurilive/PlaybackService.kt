package com.mindmine.yurilive

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Intent
import androidx.core.app.NotificationCompat
import androidx.media3.common.C
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.session.MediaSession
import androidx.media3.session.MediaSessionService

class PlaybackService : MediaSessionService() {

    private var session: MediaSession? = null

    override fun onCreate() {
        super.onCreate()
        val player = ExoPlayer.Builder(this)
            // ★ 息屏保活核心: PARTIAL_WAKE_LOCK, 熄屏后 CPU 不休眠, 播放与 WS 心跳不断
            .setWakeMode(C.WAKE_MODE_LOCAL)
            // 拔耳机/断蓝牙自动暂停(避免外放尴尬)
            .setHandleAudioBecomingNoisy(true)
            .build()
        val pi = PendingIntent.getActivity(
            this, 0,
            Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
        // 不覆写 Callback: 通知/锁屏的暂停与播放由 MediaSession 默认实现转给 player,
        // APP 侧通过 Player.Listener + 程序标记区分"用户操作/程序触发"
        session = MediaSession.Builder(this, player)
            .setSessionActivity(pi)   // 点通知栏盒子跳回 APP
            .build()

        // ★ 前台化: 进前台进程优先级, 国产 ROM 息屏/后台不被杀, WS 长连接才能活着
        //   Media3 的媒体通知仍会另行出现(带播控), 本通知只负责"服务活着"
        val channelId = "yl_playback"
        val nm = getSystemService(NOTIFICATION_SERVICE) as NotificationManager
        nm.createNotificationChannel(
            NotificationChannel(channelId, "放映服务", NotificationManager.IMPORTANCE_LOW)
        )
        val notif: Notification = NotificationCompat.Builder(this, channelId)
            .setSmallIcon(android.R.drawable.ic_media_play)   // TODO: 换成应用图标
            .setContentTitle("YuriLive")
            .setContentText("放映服务运行中")
            .setContentIntent(pi)
            .setOngoing(true)
            .setSilent(true)
            .build()
        startForeground(NOTIF_ID, notif)
    }

    override fun onDestroy() {
        stopForeground(STOP_FOREGROUND_REMOVE)
        session?.run {
            player.release()
            release()
        }
        session = null
        super.onDestroy()
    }

    override fun onGetSession(controllerInfo: MediaSession.ControllerInfo): MediaSession? = session

    companion object {
        private const val NOTIF_ID = 0x59 /* YL */
    }
}