package com.muhammed.kopru

import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Notification
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import android.content.pm.ServiceInfo
import android.graphics.drawable.Icon
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTrack
import android.os.Build
import android.os.IBinder
import java.io.IOException
import kotlin.concurrent.thread

// Bilgisayarda çalan sesi telefondan çalar. Akış biçimi bilgisayardaki SpeakerFeed.cs ile aynı olmalı.
class SpeakerService : Service() {

    @Volatile private var running = false
    @Volatile private var connection: Connection? = null
    private var worker: Thread? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP) {
            stopSelf()
            return START_NOT_STICKY
        }

        goForeground()

        if (worker == null) {
            running = true
            worker = thread(name = "bilgisayar-sesi") { connectLoop() }
        }
        return START_NOT_STICKY
    }

    override fun onDestroy() {
        running = false
        // TLS bağlantısını kapatmak ağ işlemi sayılır, ana iş parçacığında yapılırsa Android uygulamayı kapatır.
        connection?.let { link -> thread(name = "baglanti-kapat") { link.close() } }
        worker?.interrupt()
        SpeakerBus.status(false, null)
        super.onDestroy()
    }

    private fun goForeground() {
        val manager = getSystemService(NotificationManager::class.java)
        val channel = NotificationChannel(CHANNEL_ID, getString(R.string.speaker_channel_name), NotificationManager.IMPORTANCE_LOW)
        manager.createNotificationChannel(channel)

        val open = PendingIntent.getActivity(
            this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE,
        )
        val stop = PendingIntent.getService(
            this, 4, Intent(this, SpeakerService::class.java).setAction(ACTION_STOP), PendingIntent.FLAG_IMMUTABLE,
        )
        val notification = Notification.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_brand)
            .setContentTitle(getString(R.string.app_name))
            .setContentText(getString(R.string.speaker_notification_text))
            .setContentIntent(open)
            .setOngoing(true)
            .addAction(
                Notification.Action.Builder(
                    Icon.createWithResource(this, R.drawable.ic_brand), getString(R.string.stop), stop,
                ).build(),
            )
            .build()

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK)
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }
    }

    private fun connectLoop() {
        val prefs = Prefs(this)
        val mode = prefs.mode
        val pairing = prefs.pairing
        val address = prefs.deviceAddress

        // Bluetooth ve evin internet çıkışı stereo müzik için yeterli değil: orada 24 kHz mono, Wi-Fi ve USB'de 48 kHz stereo.
        val rate = if (mode == LinkMode.BLUETOOTH || mode == LinkMode.INTERNET) BLUETOOTH_RATE else NETWORK_RATE

        while (running) {
            SpeakerBus.status(true, getString(R.string.speaker_connecting))
            try {
                val link = when (mode) {
                    LinkMode.BLUETOOTH -> Links.openBluetooth(
                        this, address ?: throw IOException("Bilgisayar seçilmedi"), Links.SPEAKER_SERVICE,
                    )
                    else -> Links.openTls(pairing ?: throw IOException("Eşleşme yok"), mode)
                }
                connection = link
                val token = if (mode == LinkMode.BLUETOOTH) null else pairing?.token
                link.output.write(Links.hello(Links.SPEAKER_STREAM, rate, token))
                link.output.flush()
                play(link, rate)
            } catch (_: IOException) {
                if (running) SpeakerBus.status(true, getString(R.string.speaker_retrying))
            } finally {
                connection?.close()
                connection = null
            }

            if (running) {
                try {
                    Thread.sleep(RETRY_DELAY_MS)
                } catch (_: InterruptedException) {
                    return
                }
            }
        }
    }

    private fun play(link: Connection, rate: Int) {
        val channelMask = if (rate == NETWORK_RATE) AudioFormat.CHANNEL_OUT_STEREO else AudioFormat.CHANNEL_OUT_MONO
        val minimum = AudioTrack.getMinBufferSize(rate, channelMask, AudioFormat.ENCODING_PCM_16BIT)
        val track = AudioTrack.Builder()
            .setAudioAttributes(
                AudioAttributes.Builder()
                    .setUsage(AudioAttributes.USAGE_MEDIA)
                    .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
                    .build(),
            )
            .setAudioFormat(
                AudioFormat.Builder()
                    .setSampleRate(rate)
                    .setChannelMask(channelMask)
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                    .build(),
            )
            .setTransferMode(AudioTrack.MODE_STREAM)
            .setBufferSizeInBytes(minimum * 2)
            .build()

        try {
            track.play()
            SpeakerBus.status(true, getString(R.string.speaker_live))

            val buffer = ByteArray(minimum.coerceAtLeast(MIN_READ_BYTES))
            while (running) {
                val count = link.input.read(buffer)
                if (count < 0) throw IOException("Bağlantı kapandı")
                // Bayt sayısı örnek sınırına denk gelmeyebilir; yazma kendi içinde sıralı kalır.
                track.write(buffer, 0, count)
            }
        } finally {
            track.release()
        }
    }

    companion object {
        const val ACTION_STOP = "com.muhammed.kopru.SPEAKER_STOP"

        private const val BLUETOOTH_RATE = 24000
        private const val NETWORK_RATE = 48000
        private const val MIN_READ_BYTES = 4096
        private const val RETRY_DELAY_MS = 2000L
        private const val CHANNEL_ID = "bilgisayar-sesi"
        private const val NOTIFICATION_ID = 3
    }
}
