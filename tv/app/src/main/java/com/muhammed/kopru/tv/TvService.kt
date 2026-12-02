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
import android.os.SystemClock
import android.widget.Toast
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.IOException
import java.io.OutputStream
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketTimeoutException
import java.nio.charset.Charset
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.ScheduledThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import kotlin.concurrent.thread

// Arka planda çalışan hizmet: 8775 numaralı porttan telefon ve bilgisayar bağlantılarını bekler, ekran paylaşımı
// izni verilmişse televizyon ekranını yakalar. Televizyon açılınca ve uygulama açılınca başlar.
// Bağlantının ilk baytları bilgisayardaki LinkProtocol ile aynı düzende bir selamdır:
// [4 harf tür][int32][1 bayt uzunluk][anahtar]. "TAP2" ekranda onayla eşleşme ister (docs/eslesme.md), "TSCR" ekranı
// izlemeyi, "TPTR" telefondan fareyi, "TCMD" tek seferlik komutu ister (son üçü eşleşmede verilen anahtarla).
// Tanınmayan bağlantı cevapsız kapatılır. Sadece ev ağındaki başka cihazlar bağlanabilir (bkz. NetworkRules); selamını
// (TAP2'de değerini açmayı da) 10 saniyede bitirmeyen bağlantı kapatılır.
class TvService : Service() {
    private lateinit var capture: ScreenCapture
    private val connections = AtomicInteger()
    private val deadlines = ScheduledThreadPoolExecutor(1) { Thread(it, "kopru-tv-sure").apply { isDaemon = true } }
        .apply { removeOnCancelPolicy = true }
    @Volatile private var server: ServerSocket? = null
    @Volatile private var stopping = false
    @Volatile private var identityFingerprint: String? = null

    // Ekranda kimin izlediği / yönettiği (ana iş parçacığında).
    private val useChanged = Runnable { showUse() }
    private var announced = emptySet<String>()
    private val announcedAt = HashMap<String, Long>()

