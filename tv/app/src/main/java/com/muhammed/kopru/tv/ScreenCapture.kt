package com.muhammed.kopru.tv

import android.content.Context
import android.content.Intent
import android.graphics.PixelFormat
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.Image
import android.media.ImageReader
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Handler
import android.os.HandlerThread
import android.os.SystemClock
import android.util.DisplayMetrics
import android.view.Display
import java.nio.ByteOrder
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.locks.ReentrantLock
import kotlin.concurrent.withLock
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

// Televizyon ekranını Android'in ekran kaydı izniyle yakalar. Görüntü en çok 1280 piksel genişlikte alınır: televizyon
// işlemcileri zayıf, menüler bu boyda rahat okunur. Son kare ortak bir dizide tutulur, her izleyici kendi kopyasını alır.
// İzleyen yokken kareler en çok saniyede bir kopyalanır; biri bağlanınca hemen güncel kare alınır.
class ScreenCapture(private val context: Context, private val onStopped: () -> Unit) {
    private val thread = HandlerThread("ekran-yakalama").also { it.start() }
    private val handler = Handler(thread.looper)
    private val lock = ReentrantLock()
    private val newFrame = lock.newCondition()
    private val viewers = AtomicInteger()
    private var projection: MediaProjection? = null
    private var display: VirtualDisplay? = null
    private var reader: ImageReader? = null
    private var pixels = IntArray(0)
    private var sequence = 0L
    private var hasFrame = false
    private var copiedAt = 0L
    private var pullScheduled = false

    @Volatile var width = 0
        private set

    @Volatile var height = 0
        private set

    @Volatile var active = false
        private set

    private val pull = Runnable {
        pullScheduled = false
        reader?.let { copyLatest(it) }
    }

    // resultCode ve data: Android'in izin penceresinin sonucu. Hizmet bundan önce ekran kaydı türüyle öne alınmış olmalı.
    @Synchronized
    fun start(resultCode: Int, data: Intent): Boolean {
        stopNow()
        val manager = context.getSystemService(MediaProjectionManager::class.java)
        val projection = try {
            manager.getMediaProjection(resultCode, data)
        } catch (_: SecurityException) {
            null
        } catch (_: IllegalStateException) {
            null
        } ?: return false

        val metrics = DisplayMetrics()
        @Suppress("DEPRECATION")
        context.getSystemService(DisplayManager::class.java).getDisplay(Display.DEFAULT_DISPLAY).getRealMetrics(metrics)
        val scale = min(1f, MAX_WIDTH.toFloat() / max(1, metrics.widthPixels))
        val width = (metrics.widthPixels * scale).roundToInt().coerceAtLeast(2) and 1.inv()
        val height = (metrics.heightPixels * scale).roundToInt().coerceAtLeast(2) and 1.inv()
        val dpi = max(MIN_DPI, (metrics.densityDpi * scale).roundToInt())

        // Android 14'ten beri geri çağrı sanal ekrandan önce kaydedilmeli.
        projection.registerCallback(object : MediaProjection.Callback() {
            override fun onStop() {
                stopFromSystem(projection)
            }
        }, handler)
        val reader = ImageReader.newInstance(width, height, PixelFormat.RGBA_8888, 2)
        reader.setOnImageAvailableListener({ onImage(it) }, handler)
        val display = try {
            projection.createVirtualDisplay(
                "Köprü TV", width, height, dpi,
                DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR, reader.surface, null, handler,
            )
        } catch (_: SecurityException) {
            null
        } catch (_: IllegalStateException) {
            null
        }
        if (display == null) {
            reader.close()
            projection.stop()
            return false
        }

        lock.withLock {
            this.width = width
            this.height = height
            pixels = IntArray(width * height)
            hasFrame = false
        }
        this.projection = projection
        this.reader = reader
        this.display = display
        active = true
        return true
    }

    @Synchronized
    fun stop() {
        stopNow()
    }

