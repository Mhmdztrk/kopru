package com.muhammed.kopru.tv

import android.os.Handler
import android.os.Looper
import java.util.concurrent.CopyOnWriteArraySet
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

// Ekranda gösterilen durum. Hizmet ve bağlantılar günceller, açık ekran dinler. Bildirimler ana iş parçacığından gelir.
object TvState {
    private val main = Handler(Looper.getMainLooper())
    private val listeners = CopyOnWriteArraySet<Runnable>()
    private val watching = AtomicInteger()

    @Volatile var sharing = false
        private set

    @Volatile var viewers = 0
        private set

    @Volatile var serverFailed = false
        private set

    // Ekranda onay bekleyen bağlantı isteği (en fazla bir tane). Kullanıcı İzin ver ya da Reddet'e basınca cevaplanır.
    class Request(val name: String, val code: String) {
        private val answered = CountDownLatch(1)
        @Volatile var accepted = false
            private set

        fun answer(accept: Boolean) {
            accepted = accept
            answered.countDown()
        }

        // En çok timeoutMs bekler; cevaplandıysa true.
        fun waitAnswer(timeoutMs: Long): Boolean = answered.await(timeoutMs, TimeUnit.MILLISECONDS)
    }

    @Volatile var request: Request? = null
        private set

    @Synchronized
    fun ask(value: Request): Boolean {
        if (request != null) return false
        request = value
        changed()
        return true
    }

    @Synchronized
    fun finish(value: Request) {
        if (request === value) request = null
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
