package com.muhammed.kopru.tv

import android.os.Handler
import android.os.Looper
import java.util.concurrent.CopyOnWriteArraySet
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