    fun quit() {
        stop()
        thread.quitSafely()
    }

    fun viewerJoined() {
        viewers.incrementAndGet()
        handler.post(pull)
    }

    fun viewerLeft() {
        viewers.decrementAndGet()
    }

    // after'dan yeni bir kare gelene ya da süre dolana kadar bekler; son karenin sıra numarasını döndürür.
    fun waitFrame(after: Long, timeoutMs: Long): Long = lock.withLock {
        if ((sequence == after || !hasFrame) && active) newFrame.await(timeoutMs, TimeUnit.MILLISECONDS)
        sequence
    }

    // Son kareyi into'ya kopyalar. Henüz kare yoksa ya da boyut değiştiyse -1 döner.
    fun copyFrame(into: IntArray): Long = lock.withLock {
        if (into.size != pixels.size || !hasFrame) return -1
        System.arraycopy(pixels, 0, into, 0, pixels.size)
        sequence
    }

    // Android paylaşımı kendisi bitirdi (izin geri alındı, televizyon uykuya geçti). Eski bir paylaşımın haberi yenisini
    // durdurmasın diye hangi paylaşımın bittiğine bakılır.
    private fun stopFromSystem(stopped: MediaProjection) {
        synchronized(this) {
            if (projection !== stopped) return
            stopNow(stopProjection = false)
        }
        onStopped()
    }

    // Görüntü okuyucu yakalama iş parçacığında kapatılır: o sırada okunan bir kare yarıda kalmaz.
    private fun stopNow(stopProjection: Boolean = true) {
        active = false
        handler.removeCallbacks(pull)
        pullScheduled = false
        display?.release()
        display = null
        val closing = reader
        reader = null
        if (closing != null) handler.post { closing.close() }
        val running = projection
        projection = null
        if (stopProjection) running?.stop()
        lock.withLock { newFrame.signalAll() }
    }

    // İzleyen varken her kare hemen kopyalanır. Yoksa kare kuyrukta bırakılır ve en geç bir saniye sonra alınır:
    // böylece biri bağlandığında elde hep güncel kare olur, ama boşta her kareyi kopyalamakla uğraşılmaz.
    private fun onImage(reader: ImageReader) {
        if (viewers.get() > 0) {
            copyLatest(reader)
            return
        }
        val wait = copiedAt + IDLE_COPY_MS - SystemClock.uptimeMillis()
        if (wait <= 0) {
            copyLatest(reader)
        } else if (!pullScheduled) {
            pullScheduled = true
            handler.postDelayed(pull, wait)
        }
    }

    private fun copyLatest(reader: ImageReader) {
        val image = try {
            reader.acquireLatestImage()
        } catch (_: IllegalStateException) {
            null
        } ?: return
        try {
            image.use { copy(it) }
        } catch (_: IllegalStateException) {
            // Okuyucu kapanırken gelen kare.
        }
    }

    // Kare RGBA baytlarıdır; tamsayı olarak cihazın bayt sırasıyla okunur ve JPEG yapılırken aynı sırayla geri yazılır.
    private fun copy(image: Image) {
        copiedAt = SystemClock.uptimeMillis()
        val plane = image.planes[0]
        val ints = plane.buffer.order(ByteOrder.nativeOrder()).asIntBuffer()
        val rowInts = plane.rowStride / 4
        lock.withLock {
            val width = width
            val height = height
            if (image.width != width || image.height != height || pixels.size != width * height) return
            if (rowInts == width) {
                ints.get(pixels, 0, width * height)
            } else {
                for (y in 0 until height) {
                    ints.position(y * rowInts)
                    ints.get(pixels, y * width, width)
                }
            }
            sequence++
            hasFrame = true
            newFrame.signalAll()
        }
    }

    private companion object {
        const val MAX_WIDTH = 1280
        const val MIN_DPI = 120
        const val IDLE_COPY_MS = 1000L
    }
}
