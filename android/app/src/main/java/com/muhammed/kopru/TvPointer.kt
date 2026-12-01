package com.muhammed.kopru

import android.os.Handler
import android.os.Looper
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLHandshakeException
import kotlin.concurrent.thread

// Televizyonda imleç: Köprü TV'nin TPTR bağlantısı (biçim tv/TASARIM.md'de). Komutlar kuyruğa girer, ayrı iş
// parçacığı yollar. Bağlantı koparsa ya da Köprü TV'de fare kapalıysa birkaç saniyede bir yeniden denenir.
// Durum değişince onState ana iş parçacığında çağrılır.
class TvPointer(private val tv: Tv, private val onState: (State) -> Unit) {

    enum class State {
        CONNECTING,
        READY,

        // Köprü TV'de erişilebilirlik hizmeti (telefondan fare) kapalı.
        DISABLED,

        // Köprü TV eski (1.1 ve öncesi) fareyi bilmiyor.
        OUTDATED,

        // Köprü TV bu telefonun anahtarını tanımadı ya da sertifikası değişti: yeniden eşleşmek gerekir.
        REJECTED,
        UNREACHABLE,
    }

    private val main = Handler(Looper.getMainLooper())
    private val queue = LinkedBlockingQueue<ByteArray>(MAX_QUEUE)
    @Volatile private var running = true
    @Volatile private var link: Connection? = null
    @Volatile var state = State.CONNECTING
        private set

    init {
        thread(name = "tv-fare", isDaemon = true) { loop() }
    }

    fun stop() {
        running = false
        link?.close()
    }

    // Hareket dp'nin dörtte biri biriminde: televizyon kendi çözünürlüğüne çevirir.
    fun move(dx: Int, dy: Int) = send(MOVE, dx, dy)

    fun click() = send(CLICK)

    fun longPress() = send(LONG_PRESS)

    // Parmak yönünde çentik: içerik parmakla birlikte gider.
    fun scroll(dx: Int, dy: Int) = send(SCROLL, dx, dy)

    fun back() = send(BACK)

    // Ekran görüntüsünde dokunulan yer, 0..1 arası.
    fun tapAt(x: Float, y: Float) =
        send(TAP_AT, (x.coerceIn(0f, 1f) * MAX_NORMALIZED).toInt(), (y.coerceIn(0f, 1f) * MAX_NORMALIZED).toInt())

    // Bağlı değilken komut bekletilmez: bayat bir tıklama bağlanınca yanlış yere gitmesin.
    private fun send(type: Int, vararg values: Int): Boolean {
        if (state != State.READY) return false
        val buffer = ByteBuffer.allocate(1 + values.size * 2).order(ByteOrder.LITTLE_ENDIAN).put(type.toByte())
        values.forEach { buffer.putShort(it.coerceIn(Short.MIN_VALUE.toInt(), 0xFFFF).toShort()) }
        return queue.offer(buffer.array())
    }

    private fun loop() {
        while (running) {
            val next = try {
                session()
            } catch (_: SSLHandshakeException) {
                State.REJECTED
            } catch (_: TvApp.UnreachableException) {
                State.UNREACHABLE
            } catch (_: IOException) {
                State.CONNECTING
            } finally {
                link?.close()
                link = null
                queue.clear()
            }
            if (!running) return
            report(next)
            try {
                Thread.sleep(if (next == State.CONNECTING) RECONNECT_MS else RETRY_MS)
            } catch (_: InterruptedException) {
                return
            }
        }
    }

    // Bağlanır, Köprü TV'nin durumunu okur, hazırsa kuyruktakileri yollar. Döndüğü durum bir sonraki denemeye kadar gösterilir.
    private fun session(): State {
        val open = TvApp.openPointer(tv.host, tv.appToken.orEmpty(), tv.appFingerprint.orEmpty())
        link = open
        when (open.input.read()) {
            -1 -> return State.OUTDATED
            STATUS_READY -> Unit
            STATUS_DISABLED -> return State.DISABLED
            STATUS_UNKNOWN -> return State.REJECTED
            else -> return State.OUTDATED
        }
        report(State.READY)
        while (running) {
            val message = queue.poll(KEEPALIVE_MS, TimeUnit.MILLISECONDS) ?: byteArrayOf(KEEPALIVE.toByte())
            open.output.write(message)
            open.output.flush()
        }
        return State.CONNECTING
    }

    private fun report(value: State) {
        if (state == value) return
        state = value
        main.post { if (running) onState(value) }
    }

    private companion object {
        const val STATUS_READY = 1
        const val STATUS_DISABLED = 2
        const val STATUS_UNKNOWN = 3
        const val KEEPALIVE = 0
        const val MOVE = 1
        const val CLICK = 2
        const val LONG_PRESS = 3
        const val SCROLL = 4
        const val BACK = 5
        const val TAP_AT = 7
        const val MAX_NORMALIZED = 65535f
        const val MAX_QUEUE = 256
        const val KEEPALIVE_MS = 20_000L
        const val RECONNECT_MS = 1000L
        const val RETRY_MS = 3000L
    }
}
