package com.muhammed.kopru.tv

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder
import java.io.BufferedInputStream
import java.io.DataInputStream
import java.io.IOException
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketTimeoutException
import java.util.concurrent.atomic.AtomicInteger
import kotlin.concurrent.thread

// Arka planda çalışan hizmet: 8775 numaralı porttan telefon ve bilgisayar bağlantılarını bekler, ekran paylaşımı
// izni verilmişse televizyon ekranını yakalar. Televizyon açılınca ve uygulama açılınca başlar.
// Bağlantının ilk baytları bilgisayardaki LinkProtocol ile aynı düzende bir selamdır:
// [4 harf tür][int32][1 bayt uzunluk][anahtar]. "TPAR" eşleşme ister (anahtar yerine ekrandaki kod gelir),
// "TSCR" ekranı ister (eşleşmede verilen anahtarla). Tanınmayan bağlantı cevapsız kapatılır.
class TvService : Service() {
    private lateinit var capture: ScreenCapture
    private val connections = AtomicInteger()
    @Volatile private var server: ServerSocket? = null
    @Volatile private var stopping = false
    @Volatile private var identityFingerprint: String? = null

    override fun onCreate() {
        super.onCreate()
        val channel = NotificationChannel(CHANNEL, getString(R.string.notification_channel), NotificationManager.IMPORTANCE_LOW)
        getSystemService(NotificationManager::class.java).createNotificationChannel(channel)
        goForeground(sharing = false)
        capture = ScreenCapture(this) {
            TvState.setSharing(false)
            goForeground(sharing = false)
        }
        thread(name = "kopru-tv-sunucu") { serve() }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_CAPTURE -> startCapture(intent)
            ACTION_STOP_CAPTURE -> {
                capture.stop()
                TvState.setSharing(false)
                goForeground(sharing = false)
            }
            else -> goForeground(capture.active)
        }
        return START_STICKY
    }

    override fun onDestroy() {
        stopping = true
        try {
            server?.close()
        } catch (_: IOException) {
        }
        capture.quit()
        TvState.setSharing(false)
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    // Android 14'ten beri hizmet, izin sonucu kullanılmadan önce ekran kaydı türüyle öne alınmalı.
    private fun startCapture(intent: Intent) {
        val code = intent.getIntExtra(EXTRA_CODE, 0)
        val data = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            intent.getParcelableExtra(EXTRA_DATA, Intent::class.java)
        } else {
            @Suppress("DEPRECATION")
            intent.getParcelableExtra(EXTRA_DATA)
        }
        if (data == null) {
            goForeground(capture.active)
            return
        }
        goForeground(sharing = true)
        val started = capture.start(code, data)
        TvState.setSharing(started)
        if (!started) goForeground(sharing = false)
    }

    private fun goForeground(sharing: Boolean) {
        val notification = Notification.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_launcher_monochrome)
            .setContentTitle(getString(R.string.app_name))
            .setContentText(getString(if (sharing) R.string.notification_sharing else R.string.notification_waiting))
            .setOngoing(true)
            .setContentIntent(
                PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE),
            )
            .build()
        when {
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE -> {
                val projection = if (sharing) ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION else 0
                startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE or projection)
            }
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q -> {
                val type = if (sharing) ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION else 0
                startForeground(NOTIFICATION_ID, notification, type)
            }
            else -> startForeground(NOTIFICATION_ID, notification)
        }
    }

    private fun serve() {
        val identity = try {
            Identity.load(filesDir)
        } catch (_: Exception) {
            TvState.setServerFailed(true)
            return
        }
        identityFingerprint = identity.fingerprint
        while (!stopping) {
            try {
                identity.serverSocket(PORT).use { listening ->
                    server = listening
                    TvState.setServerFailed(false)
                    while (!stopping) {
                        val client = listening.accept()
                        if (connections.incrementAndGet() > MAX_CONNECTIONS) {
                            connections.decrementAndGet()
                            client.close()
                            continue
                        }
                        thread(name = "kopru-tv-baglanti") {
                            try {
                                handle(client)
                            } finally {
                                connections.decrementAndGet()
                            }
                        }
                    }
                }
            } catch (_: IOException) {
                if (stopping) return
                TvState.setServerFailed(true)
                try {
                    Thread.sleep(RETRY_MS)
                } catch (_: InterruptedException) {
                    return
                }
            }
        }
    }

    private fun handle(client: Socket) {
        client.use { socket ->
            try {
                socket.soTimeout = HELLO_TIMEOUT_MS
                socket.tcpNoDelay = true
                val input = DataInputStream(BufferedInputStream(socket.getInputStream()))
                val kind = ByteArray(4).also { input.readFully(it) }.toString(Charsets.US_ASCII)
                val number = Integer.reverseBytes(input.readInt())
                val token = ByteArray(input.readUnsignedByte()).also { input.readFully(it) }.toString(Charsets.US_ASCII)
                when (kind) {
                    PAIR -> pair(socket, input, token)
                    APPROVE -> approve(socket, input, token)
                    SCREEN -> if (number >= SCREEN_VERSION && Pairings.isKnown(this, token)) {
                        socket.soTimeout = 0
                        ScreenSession(this, socket, input, capture, token).run()
                    }
                }
            } catch (_: IOException) {
                // Bağlantı koptu ya da selam eksik geldi.
            } catch (_: RuntimeException) {
                // Bozuk bir selam uygulamayı düşürmesin.
            }
        }
    }

    // Cevap: 1 + anahtar uzunluğu + anahtar (doğru kod), 2 (yanlış kod), 3 (çok deneme, yeni kod üretildi).
    private fun pair(socket: Socket, input: DataInputStream, code: String) {
        val name = ByteArray(input.readUnsignedByte()).also { input.readFully(it) }
            .toString(Charsets.UTF_8).trim().ifEmpty { "Cihaz" }
        val output = socket.getOutputStream()
        when (val result = Pairings.pair(this, code, name)) {
            is Pairings.Result.Paired -> {
                val token = result.token.toByteArray(Charsets.US_ASCII)
                output.write(byteArrayOf(1, token.size.toByte()) + token)
            }
            Pairings.Result.Wrong -> output.write(2)
            Pairings.Result.Locked -> output.write(3)
        }
        output.flush()
    }

    // Kod yazmadan eşleşme: selamdaki anahtar alanında isteyenin rastgele değeri gelir, ardından adı. Televizyonda
    // adı ve iki ekranda da görünen sayı gösterilir; İzin ver'e basılırsa TPAR'daki gibi 1 + anahtar döner,
    // reddedilir ya da süre dolarsa 4, başka bir istek bekliyorsa 5.
    private fun approve(socket: Socket, input: DataInputStream, nonce: String) {
        val name = ByteArray(input.readUnsignedByte()).also { input.readFully(it) }
            .toString(Charsets.UTF_8).trim().ifEmpty { "Cihaz" }
        val valid = nonce.length in 16..64 &&
            nonce.all { it in 'a'..'z' || it in 'A'..'Z' || it in '0'..'9' || it == '-' || it == '_' }
        if (!valid) return
        val fingerprint = identityFingerprint ?: return
        val output = socket.getOutputStream()
        val request = TvState.Request(name, Identity.pairCode(fingerprint, nonce))
        if (!TvState.ask(request)) {
            output.write(STATUS_BUSY)
            output.flush()
            return
        }
        try {
            // İsteyen vazgeçip bağlantıyı kapatırsa onay ekrandan hemen kalkar.
            socket.soTimeout = GONE_CHECK_MS
            val deadline = System.currentTimeMillis() + APPROVE_TIMEOUT_MS
            while (!request.waitAnswer(GONE_CHECK_MS.toLong())) {
                if (System.currentTimeMillis() > deadline) break
                try {
                    if (input.read() < 0) return
                } catch (_: SocketTimeoutException) {
                    // Hâlâ bekliyor.
                }
            }
            if (request.accepted) {
                val token = Pairings.issue(this, name).toByteArray(Charsets.US_ASCII)
                output.write(byteArrayOf(1, token.size.toByte()) + token)
            } else {
                output.write(STATUS_REJECTED)
            }
            output.flush()
        } finally {
            TvState.finish(request)
        }
    }

    companion object {
        const val PORT = 8775
        private const val PAIR = "TPAR"
        private const val APPROVE = "TAPR"
        private const val STATUS_REJECTED = 4
        private const val STATUS_BUSY = 5
        private const val APPROVE_TIMEOUT_MS = 2 * 60_000L
        private const val GONE_CHECK_MS = 300
        private const val SCREEN = "TSCR"
        private const val SCREEN_VERSION = 3
        private const val CHANNEL = "kopru-tv"
        private const val NOTIFICATION_ID = 1
        private const val HELLO_TIMEOUT_MS = 10_000
        private const val MAX_CONNECTIONS = 16
        private const val RETRY_MS = 3000L
        private const val ACTION_CAPTURE = "com.muhammed.kopru.tv.CAPTURE"
        private const val ACTION_STOP_CAPTURE = "com.muhammed.kopru.tv.STOP_CAPTURE"
        private const val EXTRA_CODE = "code"
        private const val EXTRA_DATA = "data"

        fun start(context: Context) {
            context.startForegroundService(Intent(context, TvService::class.java))
        }

        fun startCapture(context: Context, resultCode: Int, data: Intent) {
            context.startForegroundService(
                Intent(context, TvService::class.java)
                    .setAction(ACTION_CAPTURE)
                    .putExtra(EXTRA_CODE, resultCode)
                    .putExtra(EXTRA_DATA, data),
            )
        }

        fun stopCapture(context: Context) {
            context.startService(Intent(context, TvService::class.java).setAction(ACTION_STOP_CAPTURE))
        }
    }
}
