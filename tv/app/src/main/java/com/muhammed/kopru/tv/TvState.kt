package com.muhammed.kopru.tv

import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import java.net.InetAddress
import java.util.concurrent.CopyOnWriteArraySet
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

// Ekranda gösterilen durum. Hizmet ve bağlantılar günceller, açık ekran dinler. Bildirimler ana iş parçacığından gelir.
object TvState {
    private const val QUIET_MS = 3000L
    private const val BLOCK_MS = 60_000L

    private val main = Handler(Looper.getMainLooper())
    private val listeners = CopyOnWriteArraySet<Runnable>()
    private val watching = AtomicInteger()

    @Volatile var sharing = false
        private set

    @Volatile var viewers = 0
        private set

    @Volatile var serverFailed = false
        private set

    // Eşleşme isteği. name temizlenmiş ad, source isteğin geldiği adres, sameName eşleşmiş bir cihazın adıyla aynı mı.
    // number isteyen değerini açınca hesaplanır; istek ondan sonra ekrana çıkar.
    class Request(val name: String, val source: InetAddress, val sameName: Boolean) {
        private val answered = CountDownLatch(1)

        @Volatile var number = ""

        @Volatile var accepted = false
            private set

        @Volatile var rejected = false
            private set

        // İlk cevap geçerlidir: kullanıcı İzin ver / Reddet'e bastı ya da süre doldu (reddedilmiş sayılır).
        @Synchronized
        fun answer(accept: Boolean) {
            if (answered.count == 0L) return
            if (accept) accepted = true else rejected = true
            answered.countDown()
        }

        // En çok timeoutMs bekler; cevaplandıysa true.
        fun waitAnswer(timeoutMs: Long): Boolean = answered.await(timeoutMs, TimeUnit.MILLISECONDS)
    }

    // Aynı anda tek istek: sunucu değerini yollamadan önce yer ayırır (reserve), değer açılınca ekrana koyar (show),
    // bitince bırakır (finish).
    private var reserved: Request? = null
    private var quietUntil = 0L
    private val blocked = HashMap<InetAddress, Long>()

    // Ekranda onay bekleyen istek (en fazla bir tane).
    @Volatile var request: Request? = null
        private set

    // Yer yoksa false: başka bir istek var, az önce bir istek bitti (3 saniye) ya da bu adresin isteği az önce
    // reddedildi (60 saniye).
    @Synchronized
    fun reserve(value: Request): Boolean {
        val now = SystemClock.elapsedRealtime()
        if (reserved != null || now < quietUntil) return false
        blocked.values.removeAll { it <= now }
        if (value.source in blocked) return false
        reserved = value
        return true
    }

    @Synchronized
    fun show(value: Request) {
        if (reserved !== value) return
        request = value
        changed()
    }

    @Synchronized
    fun finish(value: Request) {
        if (reserved !== value) return
        reserved = null
        if (request !== value) return
        request = null
        val now = SystemClock.elapsedRealtime()
        quietUntil = now + QUIET_MS
        if (value.rejected) blocked[value.source] = now + BLOCK_MS
        changed()
    }

    fun setSharing(value: Boolean) {
        sharing = value
        changed()
    }

    fun setServerFailed(value: Boolean) {
        if (serverFailed == value) return
        serverFailed = value
        changed()
    }

    fun viewerJoined() {
        viewers = watching.incrementAndGet()
        changed()
    }

    fun viewerLeft() {
        viewers = watching.decrementAndGet().coerceAtLeast(0)
        changed()
    }

    fun listen(listener: Runnable) {
        listeners += listener
    }

    fun unlisten(listener: Runnable) {
        listeners -= listener
    }

    fun changed() {
        main.post { listeners.forEach { it.run() } }
    }
}
