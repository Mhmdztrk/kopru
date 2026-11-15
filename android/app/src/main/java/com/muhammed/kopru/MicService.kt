package com.muhammed.kopru

import android.annotation.SuppressLint
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import android.content.pm.ServiceInfo
import android.graphics.drawable.Icon
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaRecorder
import android.os.Build
import android.os.IBinder
import java.io.DataInputStream
import java.io.IOException
import kotlin.concurrent.thread
import kotlin.math.abs

// Mikrofonu okuyup seçilen yolla bilgisayara aktarır. Ön planda çalıştığı için ekran kapanınca durmaz.
@SuppressLint("MissingPermission")
class MicService : Service() {

    @Volatile private var running = false
    @Volatile private var connection: Connection? = null
    private var worker: Thread? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        MicBus.onMuteForService = { if (running) notifyStatus() }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                stopSelf()
                return START_NOT_STICKY
            }
            ACTION_MUTE -> {
                MicBus.requestMute(!MicBus.muted)
                return START_NOT_STICKY
            }
        }

        goForeground()
        MicControl.refreshTile(this)

        if (worker == null) {
            running = true
            worker = thread(name = "mikrofon") { connectLoop() }
        }
        return START_NOT_STICKY
    }

    override fun onDestroy() {
        running = false
        // TLS bağlantısını kapatmak ağ işlemi sayılır, ana iş parçacığında yapılırsa Android uygulamayı kapatır.
        connection?.let { link -> thread(name = "baglanti-kapat") { link.close() } }
        worker?.interrupt()
        MicBus.onMuteForService = null
        if (MicBus.phase != MicPhase.ERROR) {
            MicBus.status(MicPhase.IDLE, null)
        }
        MicBus.level(0)
        MicControl.refreshTile(this)
        super.onDestroy()
    }

    private fun goForeground() {
        val manager = getSystemService(NotificationManager::class.java)
        val channel = NotificationChannel(CHANNEL_ID, getString(R.string.channel_name), NotificationManager.IMPORTANCE_LOW)
        manager.createNotificationChannel(channel)

        val notification = buildNotification()
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE)
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }
    }

    private fun notifyStatus() {
        getSystemService(NotificationManager::class.java).notify(NOTIFICATION_ID, buildNotification())
    }

    private fun buildNotification(): Notification {
        val open = PendingIntent.getActivity(
            this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE,
        )
        val stop = PendingIntent.getService(
            this, 1, Intent(this, MicService::class.java).setAction(ACTION_STOP), PendingIntent.FLAG_IMMUTABLE,
        )
        val mute = PendingIntent.getService(
            this, 2, Intent(this, MicService::class.java).setAction(ACTION_MUTE), PendingIntent.FLAG_IMMUTABLE,
        )
        val icon = Icon.createWithResource(this, R.drawable.ic_brand)
        val muted = MicBus.muted

        return Notification.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_brand)
            .setContentTitle(getString(R.string.app_name))
            .setContentText(getString(if (muted) R.string.status_muted else R.string.notification_text))
            .setContentIntent(open)
            .setOngoing(true)
            .addAction(Notification.Action.Builder(icon, getString(if (muted) R.string.unmute else R.string.mute), mute).build())
            .addAction(Notification.Action.Builder(icon, getString(R.string.stop), stop).build())
            .build()
    }

    private fun connectLoop() {
        val prefs = Prefs(this)
        val mode = prefs.mode
        val pairing = prefs.pairing
        val address = prefs.deviceAddress
        val preferredRate = prefs.sampleRate

        while (running) {
            MicBus.status(MicPhase.CONNECTING, getString(R.string.status_connecting))
            try {
                val link = when (mode) {
                    LinkMode.BLUETOOTH -> Links.openBluetooth(this, address ?: throw IOException("Bilgisayar seçilmedi"))
                    else -> Links.openTls(pairing ?: throw IOException("Eşleşme yok"), mode)
                }
                connection = link
                val token = if (mode == LinkMode.BLUETOOTH) null else pairing?.token
                streamMicrophone(link, token, preferredRate)
            } catch (_: IOException) {
                if (running) {
                    MicBus.status(MicPhase.CONNECTING, getString(R.string.status_retrying))
                }
            } catch (_: MicrophoneUnavailable) {
                MicBus.status(MicPhase.ERROR, getString(R.string.status_mic_failed))
                stopSelf()
                return
            } finally {
                connection?.close()
                connection = null
            }
            MicBus.level(0)

            if (running) {
                try {
                    Thread.sleep(RETRY_DELAY_MS)
                } catch (_: InterruptedException) {
                    return
                }
            }
        }
    }

    private fun streamMicrophone(link: Connection, token: String?, preferredRate: Int) {
        val recorder = openRecorder(preferredRate) ?: throw MicrophoneUnavailable()
        try {
            link.output.write(Links.hello(Links.AUDIO_STREAM, recorder.sampleRate, token))
            link.output.flush()

            thread(name = "bilgisayar-mesajlari", isDaemon = true) { readMessages(link) }

            recorder.startRecording()
            MicBus.status(MicPhase.LIVE, getString(R.string.status_live))

            val chunkBytes = recorder.sampleRate * 2 * CHUNK_MS / 1000
            val frame = ByteArray(FRAME_HEADER + chunkBytes)
            frame[0] = Links.AUDIO_FRAME
            var level = 0

            while (running) {
                val count = recorder.read(frame, FRAME_HEADER, chunkBytes)
                if (count <= 0) throw MicrophoneUnavailable()

                MicBus.takePendingMute()?.let { value ->
                    link.output.write(byteArrayOf(Links.MUTE_FRAME, 1, 0, if (value) 1 else 0))
                }

                // Sessizdeyken gerçek ses telefondan hiç çıkmaz; bağlantı kopmasın diye sessizlik gider.
                val muted = MicBus.muted
                if (muted) frame.fill(0, FRAME_HEADER, FRAME_HEADER + count)

                frame[1] = (count and 0xFF).toByte()
                frame[2] = (count shr 8).toByte()
                link.output.write(frame, 0, FRAME_HEADER + count)
                link.output.flush()

                level = maxOf(peakPercent(frame, count), level * 88 / 100)
                MicBus.level(level)
            }
        } finally {
            recorder.release()
        }
    }

    // Bilgisayardan gelen bilgileri okur. Bağlantı koparsa kapatır, böylece gönderme de hemen hata alır.
    private fun readMessages(link: Connection) {
        try {
            val input = DataInputStream(link.input)
            val header = ByteArray(FRAME_HEADER)
            while (true) {
                input.readFully(header)
                val length = (header[1].toInt() and 0xFF) or ((header[2].toInt() and 0xFF) shl 8)
                val payload = ByteArray(length)
                input.readFully(payload)
                if (header[0] == Links.MUTE_FRAME && length > 0) {
                    MicBus.remoteMute(payload[0].toInt() != 0)
                }
            }
        } catch (_: IOException) {
            link.close()
        }
    }

    private fun openRecorder(preferredRate: Int): AudioRecord? {
        for (rate in listOf(preferredRate, 24000, 16000, 48000, 44100).distinct()) {
            val minimum = AudioRecord.getMinBufferSize(rate, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT)
            if (minimum <= 0) continue

            // Tampon küçük tutulur: bağlantı tıkanırsa ses birikmez, eski ses atılır.
            val recorder = try {
                AudioRecord(
                    MediaRecorder.AudioSource.VOICE_COMMUNICATION,
                    rate,
                    AudioFormat.CHANNEL_IN_MONO,
                    AudioFormat.ENCODING_PCM_16BIT,
                    maxOf(minimum, rate * 2 / 10),
                )
            } catch (_: IllegalArgumentException) {
                continue
            }
            if (recorder.state == AudioRecord.STATE_INITIALIZED) return recorder
            recorder.release()
        }
        return null
    }

    private class MicrophoneUnavailable : Exception()

    companion object {
        const val ACTION_STOP = "com.muhammed.kopru.STOP"
        const val ACTION_MUTE = "com.muhammed.kopru.MUTE"

        private const val FRAME_HEADER = 3
        private const val CHUNK_MS = 20
        private const val RETRY_DELAY_MS = 2000L
        private const val CHANNEL_ID = "mikrofon"
        private const val NOTIFICATION_ID = 1

        private fun peakPercent(frame: ByteArray, count: Int): Int {
            var peak = 0
            var i = FRAME_HEADER
            val end = FRAME_HEADER + count
            while (i + 1 < end) {
                val sample = (frame[i + 1].toInt() shl 8) or (frame[i].toInt() and 0xFF)
                peak = maxOf(peak, abs(sample))
                i += 2
            }
            return minOf(100, peak * 100 / 32768)
        }
    }
}