    override fun onCreate() {
        super.onCreate()
        val channel = NotificationChannel(CHANNEL, getString(R.string.notification_channel), NotificationManager.IMPORTANCE_LOW)
        getSystemService(NotificationManager::class.java).createNotificationChannel(channel)
        goForeground(sharing = false)
        capture = ScreenCapture(this) {
            TvState.setSharing(false)
            goForeground(sharing = false)
        }
        TvState.listen(useChanged)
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
        TvState.unlisten(useChanged)
        PointerService.showUse(null)
        deadlines.shutdownNow()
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
                        val source = client.inetAddress
                        if (source == null || !NetworkRules.isAllowed(source, client.localAddress)) {
                            closeQuietly(client)
                            continue
                        }
                        if (connections.incrementAndGet() > MAX_CONNECTIONS) {
                            connections.decrementAndGet()
                            closeQuietly(client)
                            continue
                        }
                        if (!NetworkRules.enter(source)) {
                            connections.decrementAndGet()
                            closeQuietly(client)
                            continue
                        }
                        thread(name = "kopru-tv-baglanti") {
                            try {
                                handle(client, source)
                            } finally {
                                NetworkRules.leave(source)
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

    private fun handle(client: Socket, source: InetAddress) {
        client.use { socket ->
            // Selamını süresinde bitirmeyen bağlantı, bir okumayı beklerken de kapatılır.
            val deadline = try {
                deadlines.schedule(Runnable { closeQuietly(socket) }, HELLO_TIMEOUT_MS.toLong(), TimeUnit.MILLISECONDS)
            } catch (_: RejectedExecutionException) {
                return
            }
            val helloDone: () -> Unit = { deadline.cancel(false) }
            try {
                socket.soTimeout = HELLO_TIMEOUT_MS
                socket.tcpNoDelay = true
                val input = DataInputStream(BufferedInputStream(socket.getInputStream()))
                val kind = ByteArray(4).also { input.readFully(it) }.toString(Charsets.US_ASCII)
                val number = Integer.reverseBytes(input.readInt())
                val token = readText(input, Charsets.US_ASCII)
                when (kind) {
                    APPROVE -> if (number >= APPROVE_VERSION) approve(socket, input, token, source, helloDone)
                    POINTER -> if (number >= POINTER_VERSION) {
                        helloDone()
                        pointer(socket, input, token)
                    }
                    COMMAND -> {
                        helloDone()
                        command(socket, input, token)
                    }
                    SCREEN -> if (number >= SCREEN_VERSION) {
                        helloDone()
                        screen(socket, input, token)
                    }
                }
            } catch (_: IOException) {
                // Bağlantı koptu ya da selam eksik geldi.
            } catch (_: RuntimeException) {
                // Bozuk bir selam uygulamayı düşürmesin.
            } finally {
                deadline.cancel(false)
            }
        }
    }

    // Kod okutmadan eşleşme (TAP2, docs/eslesme.md). Selamın anahtar alanında isteyenin rastgele değerinin özeti
    // (commit) gelir, ardından adı. Cevap: [6][n][televizyonun değeri], [5] meşgul ya da [7] eşleşme kapalı.
    // İsteyen sonra kendi değerini açar; özetle uyuşursa televizyonda ad, adres ve iki ekranda da görünen sayı sorulur.
    // İzin ver'e basılırsa [1][n][anahtar], reddedilir ya da 2 dakikada cevap gelmezse [4].
    private fun approve(socket: Socket, input: DataInputStream, commit: String, source: InetAddress, helloDone: () -> Unit) {
        val name = PairProtocol.cleanName(readText(input, Charsets.UTF_8))
        if (!PairProtocol.isCommit(commit)) return
        val fingerprint = identityFingerprint ?: return
        val output = socket.getOutputStream()
        if (!Pairings.isOpen()) {
            reply(output, STATUS_CLOSED)
            return
        }
        val sameName = Pairings.devices(this).any { PairProtocol.cleanName(it.name).equals(name, ignoreCase = true) }
        val request = TvState.Request(name, source, sameName)
        if (!TvState.reserve(request)) {
            reply(output, STATUS_BUSY)
            return
        }
        try {
            val nonceS = PairProtocol.newNonce()
            reply(output, STATUS_NONCE, nonceS)
            val nonceC = readText(input, Charsets.US_ASCII)
            if (!PairProtocol.isNonce(nonceC) || !PairProtocol.matches(commit, nonceC)) return
            helloDone()
            request.number = PairProtocol.number(fingerprint, "", nonceC, nonceS)
            TvState.show(request)
            // İsteyen vazgeçip bağlantıyı kapatırsa onay ekrandan hemen kalkar.
            socket.soTimeout = GONE_CHECK_MS
            val deadline = SystemClock.elapsedRealtime() + APPROVE_TIMEOUT_MS
            while (!request.waitAnswer(GONE_CHECK_MS.toLong())) {
                if (SystemClock.elapsedRealtime() > deadline) {
                    request.answer(false)
                    break
                }
                try {
                    if (input.read() < 0) return
                } catch (_: SocketTimeoutException) {
                    // Hâlâ bekliyor.
                }
            }
            if (!request.accepted) {
                reply(output, STATUS_REJECTED)
                return
            }
            val token = Pairings.issue(this, name)
            try {
                reply(output, STATUS_PAIRED, token)
            } catch (e: IOException) {
                // Anahtar isteyene ulaşmadıysa saklanmaz.
                Pairings.remove(this, token)
                throw e
            }
        } finally {
            TvState.finish(request)
        }
    }

    // Ekranı izleme (TSCR): görüntü ScreenSession ile gider. Tanınmayan anahtar cevapsız kapatılır.
    private fun screen(socket: Socket, input: DataInputStream, token: String) {
        val session = Sessions.start(this, token, Sessions.Kind.WATCH, socket) ?: return
        try {
            socket.soTimeout = 0
            ScreenSession(this, socket, input, capture, session).run()
        } finally {
            Sessions.end(session)
        }
    }

    // Telefondan fare (TPTR). Önce 1 bayt durum: 1 hazır, 2 erişilebilirlik hizmeti kapalı, 3 anahtar tanınmadı
    // (2 ve 3'ten sonra kapanır).
    // Sonra telefonun komutları gelir: [tür][yük], sayılar little endian. Telefon boşta da 20 saniyede bir 0 yollar;
    // bir dakika ses gelmezse bağlantı ölü sayılır. Hizmet bu arada kapatılırsa bağlantı kapanır, telefon yeniden
    // bağlanınca 2'yi görür. Anahtar en geç 2 saniyede bir yeniden denetlenir: kaldırılan cihaz hemen kopar.
    private fun pointer(socket: Socket, input: DataInputStream, token: String) {
        val output = socket.getOutputStream()
        // Tanınmayan anahtar: telefon yeniden eşleşmesi gerektiğini bilsin diye 3 yazılır, başka bir şey verilmez.
        if (!Pairings.isKnown(this, token)) {
            reply(output, POINTER_UNKNOWN)
            return
        }
        if (!PointerService.isOn) {
            reply(output, POINTER_OFF)
            return
        }
        val session = Sessions.start(this, token, Sessions.Kind.CONTROL, socket)
        if (session == null) {
            reply(output, POINTER_UNKNOWN)
            return
        }
        try {
            reply(output, POINTER_READY)
            socket.soTimeout = POINTER_CHECK_MS
            fun short() = java.lang.Short.reverseBytes(input.readShort()).toInt()
            fun unsignedShort() = short() and 0xFFFF
            var heardAt = SystemClock.elapsedRealtime()
            var checkedAt = heardAt
            while (true) {
                val type = try {
                    input.read()
                } catch (_: SocketTimeoutException) {
                    POINTER_NOTHING
                }
                val now = SystemClock.elapsedRealtime()
                if (type != POINTER_NOTHING) {
                    heardAt = now
                } else if (now - heardAt >= POINTER_IDLE_MS) {
                    return
                }
                if (now - checkedAt >= POINTER_CHECK_MS) {
                    if (!Pairings.isKnown(this, token)) return
                    checkedAt = now
                }
                val applied = when (type) {
                    -1 -> return
                    POINTER_NOTHING, POINTER_KEEPALIVE -> true
                    POINTER_MOVE -> PointerService.move(short(), short())
                    POINTER_CLICK -> PointerService.click()
                    POINTER_LONG_PRESS -> PointerService.longPress()
                    POINTER_SCROLL -> PointerService.scroll(short(), short())
                    POINTER_BACK -> PointerService.back()
                    POINTER_TAP_AT -> PointerService.tapAt(unsignedShort(), unsignedShort())
                    else -> return
                }
                if (!applied) return
            }
        } finally {
            Sessions.end(session)
        }
    }

    // Tek seferlik komut (TCMD): bir satır gelir, bir satır JSON gider (bkz. TvCommands). Anahtar tanınmazsa
    // {"error":..., "unknown":true} döner, telefon yeniden eşleşmesi gerektiğini anlar.
    private fun command(socket: Socket, input: DataInputStream, token: String) {
        val output = socket.getOutputStream()
        val session = Sessions.start(this, token, Sessions.Kind.COMMAND, socket)
        if (session == null) {
            val answer = JSONObject().put("error", "Köprü TV bu cihazı tanımadı. Yeniden eşleşin.").put("unknown", true)
            output.write((answer.toString() + "\n").toByteArray(Charsets.UTF_8))
            output.flush()
            return
        }
        try {
            val line = ByteArrayOutputStream()
            while (true) {
                val value = input.read()
                if (value < 0 || value == '\n'.code) break
                if (line.size() >= COMMAND_LIMIT) return
                line.write(value)
            }
            val answer = TvCommands.answer(this, line.toString(Charsets.UTF_8.name()))
            output.write((answer.toString() + "\n").toByteArray(Charsets.UTF_8))
            output.flush()
        } finally {
            Sessions.end(session)
        }
    }

    // Biri televizyonu yönetirken ya da izlerken bu ekranda görünür. Telefondan fare açıkken köşede küçük bir yazı
    // durur; kapalıyken (o zaman sadece izleme olabilir) yeni izleyen bir kez kısa bir bildirimle duyurulur.
    private fun showUse() {
        val controlling = Sessions.names(Sessions.Kind.CONTROL)
        val watching = Sessions.names(Sessions.Kind.WATCH) - controlling.toSet()
        val lines = ArrayList<String>(2)
        if (controlling.isNotEmpty()) lines += getString(R.string.use_control, controlling.joinToString(", "))
        if (watching.isNotEmpty()) lines += getString(R.string.use_watch, watching.joinToString(", "))
        if (!PointerService.showUse(lines.joinToString("\n").ifEmpty { null })) {
            val now = SystemClock.elapsedRealtime()
            for (name in watching) {
                if (name in announced) continue
                val at = announcedAt[name]
                if (at != null && now - at < ANNOUNCE_AGAIN_MS) continue
                announcedAt[name] = now
                Toast.makeText(this, getString(R.string.use_watch, name), Toast.LENGTH_LONG).show()
            }
        }
        announced = watching.toSet()
    }

    private fun readText(input: DataInputStream, charset: Charset): String =
        ByteArray(input.readUnsignedByte()).also { input.readFully(it) }.toString(charset)

    // Tek baytlık durum, istenirse ardından [u8 uzunluk][ASCII değer].
    private fun reply(output: OutputStream, status: Int, value: String? = null) {
        val bytes = value?.toByteArray(Charsets.US_ASCII)
        output.write(if (bytes == null) byteArrayOf(status.toByte()) else byteArrayOf(status.toByte(), bytes.size.toByte()) + bytes)
        output.flush()
    }

    private fun closeQuietly(socket: Socket) {
        try {
            socket.close()
        } catch (_: IOException) {
        }
    }

    companion object {
        const val PORT = 8775
        private const val APPROVE = "TAP2"
        private const val APPROVE_VERSION = 1
        private const val STATUS_PAIRED = 1
        private const val STATUS_REJECTED = 4
        private const val STATUS_BUSY = 5
        private const val STATUS_NONCE = 6
        private const val STATUS_CLOSED = 7
        private const val APPROVE_TIMEOUT_MS = 2 * 60_000L
        private const val GONE_CHECK_MS = 300
        private const val COMMAND = "TCMD"
        private const val COMMAND_LIMIT = 512
        private const val POINTER = "TPTR"
        private const val POINTER_VERSION = 1
        private const val POINTER_READY = 1
        private const val POINTER_OFF = 2
        private const val POINTER_UNKNOWN = 3
        private const val POINTER_IDLE_MS = 60_000L
        private const val POINTER_CHECK_MS = 2000
        private const val POINTER_NOTHING = -2
        private const val POINTER_KEEPALIVE = 0
        private const val POINTER_MOVE = 1
        private const val POINTER_CLICK = 2
        private const val POINTER_LONG_PRESS = 3
        private const val POINTER_SCROLL = 4
        private const val POINTER_BACK = 5
        private const val POINTER_TAP_AT = 7
        private const val SCREEN = "TSCR"
        private const val SCREEN_VERSION = 3
        private const val CHANNEL = "kopru-tv"
        private const val NOTIFICATION_ID = 1
        private const val HELLO_TIMEOUT_MS = 10_000
        private const val MAX_CONNECTIONS = 16
        private const val RETRY_MS = 3000L
        private const val ANNOUNCE_AGAIN_MS = 60_000L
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
