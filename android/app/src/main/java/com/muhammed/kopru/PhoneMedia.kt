package com.muhammed.kopru

import android.content.ComponentName
import android.content.Context
import android.media.AudioManager
import android.media.MediaMetadata
import android.media.session.MediaController
import android.media.session.MediaSessionManager
import android.media.session.PlaybackState
import android.service.notification.NotificationListenerService
import org.json.JSONObject

// Telefonda çalan müzik: bilgisayar adını ve durumunu görür, önceki/oynat/sonraki ve ses düzeyini gönderir.
// Oynatıcılara erişimi Android bildirim erişimi izniyle veriyor; izin yoksa bilgisayardaki kart görünmez.
// Bütün çağrılar ana iş parçacığından yapılır.
object PhoneMedia {
    private var appContext: Context? = null
    private var manager: MediaSessionManager? = null
    private val controllers = mutableListOf<MediaController>()
    private var last = ""

    private val callback = object : MediaController.Callback() {
        override fun onPlaybackStateChanged(state: PlaybackState?) = report()
        override fun onMetadataChanged(metadata: MediaMetadata?) = report()
        override fun onSessionDestroyed() = report()
    }

    private val sessionsChanged = MediaSessionManager.OnActiveSessionsChangedListener { watch(it.orEmpty()) }

    fun start(service: NotificationListenerService) {
        val sessions = service.getSystemService(MediaSessionManager::class.java)
        val component = ComponentName(service, NotificationForwarder::class.java)
        appContext = service.applicationContext
        manager = sessions
        try {
            sessions.addOnActiveSessionsChangedListener(sessionsChanged, component)
            watch(sessions.getActiveSessions(component))
        } catch (_: SecurityException) {
            // Bildirim erişimi bu arada geri alınmış.
        }
    }

    fun stop() {
        manager?.removeOnActiveSessionsChangedListener(sessionsChanged)
        controllers.forEach { it.unregisterCallback(callback) }
        controllers.clear()
        manager = null
    }

    private fun watch(list: List<MediaController>) {
        controllers.forEach { it.unregisterCallback(callback) }
        controllers.clear()
        list.forEach {
            it.registerCallback(callback)
            controllers += it
        }
        report()
    }

    // Çalan oynatıcı yoksa en son kullanılanı.
    private fun current(): MediaController? =
        controllers.firstOrNull { it.playbackState?.state == PlaybackState.STATE_PLAYING } ?: controllers.firstOrNull()

    fun report(force: Boolean = false) {
        val context = appContext ?: return
        val audio = context.getSystemService(AudioManager::class.java)
        val controller = current()
        val metadata = controller?.metadata
        val app = controller?.packageName?.let {
            try {
                context.packageManager.getApplicationLabel(context.packageManager.getApplicationInfo(it, 0)).toString()
            } catch (_: Exception) {
                it
            }
        }
        val json = JSONObject()
            .put("app", app.orEmpty())
            .put("title", metadata?.getString(MediaMetadata.METADATA_KEY_TITLE).orEmpty())
            .put("artist", metadata?.getString(MediaMetadata.METADATA_KEY_ARTIST).orEmpty())
            .put("playing", controller?.playbackState?.state == PlaybackState.STATE_PLAYING)
            .put("volume", audio.getStreamVolume(AudioManager.STREAM_MUSIC))
            .put("volumeMax", audio.getStreamMaxVolume(AudioManager.STREAM_MUSIC))
            .toString()
        if (!force && json == last) return
        last = json
        CompanionService.send("media", json)
    }

    fun control(action: String) {
        val controller = current() ?: return
        val controls = controller.transportControls
        when (action) {
            "play-pause" ->
                if (controller.playbackState?.state == PlaybackState.STATE_PLAYING) controls.pause() else controls.play()
            "next" -> controls.skipToNext()
            "previous" -> controls.skipToPrevious()
        }
    }

    fun setVolume(context: Context, value: Int) {
        val audio = context.getSystemService(AudioManager::class.java)
        val max = audio.getStreamMaxVolume(AudioManager.STREAM_MUSIC)
        audio.setStreamVolume(AudioManager.STREAM_MUSIC, value.coerceIn(0, max), 0)
        report()
    }
}
